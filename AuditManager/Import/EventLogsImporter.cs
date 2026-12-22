using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;

namespace AuditManager.Import;

/// <summary>
/// Copies an "event_logs.db" from another logging mod into the audit database on a background thread.
/// <para>
/// Imported entries get fixed ids below every existing entry (the source is older than what we captured), so the
/// browser's newest-first order stays right: id = base + 2 * sourceId (+1 for the second record of a container event).
/// The base and the last imported source id are kept in the meta table, so an interrupted import resumes where it
/// stopped, and running it again never duplicates anything. Events that are already stored under other ids, because
/// both mods were logging at the time, are skipped (<see cref="ImportDuplicates"/>).
/// </para>
/// </summary>
public sealed class EventLogsImporter
{
    private const int BatchSize = 2000;
    /// <summary>Room for the source to grow (a newer copy of the same file) without its ids reaching ours.</summary>
    private const long Headroom = 50_000_000;

    private readonly AuditDatabase db;
    private readonly EventLogsMapper mapper;
    private readonly string path;
    private readonly long cutoffMs;
    private readonly double utcOffsetHours;
    private readonly ILogger logger;
    private readonly Action<string> report;
    private readonly CancellationTokenSource cancel = new();
    private Thread? thread;

    public long MaxSourceId { get; private set; }
    public long LastSourceId { get; private set; }
    public long Written { get; private set; }
    public long AlreadyImported { get; private set; }
    /// <summary>Entries left out because the same event is already stored, captured live or by another import.</summary>
    public long Duplicates { get; private set; }
    public long TooOld { get; private set; }
    public long Failed { get; private set; }
    public long Unreadable { get; private set; }
    /// <summary>The first conversion error, to tell what went wrong.</summary>
    public string? FirstError { get; private set; }
    public bool Running => thread?.IsAlive == true;
    public string FileName { get; }

    public EventLogsImporter(AuditDatabase db, EventLogsMapper mapper, string path, long cutoffMs, double utcOffsetHours, ILogger logger, Action<string> report)
    {
        this.db = db;
        this.mapper = mapper;
        this.path = path;
        this.cutoffMs = cutoffMs;
        this.utcOffsetHours = utcOffsetHours;
        this.logger = logger;
        this.report = report;
        FileName = System.IO.Path.GetFileName(path);
    }

    public void Start()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "AuditManager import", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    public void Cancel() => cancel.Cancel();

    public string Progress()
    {
        double pct = MaxSourceId > 0 ? 100.0 * LastSourceId / MaxSourceId : 0;
        return $"{FileName}: {pct:0.0}% ({LastSourceId:N0} / {MaxSourceId:N0} source events), {Written:N0} entries written"
            + (AlreadyImported > 0 ? $", {AlreadyImported:N0} already imported" : "")
            + (Duplicates > 0 ? $", {Duplicates:N0} already in the audit log skipped" : "")
            + (TooOld > 0 ? $", {TooOld:N0} older than the retention period skipped" : "")
            + (Failed > 0 ? $", {Failed:N0} could not be converted (first error: {FirstError})" : "")
            + (Unreadable > 0 ? $", {Unreadable:N0} unreadable (damaged file)" : "");
    }

    private void Run()
    {
        try
        {
            RunImport();
        }
        catch (Exception e)
        {
            logger.Error("[auditmanager] import of {0} failed: {1}", FileName, e);
            report($"Import of {FileName} failed: {e.Message}. {Progress()}");
        }
    }

    private void RunImport()
    {
        var token = cancel.Token;
        string sourceConn = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var source = new SqliteConnection(sourceConn);
        source.Open();

        // A damaged file can fail on the table's last pages, so fall back to the indexes for the highest id
        MaxSourceId = new[]
        {
            Scalar(source, "SELECT MAX(id) FROM event_logs"),
            Scalar(source, "SELECT MAX(id) FROM event_logs INDEXED BY idx_timestamp"),
            Scalar(source, "SELECT MAX(id) FROM event_logs INDEXED BY idx_log_type"),
            Scalar(source, "SELECT seq FROM sqlite_sequence WHERE name = 'event_logs'"),
        }.Max();
        string first;
        using (var cmd = source.CreateCommand())
        {
            cmd.CommandText = "SELECT timestamp FROM event_logs ORDER BY id LIMIT 1";
            first = cmd.ExecuteScalar() as string ?? "";
        }
        if (MaxSourceId == 0)
        {
            report($"{FileName} has no events.");
            return;
        }

        using var dest = db.OpenWriter();
        // The first event's time identifies the source database, whatever the file is called
        string key = "import:eventlogs:" + first;
        long baseId, reserved;
        if (long.TryParse(dest.GetMeta(key + ":base"), out long storedBase))
        {
            baseId = storedBase;
            if (long.TryParse(dest.GetMeta(key + ":last"), out long last)) LastSourceId = last;
            reserved = long.TryParse(dest.GetMeta(key + ":reserved"), out long r) ? r : MaxSourceId;
            if (MaxSourceId > reserved)
            {
                report($"{FileName} has grown past the id range reserved when it was first imported; import it as a new copy is not supported.");
                return;
            }
            if (LastSourceId > 0) report($"Resuming the import of {FileName} after source event {LastSourceId:N0}.");
        }
        else
        {
            long min = dest.MinEntryId() ?? 1;
            reserved = MaxSourceId + Headroom;
            baseId = Math.Min(min, 1) - 2 - 2 * reserved;
            dest.SetMeta(key + ":base", baseId.ToString());
            dest.SetMeta(key + ":reserved", reserved.ToString());
            dest.SetMeta(key + ":file", FileName);
        }

        var duplicates = new ImportDuplicates(dest, baseId, baseId + 2 * reserved + 1);
        var lastReport = Stopwatch.StartNew();
        var batch = new List<(long, AuditRecord)>(BatchSize * 2);
        while (LastSourceId < MaxSourceId)
        {
            if (token.IsCancellationRequested)
            {
                report($"Import cancelled; run it again to resume. {Progress()}");
                return;
            }

            long from = LastSourceId + 1, to = Math.Min(MaxSourceId, LastSourceId + BatchSize);
            batch.Clear();
            ReadRange(source, from, to, baseId, batch);
            Duplicates += duplicates.Remove(batch);
            int added = dest.WriteImported(batch, key + ":last", to.ToString());
            Written += added;
            AlreadyImported += batch.Count - added;
            LastSourceId = to;

            if (lastReport.Elapsed.TotalSeconds >= 15)
            {
                report(Progress());
                lastReport.Restart();
            }
            // Leave the database to the live writer for a moment
            Thread.Sleep(5);
        }

        logger.Notification("[auditmanager] import of {0} done: {1}", FileName, Progress());
        report($"Import done. {Progress()}");
    }

    private static long Scalar(SqliteConnection conn, string sql)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            object? v = cmd.ExecuteScalar();
            return v is null or DBNull ? 0 : System.Convert.ToInt64(v);
        }
        catch (SqliteException)
        {
            return 0;
        }
    }

    private void ReadRange(SqliteConnection source, long from, long to, long baseId, List<(long, AuditRecord)> batch)
    {
        long tooOld = TooOld, failed = Failed;
        try
        {
            using var cmd = source.CreateCommand();
            cmd.CommandText = "SELECT id, log_type, player_uid, timestamp, data_blob, entity_snapshot FROM event_logs WHERE id BETWEEN $from AND $to ORDER BY id";
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            var rows = new List<(long, AuditRecord)>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read()) ConvertRow(reader, baseId, rows);
            }
            batch.AddRange(rows);
        }
        catch (SqliteException) when (from < to)
        {
            TooOld = tooOld;
            Failed = failed;
            // A damaged page: go row by row so only the damaged rows are lost
            for (long id = from; id <= to; id++) ReadRange(source, id, id, baseId, batch);
        }
        catch (SqliteException)
        {
            TooOld = tooOld;
            Failed = failed;
            Unreadable++;
        }
    }

    private void ConvertRow(SqliteDataReader reader, long baseId, List<(long, AuditRecord)> rows)
    {
        long id = reader.GetInt64(0);
        try
        {
            long ts = EventLogsFormat.ParseTimestamp(reader.GetString(3), utcOffsetHours);
            if (ts < cutoffMs)
            {
                TooOld++;
                return;
            }
            byte[] blob = (byte[])reader.GetValue(4);
            byte[]? snapshot = reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5);
            var e = EventLogsFormat.Decode(id, reader.GetInt32(1), reader.GetString(2), ts, blob, snapshot);
            int n = 0;
            foreach (var record in mapper.Map(e))
            {
                if (n > 1) break;
                rows.Add((baseId + 2 * id + n, record));
                n++;
            }

        }
        catch (SqliteException)
        {
            throw;
        }
        catch (Exception e)
        {
            Failed++;
            FirstError ??= $"event {id}: {e.GetType().Name}: {e.Message}";
        }
    }
}

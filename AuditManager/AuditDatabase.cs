using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// SQLite storage. Never used from the server main thread: writes happen on <see cref="AuditWriter"/>'s thread
/// through <see cref="OpenWriter"/>, reads on thread-pool threads through their own read-only connections.
/// WAL mode lets the readers run while the writer commits.
/// </summary>
public sealed class AuditDatabase
{
    public const int SchemaVersion = 1;

    private readonly string connectionString;
    private readonly string readConnectionString;

    public string FilePath { get; }

    /// <summary>
    /// True while the writer is still filling in fingerprints and entity ids of rows stored before Follow, so Follow
    /// answers may be missing some of them. Set by <see cref="AuditWriter"/>.
    /// </summary>
    public volatile bool FollowBackfillPending;

    public AuditDatabase(string filePath)
    {
        FilePath = filePath;
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString();
        readConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
        }.ToString();
    }

    /// <summary>Creates the file and schema. Call once before anything else.</summary>
    public void Initialize()
    {
        using var conn = new SqliteConnection(connectionString);
        conn.Open();
        Exec(conn, "PRAGMA journal_mode=WAL;");
        Exec(conn, @"
CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS players(id INTEGER PRIMARY KEY, uid TEXT NOT NULL UNIQUE, name TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS actions(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);
CREATE TABLE IF NOT EXISTS entries(
    id INTEGER PRIMARY KEY,
    ts INTEGER NOT NULL,
    action_id INTEGER NOT NULL,
    actor_id INTEGER,
    has_pos INTEGER NOT NULL DEFAULT 0,
    dim INTEGER NOT NULL DEFAULT 0,
    x INTEGER NOT NULL DEFAULT 0,
    y INTEGER NOT NULL DEFAULT 0,
    z INTEGER NOT NULL DEFAULT 0,
    target TEXT,
    qty INTEGER NOT NULL DEFAULT 0,
    text TEXT,
    data TEXT,
    extra BLOB
);
CREATE TABLE IF NOT EXISTS stacks(
    entry_id INTEGER NOT NULL,
    idx INTEGER NOT NULL,
    role INTEGER NOT NULL,
    class INTEGER NOT NULL,
    code TEXT NOT NULL,
    qty INTEGER NOT NULL,
    blob BLOB NOT NULL,
    name TEXT,
    PRIMARY KEY(entry_id, idx)
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS ix_entries_ts ON entries(ts);
CREATE INDEX IF NOT EXISTS ix_entries_actor ON entries(actor_id, id);
CREATE INDEX IF NOT EXISTS ix_entries_action ON entries(action_id, id);
CREATE INDEX IF NOT EXISTS ix_entries_pos ON entries(x, z) WHERE has_pos = 1;
");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO meta(key, value) VALUES('schema', $v)";
        cmd.Parameters.AddWithValue("$v", SchemaVersion.ToString());
        cmd.ExecuteNonQuery();
        AddStackNames(conn);
        AddFollowColumns(conn);
        AddTargetIds(conn);
        AddCodeIds(conn);
        AddHours(conn);
        AddStackBlobs(conn);
        // The text filter's sparse sources, each walked newest-first on its own small index. Both cover the column
        // matched, so a walk never reads the entry row (or a stack's bytes, which come before its name)
        Exec(conn, @"CREATE INDEX IF NOT EXISTS ix_entries_text ON entries(id, text) WHERE text IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_stacks_name ON stacks(entry_id, name) WHERE name IS NOT NULL;");
    }

    /// <summary>
    /// One event_logs import: its entries have ids <c>Base + 2 * sourceId</c> (+1 for an event's second row), so the
    /// "imported" tag the browser shows (file#sourceId) is worked out from the id, not stored on every row.
    /// </summary>
    internal sealed record ImportRange(string Key, long Base, long Hi, string File)
    {
        public bool Contains(long id) => id >= Base && id <= Hi;
        public string TagOf(long id) => File + "#" + (id - Base) / 2;
    }

    /// <summary>The imports recorded in the meta table (see EventLogsImporter), with the file each came from.</summary>
    internal static List<ImportRange> ImportRanges(SqliteConnection conn)
    {
        var meta = new Dictionary<string, string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM meta WHERE key LIKE 'import:%'";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) meta[reader.GetString(0)] = reader.GetString(1);
        }
        var ranges = new List<ImportRange>();
        foreach (var (k, v) in meta)
        {
            if (!k.EndsWith(":base") || !long.TryParse(v, out long b)) continue;
            string key = k.Substring(0, k.Length - ":base".Length);
            if (!meta.TryGetValue(key + ":reserved", out var res) || !long.TryParse(res, out long reserved)) continue;
            if (!meta.TryGetValue(key + ":file", out var file)) continue;
            ranges.Add(new ImportRange(key, b, b + 2 * reserved + 1, file));
        }
        return ranges;
    }

    /// <summary>Adds the derived "imported" tag to the data of the entries that came from an import.</summary>
    private static void AddImportTags(SqliteConnection conn, IEnumerable<AuditEntryDto> entries)
    {
        List<ImportRange>? ranges = null;
        foreach (var e in entries)
        {
            // Imports get ids below every captured entry
            if (e.Id > 0) continue;
            ranges ??= ImportRanges(conn);
            var range = ranges.FirstOrDefault(r => r.Contains(e.Id));
            if (range == null || (e.DataJson != null && e.DataJson.Contains("\"imported\""))) continue;
            string tag = "\"imported\":" + JsonConvert.ToString(range.TagOf(e.Id));
            e.DataJson = string.IsNullOrEmpty(e.DataJson) || e.DataJson == "{}" ? "{" + tag + "}" : "{" + tag + "," + e.DataJson.Substring(1);
        }
    }

    /// <summary>Entries are bucketed by the hour of their timestamp: ts / HourMs.</summary>
    internal const long HourMs = 3_600_000;

    /// <summary>Meta keys of the hours backfill (see <see cref="AuditDbWriter.BackfillHours"/>): the next timestamp to
    /// bucket and the newest one to.</summary>
    internal const string HoursNextKey = "hours_next", HoursEndKey = "hours_end";

    /// <summary>
    /// The lowest and highest entry id of each hour, so a time window's id bounds are read from a few hundred rows
    /// instead of every entry in the window. Kept by the writer; bounds of hours trimmed by retention may be wider
    /// than their entries, which only makes them less tight. Databases from before get theirs filled in later.
    /// </summary>
    private static void AddHours(SqliteConnection conn)
    {
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'hours'";
            if (info.ExecuteScalar() != null) return;
        }
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"CREATE TABLE hours(hour INTEGER PRIMARY KEY, lo INTEGER NOT NULL, hi INTEGER NOT NULL);
INSERT OR REPLACE INTO meta(key, value) VALUES($next, (SELECT IFNULL(MIN(ts), 1) FROM entries));
INSERT OR REPLACE INTO meta(key, value) VALUES($end, (SELECT IFNULL(MAX(ts), 0) FROM entries));";
        cmd.Parameters.AddWithValue("$next", HoursNextKey);
        cmd.Parameters.AddWithValue("$end", HoursEndKey);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>Whether the hours table covers every entry (the backfill is done).</summary>
    internal static bool HoursReady(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SELECT value FROM meta WHERE key = $next), (SELECT value FROM meta WHERE key = $end)";
        cmd.Parameters.AddWithValue("$next", HoursNextKey);
        cmd.Parameters.AddWithValue("$end", HoursEndKey);
        using var reader = cmd.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1)
            && long.TryParse(reader.GetString(0), out long next) && long.TryParse(reader.GetString(1), out long end) && next > end;
    }

    /// <summary>Meta keys of the stack code backfill (see <see cref="AuditDbWriter.BackfillCodes"/>), by entry id.</summary>
    internal const string CodesEndKey = "codes_end", CodesDoneKey = "codes_done";

    /// <summary>
    /// Like targets, stack codes are a few thousand distinct strings repeated over millions of stacks: each is stored
    /// once in <c>codes</c> and stacks keep its id (their code column is left empty), and the item filter walks
    /// ix_stacks_codeid, a fraction of the size of an index on the code text. Databases from before get the column,
    /// and their stacks are moved over later, from the oldest on; until then they keep their code, found on
    /// ix_stacks_code, which is dropped once the move is done.
    /// </summary>
    private static void AddCodeIds(SqliteConnection conn)
    {
        bool has;
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM pragma_table_info('stacks') WHERE name = 'code_id'";
            has = info.ExecuteScalar() != null;
        }
        if (!has)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"CREATE TABLE IF NOT EXISTS codes(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);
ALTER TABLE stacks ADD COLUMN code_id INTEGER;
INSERT OR REPLACE INTO meta(key, value) VALUES($end, (SELECT IFNULL(MAX(entry_id), 0) FROM stacks));
INSERT OR REPLACE INTO meta(key, value) VALUES($done, (SELECT IFNULL(MIN(entry_id), 1) - 1 FROM stacks));";
            cmd.Parameters.AddWithValue("$end", CodesEndKey);
            cmd.Parameters.AddWithValue("$done", CodesDoneKey);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        Exec(conn, "CREATE INDEX IF NOT EXISTS ix_stacks_codeid ON stacks(code_id) WHERE code_id IS NOT NULL;");
        // The stacks not moved yet are found by their code text until they are
        Exec(conn, CodesMovePending(conn, out _, out _)
            ? "CREATE INDEX IF NOT EXISTS ix_stacks_code ON stacks(code);"
            : "DROP INDEX IF EXISTS ix_stacks_code;");
    }

    /// <summary>Meta keys of the stack bytes backfill (see <see cref="AuditDbWriter.BackfillBlobs"/>), by entry id.</summary>
    internal const string BlobsEndKey = "blobs_end", BlobsDoneKey = "blobs_done";

    /// <summary>
    /// The shared stack bytes (see <see cref="StackBlobs"/>). ix_stacks_blobid tells whether any stack still has them
    /// when old entries are deleted. Databases from before get the column, and their stacks' bytes are moved over
    /// later, from the oldest on; until then they stay on the stacks.
    /// </summary>
    private static void AddStackBlobs(SqliteConnection conn)
    {
        bool has;
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM pragma_table_info('stacks') WHERE name = 'blob_id'";
            has = info.ExecuteScalar() != null;
        }
        if (!has)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"CREATE TABLE IF NOT EXISTS blobs(id INTEGER PRIMARY KEY, hash INTEGER NOT NULL, bytes BLOB NOT NULL);
ALTER TABLE stacks ADD COLUMN blob_id INTEGER;
INSERT OR REPLACE INTO meta(key, value) VALUES($end, (SELECT IFNULL(MAX(entry_id), 0) FROM stacks));
INSERT OR REPLACE INTO meta(key, value) VALUES($done, (SELECT IFNULL(MIN(entry_id), 1) - 1 FROM stacks));";
            cmd.Parameters.AddWithValue("$end", BlobsEndKey);
            cmd.Parameters.AddWithValue("$done", BlobsDoneKey);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        Exec(conn, @"CREATE INDEX IF NOT EXISTS ix_blobs_hash ON blobs(hash);
CREATE INDEX IF NOT EXISTS ix_stacks_blobid ON stacks(blob_id) WHERE blob_id IS NOT NULL;");
    }

    /// <summary>Whether stacks with entry ids in (<paramref name="done"/>, <paramref name="end"/>] may still hold their code text.</summary>
    internal static bool CodesMovePending(SqliteConnection conn, out long done, out long end)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SELECT value FROM meta WHERE key = $done), (SELECT value FROM meta WHERE key = $end)";
        cmd.Parameters.AddWithValue("$done", CodesDoneKey);
        cmd.Parameters.AddWithValue("$end", CodesEndKey);
        using var reader = cmd.ExecuteReader();
        done = end = 0;
        return reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1)
            && long.TryParse(reader.GetString(0), out done) && long.TryParse(reader.GetString(1), out end) && done < end;
    }

    /// <summary>Meta keys of the target backfill (see <see cref="AuditDbWriter.BackfillTargets"/>).</summary>
    internal const string TargetsEndKey = "targets_end", TargetsDoneKey = "targets_done";

    /// <summary>
    /// Targets are a few thousand distinct codes repeated over millions of entries, so each is stored once in
    /// <c>targets</c> and entries keep its id: smaller rows, and the text filter looks up the matching targets in the
    /// small table, then their entries on ix_entries_target, instead of reading every entry. Databases from before
    /// get the column, and their rows are moved over later, from the oldest on; until then their target stays in place.
    /// </summary>
    private static void AddTargetIds(SqliteConnection conn)
    {
        bool has;
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM pragma_table_info('entries') WHERE name = 'target_id'";
            has = info.ExecuteScalar() != null;
        }
        if (!has)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"CREATE TABLE IF NOT EXISTS targets(id INTEGER PRIMARY KEY, value TEXT NOT NULL UNIQUE);
ALTER TABLE entries ADD COLUMN target_id INTEGER;
INSERT OR REPLACE INTO meta(key, value) VALUES($end, (SELECT IFNULL(MAX(id), 0) FROM entries WHERE target IS NOT NULL));
INSERT OR REPLACE INTO meta(key, value) VALUES($done, (SELECT IFNULL(MIN(id), 1) - 1 FROM entries WHERE target IS NOT NULL));";
            cmd.Parameters.AddWithValue("$end", TargetsEndKey);
            cmd.Parameters.AddWithValue("$done", TargetsDoneKey);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        Exec(conn, "CREATE INDEX IF NOT EXISTS ix_entries_target ON entries(target_id, id) WHERE target_id IS NOT NULL;");
    }

    /// <summary>Meta keys of the fingerprint and entity id backfill (see <see cref="AuditDbWriter.BackfillFollow"/>).</summary>
    internal const string FollowEndKey = "follow_end", FollowDoneKey = "follow_done", FollowCodeOnlyKey = "follow_codeonly";
    /// <summary>Meta keys of the fingerprint refresh after <see cref="StackFingerprint.Version"/> changed: the version the stored ones have, and how far it has got.</summary>
    internal const string FollowFpVersionKey = "follow_fpv", FollowFpEndKey = "follow_fpv_end", FollowFpDoneKey = "follow_fpv_done";

    /// <summary>
    /// The columns Follow looks things up by: each stack's <see cref="StackFingerprint"/> and the entity an entry is
    /// about. Databases from before them get the columns, and their rows are filled in later, from the oldest on.
    /// </summary>
    private static void AddFollowColumns(SqliteConnection conn)
    {
        bool has;
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM pragma_table_info('stacks') WHERE name = 'fp'";
            has = info.ExecuteScalar() != null;
        }
        if (!has)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"ALTER TABLE stacks ADD COLUMN fp INTEGER;
ALTER TABLE entries ADD COLUMN entity_id INTEGER;
INSERT OR REPLACE INTO meta(key, value) VALUES($end, (SELECT IFNULL(MAX(id), 0) FROM entries));
INSERT OR REPLACE INTO meta(key, value) VALUES($done, (SELECT IFNULL(MIN(id), 1) - 1 FROM entries));";
            cmd.Parameters.AddWithValue("$end", FollowEndKey);
            cmd.Parameters.AddWithValue("$done", FollowDoneKey);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        Exec(conn, @"CREATE INDEX IF NOT EXISTS ix_stacks_fp ON stacks(fp, entry_id) WHERE fp IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_entries_entity ON entries(entity_id, id) WHERE entity_id IS NOT NULL;");
    }

    /// <summary>Meta keys of the stack name backfill: the entries before it was added, and how far it has got.</summary>
    internal const string StackNamesEndKey = "stack_names_end", StackNamesDoneKey = "stack_names_done";

    /// <summary>
    /// Databases from before stacks had a searchable name get the column, and the stacks already stored are named
    /// later by <see cref="AuditDbWriter.BackfillStackNames"/>, from their bytes.
    /// </summary>
    private static void AddStackNames(SqliteConnection conn)
    {
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM pragma_table_info('stacks') WHERE name = 'name'";
            if (info.ExecuteScalar() != null) return;
        }
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"ALTER TABLE stacks ADD COLUMN name TEXT;
INSERT OR REPLACE INTO meta(key, value) VALUES($end, (SELECT IFNULL(MAX(id), 0) FROM entries));
INSERT OR REPLACE INTO meta(key, value) VALUES($done, (SELECT IFNULL(MIN(id), 1) - 1 FROM entries));";
        cmd.Parameters.AddWithValue("$end", StackNamesEndKey);
        cmd.Parameters.AddWithValue("$done", StackNamesDoneKey);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public AuditDbWriter OpenWriter() => new(connectionString, stackCodes);

    private SqliteConnection OpenReader()
    {
        var conn = new SqliteConnection(readConnectionString);
        conn.Open();
        return conn;
    }

    internal static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Runs one page query. Blocking; call from a worker thread. The query is interrupted when
    /// <paramref name="token"/> is cancelled, so a heavy filter can't hold a reader forever.
    /// </summary>
    public AuditQueryResponse Query(AuditQueryRequest q, int maxLimit, CancellationToken token)
    {
        using var conn = OpenReader();
        using var interrupt = token.Register(() =>
        {
            try { SQLitePCL.raw.sqlite3_interrupt(conn.Handle); } catch { /* connection already closed */ }
        });
        // One snapshot for the lookups and the page, so a backfill committing in between can't move rows out of
        // the part of the query that would have found them
        Exec(conn, "BEGIN");
        try
        {
            return QueryPage(conn, q, maxLimit, token);
        }
        finally
        {
            try { Exec(conn, "ROLLBACK"); } catch { /* already ended, e.g. by an interrupt */ }
        }
    }

    private AuditQueryResponse QueryPage(SqliteConnection conn, AuditQueryRequest q, int maxLimit, CancellationToken token)
    {
        int limit = Math.Clamp(q.Limit <= 0 ? maxLimit : q.Limit, 1, maxLimit);
        // A page of newer entries walks up from AfterId, oldest first, and is turned round at the end
        bool newer = q.BeforeId == 0 && q.AfterId != 0;
        string dir = newer ? "ASC" : "DESC";
        var response = new AuditQueryResponse { Serial = q.Serial, IsContinuation = q.BeforeId != 0, IsNewer = newer,
            FollowIncomplete = q.FollowMode != FollowModes.None && FollowBackfillPending };

        List<long>? actionIds = null;
        if (q.Actions is { Count: > 0 })
        {
            actionIds = ActionIds(conn, q.Actions);
            // Nothing was ever logged under these actions
            if (actionIds.Count == 0) return response;
        }

        var where = new List<string>();
        // The id limits alone: for an entry (e.id), and for its stacks (s.entry_id), so walks on stack indexes apply them too
        string idLimits = "", stackIdLimits = "";
        using var cmd = conn.CreateCommand();
        void IdLimit(string entry, string stack)
        {
            where.Add(entry);
            idLimits += " AND " + entry;
            stackIdLimits += " AND " + stack;
        }
        if (q.BeforeId != 0)
        {
            IdLimit("e.id < $before", "s.entry_id < $before");
            cmd.Parameters.AddWithValue("$before", q.BeforeId);
        }
        else if (newer)
        {
            IdLimit("e.id > $after", "s.entry_id > $after");
            cmd.Parameters.AddWithValue("$after", q.AfterId);
        }
        if (q.FromMs > 0 || q.ToMs > 0)
        {
            string ts = "e.ts";
            var span = HoursReady(conn) ? HourIdSpan(conn, q.FromMs, q.ToMs) : WindowIdSpan(conn, q.FromMs, q.ToMs);
            if (span is { Count: 0 }) return response;
            if (span is { } s)
            {
                // Pages walk the entries by id. Bounding the walk to the ids in the window makes it start inside
                // the window, instead of stepping back to it from the newest entry, and stop at its oldest entry.
                // The + keeps SQLite on that walk: on the ts index it would sort the whole window before the first row.
                IdLimit("e.id BETWEEN $lo AND $hi", "s.entry_id BETWEEN $lo AND $hi");
                cmd.Parameters.AddWithValue("$lo", s.Lo);
                cmd.Parameters.AddWithValue("$hi", s.Hi);
                ts = "+e.ts";
            }
            if (q.FromMs > 0) { where.Add(ts + " >= $from"); cmd.Parameters.AddWithValue("$from", q.FromMs); }
            if (q.ToMs > 0) { where.Add(ts + " <= $to"); cmd.Parameters.AddWithValue("$to", q.ToMs); }
        }
        List<long>? players = null;
        string playerClause = "";
        if (!string.IsNullOrWhiteSpace(q.Player))
        {
            // Looked up first: a name nobody has matches nothing, without walking anything
            players = PlayerIds(conn, q.Player.Trim());
            if (players.Count == 0) return response;
            playerClause = $"e.actor_id IN ({string.Join(",", players)})";
            where.Add(playerClause);
        }
        string? areaClause = null;
        if (q.HasArea)
        {
            areaClause = "e.has_pos = 1 AND e.dim = $dim AND e.x BETWEEN $minx AND $maxx AND e.z BETWEEN $minz AND $maxz AND e.y BETWEEN $miny AND $maxy";
            where.Add(areaClause);
            cmd.Parameters.AddWithValue("$dim", q.Dimension);
            cmd.Parameters.AddWithValue("$minx", Math.Min(q.MinX, q.MaxX));
            cmd.Parameters.AddWithValue("$maxx", Math.Max(q.MinX, q.MaxX));
            cmd.Parameters.AddWithValue("$miny", Math.Min(q.MinY, q.MaxY));
            cmd.Parameters.AddWithValue("$maxy", Math.Max(q.MinY, q.MaxY));
            cmd.Parameters.AddWithValue("$minz", Math.Min(q.MinZ, q.MaxZ));
            cmd.Parameters.AddWithValue("$maxz", Math.Max(q.MinZ, q.MaxZ));
        }
        if (q.HasSphere)
        {
            // Trims the box to a ball: the squared distance from the centre must not exceed the squared radius
            long r = Math.Max(0, q.SphereRadius);
            where.Add("e.has_pos = 1 AND e.dim = $sdim AND (e.x - $cx) * (e.x - $cx) + (e.y - $cy) * (e.y - $cy) + (e.z - $cz) * (e.z - $cz) <= $r2");
            cmd.Parameters.AddWithValue("$sdim", q.Dimension);
            cmd.Parameters.AddWithValue("$cx", (long)q.CenterX);
            cmd.Parameters.AddWithValue("$cy", (long)q.CenterY);
            cmd.Parameters.AddWithValue("$cz", (long)q.CenterZ);
            cmd.Parameters.AddWithValue("$r2", r * r);
        }

        // The text filter matches an entry's text, its target, or the name of one of its stacks (a renamed item, a
        // book's title...). It either drives the query (see TextWalks) or, when the item filter or Follow does, is
        // one more filter on the entries they find.
        TextMatch? text = null;
        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            cmd.Parameters.AddWithValue("$text", "%" + EscapeLike(q.Text.Trim()) + "%");
            text = MatchText(conn, cmd.Parameters);
            if (text.Unmoved)
            {
                cmd.Parameters.AddWithValue("$tgdone", text.UnmovedAfter);
                cmd.Parameters.AddWithValue("$tgend", text.UnmovedTo);
            }
        }
        // Called by the branches that drive the query themselves, before they read the filters
        void TextAsFilter()
        {
            if (text != null) where.Add(TextPredicate(text));
        }

        // A small area holds few entries: they're all read on ix_entries_pos and sorted, and the item and text filters
        // check each of them, instead of walking a common item's stacks (or a pattern's targets) across the world
        bool areaDrives = false;
        if (areaClause != null && q.FollowMode is not (FollowModes.Similar or FollowModes.Entity))
        {
            long inArea = CountUpTo(conn, cmd.Parameters, "SELECT 1 FROM entries e INDEXED BY ix_entries_pos WHERE " + areaClause + idLimits, ItemSetRows);
            if (inArea == 0) return response;
            areaDrives = inArea <= ItemSetRows;
        }

        // The query that finds the page's entries, when something other than walking the entries is where to start
        string? itemEntries = null;
        // Whether itemEntries applied every filter itself, so the page needn't check them again
        bool entriesFiltered = false;
        if (q.FollowMode == FollowModes.Similar)
        {
            // Every entry with a stack like the followed one: its fingerprint's stacks, newest first on ix_stacks_fp,
            // instead of the item filter (the fingerprint already names one item)
            if (StackFingerprintOf(conn, q.FollowEntryId, q.FollowStackIndex) is not long fp) return response;
            cmd.Parameters.AddWithValue("$fp", fp);
            if (actionIds != null) where.Add($"e.action_id IN ({string.Join(",", actionIds)})");
            TextAsFilter();
            string filter = stackIdLimits + string.Concat(where.Select(w => " AND " + w));
            itemEntries = "SELECT id FROM (SELECT DISTINCT s.entry_id AS id FROM stacks s CROSS JOIN entries e ON e.id = s.entry_id"
                + " WHERE s.fp = $fp" + filter + " ORDER BY s.entry_id " + dir + " LIMIT $limit)";
        }
        else if (q.FollowMode == FollowModes.Entity)
        {
            // The entity's entries, newest first on ix_entries_entity
            if (q.FollowEntityId == 0) return response;
            cmd.Parameters.AddWithValue("$eid", q.FollowEntityId);
            if (actionIds != null) where.Add($"e.action_id IN ({string.Join(",", actionIds)})");
            TextAsFilter();
            string walkEnd = string.Concat(where.Select(w => " AND " + w)) + " ORDER BY e.id " + dir + " LIMIT $limit)";
            itemEntries = "SELECT id FROM (SELECT e.id FROM entries e INDEXED BY ix_entries_entity WHERE e.entity_id = $eid" + walkEnd;
            // A player: also what happened to them on rows of their own that are about something else (a death's corpse, the wolf that bit them)
            if (!string.IsNullOrEmpty(q.FollowPlayerUid) && PlayerId(conn, q.FollowPlayerUid) is long player)
            {
                cmd.Parameters.AddWithValue("$fplayer", player);
                foreach (long action in ActionIds(conn, OwnPlayerActions))
                {
                    if (actionIds != null && !actionIds.Contains(action)) continue;
                    // On the index with fewer of them: everyone's deaths, or everything the player did. Each row is
                    // checked against the other index alone, so only the player's own are read from the table
                    string ofAction = "action_id = " + action, ofPlayer = "actor_id = $fplayer";
                    long actions = CountUpTo(conn, cmd.Parameters, "SELECT 1 FROM entries e INDEXED BY ix_entries_action WHERE e." + ofAction + idLimits, LeaderRows);
                    long own = CountUpTo(conn, cmd.Parameters, "SELECT 1 FROM entries e INDEXED BY ix_entries_actor WHERE e." + ofPlayer + idLimits, LeaderRows);
                    var (lead, leadIndex, check, checkIndex) = own < actions
                        ? (ofPlayer, "ix_entries_actor", ofAction, "ix_entries_action") : (ofAction, "ix_entries_action", ofPlayer, "ix_entries_actor");
                    itemEntries += $" UNION SELECT id FROM (SELECT e.id FROM entries k INDEXED BY {leadIndex} CROSS JOIN entries c INDEXED BY {checkIndex} ON c.{check} AND c.id = k.id"
                        + $" CROSS JOIN entries e ON e.id = k.id WHERE k.{lead}" + idLimits.Replace("e.id", "k.id") + string.Concat(where.Select(w => " AND " + w))
                        + $" ORDER BY k.id {dir} LIMIT $limit)";
                }
            }
        }
        else if (areaDrives)
        {
            if (ItemFilterCodes(conn, q) is { } areaCodes)
            {
                if (areaCodes.Count == 0 || ResolveCodes(conn, cmd.Parameters, areaCodes) is not { } areaRefs) return response;
                where.Add(StacksOfItemPredicate(areaRefs));
            }
            if (actionIds != null) where.Add($"+e.action_id IN ({string.Join(",", actionIds)})");
            TextAsFilter();
            itemEntries = "SELECT e.id FROM entries e INDEXED BY ix_entries_pos WHERE " + string.Join(" AND ", where);
            entriesFiltered = true;
        }
        else if (ItemFilterCodes(conn, q) is { } codes)
        {
            // Walking the entries newest-first and checking their stacks reads on until it has a page of matches:
            // the whole table for a rare item, and every entry of the actions for an item they seldom touch
            if (codes.Count == 0 || ResolveCodes(conn, cmd.Parameters, codes) is not { } refs) return response;
            // Starting from the item's stacks, the actions are one more filter
            string? actionFilter = actionIds == null ? null : $"e.action_id IN ({string.Join(",", actionIds)})";
            // Another filter may have far fewer candidates than the item's stacks: a rare action, or a narrow text.
            // Each is counted no further than LeaderRows; the smallest leads, and the item is checked on its entries
            string? leader = null;
            long leaderRows = LeaderRows;
            if (actionFilter != null)
            {
                long n = CountUpTo(conn, cmd.Parameters, "SELECT 1 FROM entries e INDEXED BY ix_entries_action WHERE " + actionFilter + idLimits, LeaderRows);
                if (n <= leaderRows) { leader = "actions"; leaderRows = n; }
            }
            if (text != null && TextRows(conn, cmd.Parameters, text, idLimits, stackIdLimits, leaderRows) is long textRows && (leader == null || textRows < leaderRows))
            {
                leader = "text";
                leaderRows = textRows;
            }
            if (leader != null && ItemStackRows(conn, cmd.Parameters, refs, stackIdLimits, leaderRows) > leaderRows)
            {
                where.Add(StacksOfItemPredicate(refs));
                if (leader == "actions")
                {
                    // Every entry of the actions, sorted by the page
                    TextAsFilter();
                    itemEntries = "SELECT e.id FROM entries e INDEXED BY ix_entries_action WHERE " + actionFilter + string.Concat(where.Select(w => " AND " + w));
                    entriesFiltered = true;
                }
                // Otherwise the text filter leads below, the item (and any actions) checked on its walks
            }
            else if (codes.Count <= MaxItemCodeWalks)
            {
                // Each code is walked newest-first on ix_stacks_codeid, joined to its entries for the other filters, and
                // each walk stops after a page; UNION merges them and drops an entry found under two of the codes
                if (actionFilter != null) where.Add(actionFilter);
                TextAsFilter();
                string filter = stackIdLimits + string.Concat(where.Select(w => " AND " + w));
                string walkEnd = filter + " ORDER BY s.entry_id " + dir + " LIMIT $limit)";
                var walks = new List<string>();
                foreach (long id in refs.Ids)
                {
                    walks.Add("SELECT id FROM (SELECT DISTINCT s.entry_id AS id FROM stacks s INDEXED BY ix_stacks_codeid CROSS JOIN entries e ON e.id = s.entry_id"
                        + " WHERE s.code_id = " + id + walkEnd);
                }
                if (refs.Unmoved)
                {
                    // The stacks the code backfill hasn't reached yet, by their code text
                    for (int i = 0; i < codes.Count; i++)
                    {
                        cmd.Parameters.AddWithValue("$code" + i, codes[i]);
                        walks.Add("SELECT id FROM (SELECT DISTINCT s.entry_id AS id FROM stacks s INDEXED BY ix_stacks_code CROSS JOIN entries e ON e.id = s.entry_id"
                            + " WHERE s.code = $code" + i + UnmovedStacks + walkEnd);
                    }
                }
                if (walks.Count == 0) return response;
                itemEntries = string.Join(" UNION ", walks);
            }
            else
            {
                // Too many codes to walk one by one. If they have few stacks, take all of their entries and sort them
                string stacksOfItem = "FROM stacks s INDEXED BY ix_stacks_codeid WHERE s.code_id IN (SELECT value FROM json_each($itemIds))" + stackIdLimits;
                string? unmovedOfItem = refs.Unmoved
                    ? "FROM stacks s INDEXED BY ix_stacks_code WHERE s.code IN (SELECT value FROM json_each($items))" + UnmovedStacks + stackIdLimits
                    : null;
                long few = CountUpTo(conn, cmd.Parameters, "SELECT 1 " + stacksOfItem, ItemSetRows);
                if (unmovedOfItem != null && few <= ItemSetRows) few += CountUpTo(conn, cmd.Parameters, "SELECT 1 " + unmovedOfItem, ItemSetRows);
                if (few <= ItemSetRows)
                {
                    if (actionFilter != null) where.Add(actionFilter);
                    TextAsFilter();
                    itemEntries = "SELECT s.entry_id AS id " + stacksOfItem + (unmovedOfItem != null ? " UNION SELECT s.entry_id AS id " + unmovedOfItem : "");
                }
                else
                {
                    // A broad search over common items (with common actions, or a broad text, if any): the stacks
                    // themselves, newest first on their primary key, each code looked up in the set. Unlike walking the
                    // entries, entries without stacks are never read, and an entry is only read for the other filters
                    // once one of its stacks matches
                    if (actionFilter != null) where.Add("+" + actionFilter);
                    TextAsFilter();
                    string filter = string.Concat(where.Select(w => " AND " + w));
                    itemEntries = "SELECT id FROM (SELECT DISTINCT s.entry_id AS id FROM stacks s NOT INDEXED"
                        + (where.Count > 0 ? " CROSS JOIN entries e ON e.id = s.entry_id" : "")
                        + " WHERE " + StackCodeMatch(refs) + stackIdLimits + filter
                        + " ORDER BY s.entry_id " + dir + " LIMIT $limit)";
                }
            }
        }
        if (itemEntries == null && text != null)
        {
            itemEntries = TextWalks(conn, cmd.Parameters, text, where, actionIds, idLimits, stackIdLimits, dir);
            entriesFiltered = true;
        }

        const string joins = " JOIN actions a ON a.id = e.action_id LEFT JOIN players p ON p.id = e.actor_id LEFT JOIN targets t ON t.id = e.target_id";
        var sql = new StringBuilder("SELECT e.id, e.ts, a.code, p.uid, p.name, e.has_pos, e.dim, e.x, e.y, e.z, IFNULL(t.value, e.target), e.qty, e.text, e.data");
        if (itemEntries != null)
        {
            // CROSS JOIN keeps the item's entries as the outer loop. The filters run again on them, which the walks
            // above already did, but there are at most a page per code, or ItemSetRows in all
            sql.Append(" FROM (").Append(itemEntries).Append(") k CROSS JOIN entries e ON e.id = k.id").Append(joins);
            if (where.Count > 0 && !entriesFiltered) sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        }
        else if (actionIds == null && players is { Count: > 1 })
        {
            sql.Append(" FROM (").Append(PlayerWalks(players, string.Concat(where.Where(w => w != playerClause).Select(w => " AND " + w)), dir))
                .Append(") k CROSS JOIN entries e ON e.id = k.id").Append(joins);
        }
        else if (actionIds == null)
        {
            sql.Append(" FROM entries e").Append(joins);
            if (where.Count > 0) sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        }
        else
        {
            sql.Append(" FROM (").Append(ActionWalks(actionIds, string.Concat(where.Select(w => " AND " + w)), dir))
                .Append(") k JOIN entries e ON e.id = k.id").Append(joins);
        }
        // One extra row tells whether there's another page
        sql.Append(" ORDER BY e.id ").Append(dir).Append(" LIMIT $limit");
        cmd.Parameters.AddWithValue("$limit", limit + 1);
        cmd.CommandText = sql.ToString();

        var byId = new Dictionary<long, AuditEntryDto>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (response.Entries.Count == limit)
                {
                    if (newer) response.NextAfterId = response.Entries[^1].Id;
                    else response.NextBeforeId = response.Entries[^1].Id;
                    break;
                }
                var e = new AuditEntryDto
                {
                    Id = reader.GetInt64(0),
                    TimestampMs = reader.GetInt64(1),
                    Action = reader.GetString(2),
                    ActorUid = reader.IsDBNull(3) ? null : reader.GetString(3),
                    ActorName = reader.IsDBNull(4) ? null : reader.GetString(4),
                    HasPosition = reader.GetInt32(5) != 0,
                    Dimension = reader.GetInt32(6),
                    X = reader.GetInt32(7),
                    Y = reader.GetInt32(8),
                    Z = reader.GetInt32(9),
                    Target = reader.IsDBNull(10) ? null : reader.GetString(10),
                    Quantity = reader.GetInt32(11),
                    Text = reader.IsDBNull(12) ? null : reader.GetString(12),
                    DataJson = reader.IsDBNull(13) ? null : reader.GetString(13),
                };
                response.Entries.Add(e);
                byId[e.Id] = e;
            }
        }
        // Newest first, like every other page
        if (newer) response.Entries.Reverse();
        AddImportTags(conn, response.Entries);

        if (byId.Count > 0)
        {
            using var scmd = conn.CreateCommand();
            scmd.CommandText = $"SELECT s.entry_id, s.idx, s.role, s.class, IFNULL(c.code, s.code), s.qty, {StackBlobs.Columns} FROM stacks s LEFT JOIN codes c ON c.id = s.code_id WHERE s.entry_id IN ({string.Join(",", byId.Keys)}) ORDER BY s.entry_id, s.idx";
            using var reader = scmd.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                byId[reader.GetInt64(0)].Stacks.Add(new AuditStackDto
                {
                    Index = reader.GetInt32(1),
                    Role = reader.GetInt32(2),
                    Class = reader.GetInt32(3),
                    Code = reader.GetString(4),
                    Quantity = reader.GetInt32(5),
                    Bytes = StackBlobs.Read(reader, 6),
                });
            }
        }

        return response;
    }

    /// <summary>
    /// Each action walked newest-first on ix_entries_action, each walk stopping after a page, merged by the caller.
    /// "action_id IN (...)" would make SQLite gather and sort every entry of those actions before returning the first
    /// row: seconds per page for common ones like breaking blocks.
    /// </summary>
    private static string ActionWalks(List<long> actionIds, string filter, string dir)
    {
        var sql = new StringBuilder();
        for (int i = 0; i < actionIds.Count; i++)
        {
            if (i > 0) sql.Append(" UNION ALL ");
            sql.Append("SELECT id FROM (SELECT e.id FROM entries e WHERE e.action_id = ").Append(actionIds[i])
                .Append(filter).Append(" ORDER BY e.id ").Append(dir).Append(" LIMIT $limit)");
        }
        return sql.ToString();
    }

    /// <summary>
    /// The same for a name several players match: each player walked newest-first on ix_entries_actor. The walks are
    /// grouped, since SQLite takes at most 500 in one UNION ALL.
    /// </summary>
    private static string PlayerWalks(List<long> playerIds, string filter, string dir)
    {
        var groups = playerIds.Chunk(200).Select(chunk => "SELECT id FROM (" + string.Join(" UNION ALL ", chunk.Select(id =>
            $"SELECT id FROM (SELECT e.id FROM entries e INDEXED BY ix_entries_actor WHERE e.actor_id = {id}{filter} ORDER BY e.id {dir} LIMIT $limit)"))
            + $" ORDER BY id {dir} LIMIT $limit)");
        return string.Join(" UNION ALL ", groups);
    }

    /// <summary>
    /// The most candidates a filter other than the item may have to lead an item query: they are all read and the
    /// item checked on each, at most this many primary key reads, instead of walking the item's stacks.
    /// </summary>
    private const int LeaderRows = 100_000;

    /// <summary>The item filter's stacks within the id limits, counted no further than one past <paramref name="max"/>.</summary>
    private static long ItemStackRows(SqliteConnection conn, SqliteParameterCollection parameters, CodeRefs refs, string stackIdLimits, long max)
    {
        int cap = (int)Math.Min(max, int.MaxValue - 1);
        long n = CountUpTo(conn, parameters, "SELECT 1 FROM stacks s INDEXED BY ix_stacks_codeid WHERE s.code_id IN (SELECT value FROM json_each($itemIds))" + stackIdLimits, cap);
        if (refs.Unmoved && n <= max)
        {
            n += CountUpTo(conn, parameters, "SELECT 1 FROM stacks s INDEXED BY ix_stacks_code WHERE s.code IN (SELECT value FROM json_each($items))" + UnmovedStacks + stackIdLimits, cap);
        }
        return n;
    }

    /// <summary>
    /// The text filter's candidates within the id limits: entries with a matching target or text, and stacks with a
    /// matching name, counted no further than <paramref name="max"/>. Null when there are more, or while targets
    /// are still being moved (those can't be counted on an index).
    /// </summary>
    private static long? TextRows(SqliteConnection conn, SqliteParameterCollection parameters, TextMatch text, string idLimits, string stackIdLimits, long max)
    {
        if (text.Unmoved) return null;
        int cap = (int)Math.Min(max, int.MaxValue - 1);
        long n = 0;
        if (text.AnyTarget)
        {
            string targets = text.TargetIds != null ? "(" + string.Join(",", text.TargetIds) + ")" : MatchingTargets;
            n += CountUpTo(conn, parameters, "SELECT 1 FROM entries e INDEXED BY ix_entries_target WHERE e.target_id IN " + targets + idLimits, cap);
            if (n > max) return null;
        }
        n += CountUpTo(conn, parameters, "SELECT 1 FROM entries e INDEXED BY ix_entries_text WHERE e.text IS NOT NULL AND e.text LIKE $text ESCAPE '\\'" + idLimits, cap);
        if (n > max) return null;
        n += CountUpTo(conn, parameters, "SELECT 1 FROM stacks s INDEXED BY ix_stacks_name WHERE s.name IS NOT NULL AND s.name LIKE $text ESCAPE '\\'" + stackIdLimits, cap);
        return n > max ? null : n;
    }

    /// <summary>The item filter's codes as stored: their ids ($itemIds), and their text ($items) for stacks not moved yet.</summary>
    private sealed class CodeRefs
    {
        public List<long> Ids = new();
        /// <summary>Stacks with entry ids in ($cdone, $cend] may still hold their code text instead of an id.</summary>
        public bool Unmoved;
    }

    /// <summary>The stacks the code backfill may not have reached yet (with ix_stacks_code, in that id range).</summary>
    private const string UnmovedStacks = " AND s.code_id IS NULL AND s.entry_id > $cdone AND s.entry_id <= $cend";

    /// <summary>
    /// Looks up the ids of the item filter's codes and adds the parameters the item queries use. Null when no stack
    /// can have any of them.
    /// </summary>
    private static CodeRefs? ResolveCodes(SqliteConnection conn, SqliteParameterCollection parameters, List<string> codes)
    {
        var refs = new CodeRefs();
        string json = JsonConvert.SerializeObject(codes);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM codes WHERE code IN (SELECT value FROM json_each($c))";
            cmd.Parameters.AddWithValue("$c", json);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) refs.Ids.Add(reader.GetInt64(0));
        }
        if (CodesMovePending(conn, out long done, out long end))
        {
            refs.Unmoved = true;
            parameters.AddWithValue("$cdone", done);
            parameters.AddWithValue("$cend", end);
            parameters.AddWithValue("$items", json);
        }
        else if (refs.Ids.Count == 0) return null;
        parameters.AddWithValue("$itemIds", JsonConvert.SerializeObject(refs.Ids));
        return refs;
    }

    /// <summary>
    /// Whether stack s has one of the item filter's codes, checked on the row: for walks on the primary key. The +
    /// matters: on an index, SQLite would probe every code of the set for every stack.
    /// </summary>
    private static string StackCodeMatch(CodeRefs refs) => refs.Unmoved
        ? "(+s.code_id IN (SELECT value FROM json_each($itemIds)) OR (s.code_id IS NULL AND +s.code IN (SELECT value FROM json_each($items))))"
        : "+s.code_id IN (SELECT value FROM json_each($itemIds))";

    /// <summary>The item filter as a check on one entry (e): the entry's few stacks read on the primary key.</summary>
    private static string StacksOfItemPredicate(CodeRefs refs) =>
        "EXISTS (SELECT 1 FROM stacks s NOT INDEXED WHERE s.entry_id = e.id AND " + StackCodeMatch(refs) + ")";

    /// <summary>What happens to a player on rows of their own, listed when the player is followed.</summary>
    private static readonly List<string> OwnPlayerActions = new() { AuditActions.PlayerDeath, AuditActions.PlayerHurt };

    private static long? PlayerId(SqliteConnection conn, string uid)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM players WHERE uid = $uid";
        cmd.Parameters.AddWithValue("$uid", uid);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>The players whose name contains the text, or whose uid is it.</summary>
    private static List<long> PlayerIds(SqliteConnection conn, string player)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM players WHERE name LIKE $player ESCAPE '\\' OR uid = $exact";
        cmd.Parameters.AddWithValue("$player", "%" + EscapeLike(player) + "%");
        cmd.Parameters.AddWithValue("$exact", player);
        var ids = new List<long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>What the text filter's pattern ($text) matches outside the entries themselves.</summary>
    private sealed class TextMatch
    {
        /// <summary>The matching targets' ids, when there are at most <see cref="MaxTargetWalks"/>; otherwise null.</summary>
        public List<long>? TargetIds;
        /// <summary>Whether any target matches.</summary>
        public bool AnyTarget;
        /// <summary>Entries in (<see cref="UnmovedAfter"/>, <see cref="UnmovedTo"/>] may still hold their target in place.</summary>
        public bool Unmoved;
        public long UnmovedAfter, UnmovedTo;
    }

    /// <summary>A text filter matching at most this many targets walks each one's entries on ix_entries_target.</summary>
    private const int MaxTargetWalks = 100;

    /// <summary>The targets the pattern matches, read from the small targets table, and how far the target backfill is.</summary>
    private static TextMatch MatchText(SqliteConnection conn, SqliteParameterCollection parameters)
    {
        var match = new TextMatch();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM targets WHERE value LIKE $text ESCAPE '\\' LIMIT " + (MaxTargetWalks + 1);
            cmd.Parameters.AddWithValue("$text", parameters["$text"].Value);
            var ids = new List<long>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) ids.Add(reader.GetInt64(0));
            match.AnyTarget = ids.Count > 0;
            if (ids.Count <= MaxTargetWalks) match.TargetIds = ids;
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT (SELECT value FROM meta WHERE key = $done), (SELECT value FROM meta WHERE key = $end)";
            cmd.Parameters.AddWithValue("$done", TargetsDoneKey);
            cmd.Parameters.AddWithValue("$end", TargetsEndKey);
            using var reader = cmd.ExecuteReader();
            if (reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1)
                && long.TryParse(reader.GetString(0), out long done) && long.TryParse(reader.GetString(1), out long end) && done < end)
            {
                match.Unmoved = true;
                match.UnmovedAfter = done;
                match.UnmovedTo = end;
            }
        }
        return match;
    }

    /// <summary>The matching targets as an SQL set, read once per statement from the targets table.</summary>
    private const string MatchingTargets = "(SELECT id FROM targets WHERE value LIKE $text ESCAPE '\\')";

    /// <summary>The text filter as a check on one entry (e), for when something else finds the entries.</summary>
    private static string TextPredicate(TextMatch text)
    {
        var terms = new List<string> { "e.text LIKE $text ESCAPE '\\'" };
        if (text.AnyTarget) terms.Add("e.target_id IN " + MatchingTargets);
        if (text.Unmoved) terms.Add("(e.id > $tgdone AND e.id <= $tgend AND e.target LIKE $text ESCAPE '\\')");
        terms.Add("EXISTS (SELECT 1 FROM stacks sn INDEXED BY ix_stacks_name WHERE sn.entry_id = e.id AND sn.name IS NOT NULL AND sn.name LIKE $text ESCAPE '\\')");
        return "(" + string.Join(" OR ", terms) + ")";
    }

    /// <summary>
    /// The text filter driving the query: its matches are the union of the entries with a matching target, text or
    /// stack name, so each source is walked newest-first on its own index with the other filters, each walk stopping
    /// after a page. Text and stack names are sparse and their indexes small; targets are looked up by id.
    /// </summary>
    private static string TextWalks(SqliteConnection conn, SqliteParameterCollection parameters, TextMatch text, List<string> where,
        List<long>? actionIds, string idLimits, string stackIdLimits, string dir)
    {
        // The + keeps SQLite on each walk's own index instead of gathering an action's entries and sorting them
        string actionFilter = actionIds == null ? "" : $" AND +e.action_id IN ({string.Join(",", actionIds)})";
        string others = string.Concat(where.Select(w => " AND " + w));
        string filter = others + actionFilter;
        string order = " ORDER BY e.id " + dir + " LIMIT $limit";
        var parts = new List<string>();

        if (text.TargetIds != null)
        {
            // Few matching targets: each one's entries newest-first
            foreach (long id in text.TargetIds)
            {
                parts.Add("SELECT e.id FROM entries e INDEXED BY ix_entries_target WHERE e.target_id = " + id + filter + order);
            }
        }
        else if (CountUpTo(conn, parameters, "SELECT 1 FROM entries e INDEXED BY ix_entries_target WHERE e.target_id IN " + MatchingTargets + idLimits, ItemSetRows) <= ItemSetRows)
        {
            // Many targets with few entries between them: all of those entries, sorted by the page
            parts.Add("SELECT e.id FROM entries e INDEXED BY ix_entries_target WHERE e.target_id IN " + MatchingTargets + filter);
        }
        else
        {
            // A broad pattern ("game", "stone"): walking the entries (or actions) finds a page of matches soon
            string broad = " AND +e.target_id IN " + MatchingTargets + others;
            parts.Add(actionIds == null ? "SELECT e.id FROM entries e WHERE 1" + broad + order : ActionWalks(actionIds, broad, dir));
        }

        parts.Add("SELECT e.id FROM entries e INDEXED BY ix_entries_text WHERE e.text IS NOT NULL AND e.text LIKE $text ESCAPE '\\'" + filter + order);

        // The entry is only joined when there is something to check on it: the stack index already has the id limits
        string join = filter != idLimits ? " CROSS JOIN entries e ON e.id = s.entry_id" : "";
        string nameFilter = join.Length > 0 ? stackIdLimits + filter : stackIdLimits;
        parts.Add("SELECT DISTINCT s.entry_id AS id FROM stacks s INDEXED BY ix_stacks_name" + join
            + " WHERE s.name IS NOT NULL AND s.name LIKE $text ESCAPE '\\'" + nameFilter + " ORDER BY s.entry_id " + dir + " LIMIT $limit");

        if (text.Unmoved)
        {
            // Entries the target backfill hasn't reached yet still hold their target text
            parts.Add("SELECT e.id FROM entries e WHERE e.id > $tgdone AND e.id <= $tgend AND e.target LIKE $text ESCAPE '\\'" + filter + order);
        }
        // Each part ends in its own ORDER BY and LIMIT, so it goes in a subquery; UNION drops an entry found twice
        return string.Join(" UNION ", parts.Select(p => "SELECT id FROM (" + p + ")"));
    }

    /// <summary>The fingerprint of one stored stack, or null when it has none (yet).</summary>
    internal static long? StackFingerprintOf(SqliteConnection conn, long entryId, int index)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT s.fp, s.class, IFNULL(c.code, s.code), {StackBlobs.Columns} FROM stacks s LEFT JOIN codes c ON c.id = s.code_id WHERE s.entry_id = $e AND s.idx = $i";
        cmd.Parameters.AddWithValue("$e", entryId);
        cmd.Parameters.AddWithValue("$i", index);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        if (!reader.IsDBNull(0)) return reader.GetInt64(0);
        // Not backfilled yet: worked out from its bytes, the same way the writer would
        return StackFingerprint.FromBytes(StackBlobs.Read(reader, 3), reader.GetInt32(1), reader.GetString(2));
    }

    /// <summary>
    /// Follows a stack from holder to holder (see <see cref="AuditTrail"/>). Blocking; call from a worker thread.
    /// The entries come newest first, with the followed stack and uncertain hops marked.
    /// </summary>
    public AuditQueryResponse QueryTrail(AuditQueryRequest q, AuditTrail.Options options, CancellationToken token)
    {
        var response = new AuditQueryResponse { Serial = q.Serial, IsTrail = true, FollowIncomplete = FollowBackfillPending };
        using var conn = OpenReader();
        using var interrupt = token.Register(() =>
        {
            try { SQLitePCL.raw.sqlite3_interrupt(conn.Handle); } catch { /* connection already closed */ }
        });
        var choices = new Dictionary<AuditTrail.Choice, (long, int)>();
        for (int i = 0; i + 4 < q.TrailChoices.Count; i += 5)
        {
            var c = q.TrailChoices;
            choices[new AuditTrail.Choice(c[i], (int)c[i + 1], c[i + 2] != 0)] = (c[i + 3], (int)c[i + 4]);
        }
        var trail = new AuditTrail(conn, options, token, choices).Walk(q.FollowEntryId, q.FollowStackIndex);
        if (trail == null) return response;
        response.TrailCutNewest = trail.CutNewest;
        response.TrailCutOldest = trail.CutOldest;
        var byId = LoadEntries(conn, trail.Hops.Select(h => h.EntryId).Concat(trail.Branches.Select(b => b.ToEntry)).Distinct().ToList(), token);
        void Add(long entryId, int stack, Action<AuditEntryDto> set)
        {
            if (!byId.TryGetValue(entryId, out var e)) return;
            // An entry listed twice (the same stack taken and put back in one row, a branch) is copied
            var copy = response.Entries.Any(x => x.Id == e.Id) ? Clone(e) : e;
            copy.TrailStack = stack;
            set(copy);
            response.Entries.Add(copy);
        }
        // Oldest first here: each fork's other ways sit right next to the hop they fork from, on the side they lead to
        void Branches(AuditTrail.Hop hop, bool forward)
        {
            foreach (var b in trail.Branches.Where(b => b.FromEntry == hop.EntryId && b.FromIdx == hop.StackIndex && b.Forward == forward))
            {
                Add(b.ToEntry, b.ToIdx, x =>
                {
                    x.TrailBranch = true;
                    x.Uncertain = true;
                    x.BranchFromId = b.FromEntry;
                    x.BranchFromStack = b.FromIdx;
                    x.BranchForward = forward;
                });
            }
        }
        foreach (var hop in trail.Hops)
        {
            Branches(hop, forward: false);
            Add(hop.EntryId, hop.StackIndex, x =>
            {
                x.Uncertain = hop.Uncertain;
                x.TrailMade = hop.Made;
            });
            Branches(hop, forward: true);
        }
        // Newest first, like every other list in the browser
        response.Entries.Reverse();
        return response;
    }

    private static AuditEntryDto Clone(AuditEntryDto e) => new()
    {
        Id = e.Id, TimestampMs = e.TimestampMs, Action = e.Action, ActorUid = e.ActorUid, ActorName = e.ActorName,
        HasPosition = e.HasPosition, Dimension = e.Dimension, X = e.X, Y = e.Y, Z = e.Z, Target = e.Target,
        Quantity = e.Quantity, Text = e.Text, DataJson = e.DataJson, Stacks = e.Stacks,
    };

    /// <summary>The entries with these ids and their stacks.</summary>
    private static Dictionary<long, AuditEntryDto> LoadEntries(SqliteConnection conn, List<long> ids, CancellationToken token)
    {
        var byId = new Dictionary<long, AuditEntryDto>();
        if (ids.Count == 0) return byId;
        string list = string.Join(",", ids);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT e.id, e.ts, a.code, p.uid, p.name, e.has_pos, e.dim, e.x, e.y, e.z, IFNULL(t.value, e.target), e.qty, e.text, e.data"
                + " FROM entries e JOIN actions a ON a.id = e.action_id LEFT JOIN players p ON p.id = e.actor_id LEFT JOIN targets t ON t.id = e.target_id"
                + $" WHERE e.id IN ({list})";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var e = new AuditEntryDto
                {
                    Id = reader.GetInt64(0),
                    TimestampMs = reader.GetInt64(1),
                    Action = reader.GetString(2),
                    ActorUid = reader.IsDBNull(3) ? null : reader.GetString(3),
                    ActorName = reader.IsDBNull(4) ? null : reader.GetString(4),
                    HasPosition = reader.GetInt32(5) != 0,
                    Dimension = reader.GetInt32(6),
                    X = reader.GetInt32(7),
                    Y = reader.GetInt32(8),
                    Z = reader.GetInt32(9),
                    Target = reader.IsDBNull(10) ? null : reader.GetString(10),
                    Quantity = reader.GetInt32(11),
                    Text = reader.IsDBNull(12) ? null : reader.GetString(12),
                    DataJson = reader.IsDBNull(13) ? null : reader.GetString(13),
                };
                byId[e.Id] = e;
            }
        }
        AddImportTags(conn, byId.Values);
        using (var scmd = conn.CreateCommand())
        {
            scmd.CommandText = $"SELECT s.entry_id, s.idx, s.role, s.class, IFNULL(c.code, s.code), s.qty, {StackBlobs.Columns} FROM stacks s LEFT JOIN codes c ON c.id = s.code_id WHERE s.entry_id IN ({list}) ORDER BY s.entry_id, s.idx";
            using var reader = scmd.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (!byId.TryGetValue(reader.GetInt64(0), out var e)) continue;
                e.Stacks.Add(new AuditStackDto
                {
                    Index = reader.GetInt32(1),
                    Role = reader.GetInt32(2),
                    Class = reader.GetInt32(3),
                    Code = reader.GetString(4),
                    Quantity = reader.GetInt32(5),
                    Bytes = StackBlobs.Read(reader, 6),
                });
            }
        }
        return byId;
    }

    /// <summary>The ids of the given action codes (at most 64); codes never logged have none.</summary>
    private static List<long> ActionIds(SqliteConnection conn, List<string> codes)
    {
        using var cmd = conn.CreateCommand();
        var names = new List<string>();
        for (int i = 0; i < codes.Count && i < 64; i++)
        {
            names.Add("$a" + i);
            cmd.Parameters.AddWithValue("$a" + i, codes[i]);
        }
        cmd.CommandText = $"SELECT id FROM actions WHERE code IN ({string.Join(",", names)})";
        var ids = new List<long>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    /// <summary>An item filter matching at most this many codes walks each code's stacks. Each walk is a branch of one
    /// compound query, and SQLite allows 500; past about a hundred, the walks together take longer than other ways.</summary>
    private const int MaxItemCodeWalks = 100;

    /// <summary>When the item filter matches more codes than that: with at most this many stacks, its entries are
    /// read from the stacks and sorted; with more, found by walking the entries.</summary>
    private const int ItemSetRows = 20_000;

    /// <summary>Rows <paramref name="select"/> returns, counting no further than one past <paramref name="max"/>.</summary>
    private static long CountUpTo(SqliteConnection conn, SqliteParameterCollection parameters, string select, int max)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM ({select} LIMIT {max + 1})";
        foreach (SqliteParameter p in parameters) cmd.Parameters.AddWithValue(p.ParameterName, p.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Every distinct stack code stored, so the item filter's substring is matched against these instead of every
    /// stack. Filled from the database on first use; the writer adds each code it stores. Codes whose stacks were
    /// since deleted stay, and simply match no entries.
    /// </summary>
    private readonly StackCodeSet stackCodes = new();
    private readonly object stackCodesLoadLock = new();
    private volatile bool stackCodesLoaded;

    /// <summary>
    /// The stored stack codes from index <paramref name="from"/> of their list on (the list only grows), for the item
    /// picker. Blocking on the first call, which reads the codes from the database; after that it's memory only.
    /// </summary>
    public (int From, List<string> Codes) LoggedStackCodes(int from)
    {
        if (!stackCodesLoaded)
        {
            using var conn = OpenReader();
            // One snapshot: the old code index the load may walk can't be dropped halfway
            Exec(conn, "BEGIN");
            try { EnsureStackCodes(conn); }
            finally { try { Exec(conn, "ROLLBACK"); } catch { /* already ended */ } }
        }
        if (from < 0 || from > stackCodes.Count) from = 0;
        return (from, stackCodes.From(from));
    }

    /// <summary>
    /// The stored codes an item filter matches: the exact codes that were stored, and every stored code containing a
    /// pattern (ignoring case). Each code once, at most <see cref="AuditQueryRequest.MaxItemCodes"/> exact codes and
    /// <see cref="AuditQueryRequest.MaxItemPatterns"/> patterns are used. Null when the query has no item filter.
    /// </summary>
    private List<string>? ItemFilterCodes(SqliteConnection conn, AuditQueryRequest q)
    {
        var patterns = new List<string>();
        if (!string.IsNullOrWhiteSpace(q.ItemCode)) patterns.Add(q.ItemCode.Trim());
        foreach (string p in q.ItemPatterns ?? new List<string>())
        {
            if (patterns.Count >= AuditQueryRequest.MaxItemPatterns) break;
            if (!string.IsNullOrWhiteSpace(p) && !patterns.Contains(p.Trim(), StringComparer.OrdinalIgnoreCase)) patterns.Add(p.Trim());
        }
        var exact = (q.ItemCodes ?? new List<string>()).Where(c => !string.IsNullOrWhiteSpace(c)).Take(AuditQueryRequest.MaxItemCodes).ToList();
        if (patterns.Count == 0 && exact.Count == 0) return null;

        EnsureStackCodes(conn);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        // Codes never stored match nothing, so they never reach SQL
        foreach (string c in exact)
        {
            string code = c.Trim();
            if (stackCodes.Contains(code)) codes.Add(code);
        }
        if (patterns.Count > 0)
        {
            foreach (string code in stackCodes.All())
            {
                foreach (string p in patterns)
                {
                    if (code.Contains(p, StringComparison.OrdinalIgnoreCase))
                    {
                        codes.Add(code);
                        break;
                    }
                }
            }
        }
        return codes.ToList();
    }

    /// <summary>Reads every distinct stored stack code into <see cref="stackCodes"/>, the first time it's needed.</summary>
    private void EnsureStackCodes(SqliteConnection conn)
    {
        if (!stackCodesLoaded)
        {
            lock (stackCodesLoadLock)
            {
                if (!stackCodesLoaded)
                {
                    // Codes the writer adds meanwhile are kept, so none written during the load is missed
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT code FROM codes ORDER BY id";
                        using var reader = cmd.ExecuteReader();
                        while (reader.Read()) stackCodes.Add(reader.GetString(0));
                    }
                    if (CodesMovePending(conn, out _, out _))
                    {
                        // Stacks not moved yet: hops from each distinct code to the next on ix_stacks_code, one seek per
                        // code, not a read of every stack. Moved stacks have an empty code, which the first hop passes
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "SELECT MIN(code) FROM stacks INDEXED BY ix_stacks_code WHERE code > $prev";
                        var prev = cmd.Parameters.AddWithValue("$prev", "");
                        while (cmd.ExecuteScalar() is string code)
                        {
                            stackCodes.Add(code);
                            prev.Value = code;
                        }
                    }
                    stackCodesLoaded = true;
                }
            }
        }
    }

    /// <summary>
    /// The lowest and highest id among the entries in a time window (0 = unbounded end): the hours wholly inside it
    /// from the hours table, the partial hours at its ends from the ts index, which reads at most an hour of entries
    /// each. Count 0 means the window is empty; otherwise it's 1, as the entries aren't counted.
    /// </summary>
    private static (long Lo, long Hi, long Count)? HourIdSpan(SqliteConnection conn, long fromMs, long toMs)
    {
        long lo = long.MaxValue, hi = long.MinValue;
        void Take(SqliteCommand cmd)
        {
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0)) return;
            lo = Math.Min(lo, reader.GetInt64(0));
            hi = Math.Max(hi, reader.GetInt64(1));
        }
        long first = fromMs > 0 ? fromMs / HourMs : long.MinValue;
        long last = toMs > 0 ? toMs / HourMs : long.MaxValue;
        // The hours between the ends
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT MIN(lo), MAX(hi) FROM hours WHERE hour > $first AND hour < $last";
            cmd.Parameters.AddWithValue("$first", fromMs > 0 ? first : long.MinValue);
            cmd.Parameters.AddWithValue("$last", toMs > 0 ? last : long.MaxValue);
            Take(cmd);
        }
        // The hour each end falls in, inside the window only (both ends in one hour: that part of it)
        foreach (long hour in fromMs > 0 && toMs > 0 && first == last ? new[] { first }
            : new[] { fromMs > 0 ? first : long.MinValue, toMs > 0 ? last : long.MinValue }.Where(h => h != long.MinValue))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MIN(id), MAX(id) FROM entries WHERE ts >= $a AND ts <= $b";
            cmd.Parameters.AddWithValue("$a", Math.Max(fromMs, hour * HourMs));
            cmd.Parameters.AddWithValue("$b", toMs > 0 ? Math.Min(toMs, hour * HourMs + HourMs - 1) : hour * HourMs + HourMs - 1);
            Take(cmd);
        }
        return lo > hi ? (0, 0, 0) : (lo, hi, 1);
    }

    /// <summary>A time window holding more entries than this isn't measured: reading its ids would cost more than it saves.</summary>
    private const int WindowProbeRows = 500_000;

    /// <summary>
    /// The lowest and highest id among the entries in a time window (0 = unbounded end), read from the ts index.
    /// Count 0 means the window is empty. Null when it holds more than <see cref="WindowProbeRows"/> entries.
    /// </summary>
    private static (long Lo, long Hi, long Count)? WindowIdSpan(SqliteConnection conn, long fromMs, long toMs)
    {
        using var cmd = conn.CreateCommand();
        var where = new List<string>();
        if (fromMs > 0) { where.Add("ts >= $from"); cmd.Parameters.AddWithValue("$from", fromMs); }
        if (toMs > 0) { where.Add("ts <= $to"); cmd.Parameters.AddWithValue("$to", toMs); }
        cmd.CommandText = $"SELECT MIN(id), MAX(id), COUNT(*) FROM (SELECT id FROM entries WHERE {string.Join(" AND ", where)} LIMIT $cap)";
        cmd.Parameters.AddWithValue("$cap", WindowProbeRows + 1);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        long count = reader.GetInt64(2);
        if (count > WindowProbeRows) return null;
        return count == 0 ? (0, 0, 0) : (reader.GetInt64(0), reader.GetInt64(1), count);
    }

    /// <summary>Loads one stored stack, for "give to me". Blocking.</summary>
    public AuditStackData? LoadStack(long entryId, int index)
    {
        using var conn = OpenReader();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT s.role, s.class, IFNULL(c.code, s.code), s.qty, {StackBlobs.Columns} FROM stacks s LEFT JOIN codes c ON c.id = s.code_id WHERE s.entry_id = $e AND s.idx = $i";
        cmd.Parameters.AddWithValue("$e", entryId);
        cmd.Parameters.AddWithValue("$i", index);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new AuditStackData
        {
            Role = (AuditStackRole)reader.GetInt32(0),
            Class = (EnumItemClass)reader.GetInt32(1),
            Code = reader.GetString(2),
            Quantity = reader.GetInt32(3),
            Bytes = StackBlobs.Read(reader, 4),
        };
    }

    /// <summary>
    /// The bytes of the database file in use, not counting its free pages: an upper bound on what
    /// <see cref="AuditDbWriter.Compact"/> leaves, since it also packs the pages only partly used. Blocking.
    /// </summary>
    public long UsedBytes()
    {
        using var conn = OpenReader();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SELECT page_count FROM pragma_page_count()) - (SELECT freelist_count FROM pragma_freelist_count()), (SELECT page_size FROM pragma_page_size())";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return reader.GetInt64(0) * reader.GetInt64(1);
    }

    /// <summary>Total entry count, for stats. Blocking.</summary>
    public long CountEntries()
    {
        using var conn = OpenReader();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM entries";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    internal static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

/// <summary>The single write connection with prepared statements. Owned by the writer thread.</summary>
public sealed class AuditDbWriter : IDisposable
{
    private readonly SqliteConnection conn;
    private readonly SqliteCommand insertEntry;
    private readonly SqliteCommand insertStack;
    private readonly SqliteCommand upsertPlayer;
    private readonly SqliteCommand insertAction;
    private readonly SqliteCommand upsertTarget;
    private readonly SqliteCommand upsertCode;
    private readonly SqliteCommand upsertHour;
    private readonly SqliteCommand findBlob;
    private readonly SqliteCommand insertBlob;
    // The id bounds of each hour written to in the current transaction, merged into the hours table at its end
    private readonly Dictionary<long, (long Lo, long Hi)> hourBounds = new();
    private SqliteCommand? insertImported;
    private readonly Dictionary<string, (long Id, string Name)> players = new();
    private readonly Dictionary<string, long> actions = new();
    private readonly Dictionary<string, long> targets = new(StringComparer.Ordinal);
    // Stack codes are never deleted from their table, so their ids stay valid for the writer's whole life
    private readonly Dictionary<string, long> codes = new(StringComparer.Ordinal);
    /// <summary>Distinct targets cached at most; past it the cache starts over (an unusual mod with unique targets).</summary>
    private const int MaxCachedTargets = 50_000;
    // The database's set of stored stack codes, shared with its readers (see AuditDatabase.ItemFilterCodes)
    private readonly StackCodeSet stackCodes;

    internal AuditDbWriter(string connectionString, StackCodeSet stackCodes)
    {
        this.stackCodes = stackCodes;
        conn = new SqliteConnection(connectionString);
        conn.Open();
        AuditDatabase.Exec(conn, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");

        insertEntry = conn.CreateCommand();
        insertEntry.CommandText = @"INSERT INTO entries(ts, action_id, actor_id, has_pos, dim, x, y, z, target_id, qty, text, data, extra, entity_id)
VALUES($ts, $action, $actor, $haspos, $dim, $x, $y, $z, $target, $qty, $text, $data, $extra, $eid) RETURNING id";
        foreach (var p in new[] { "$ts", "$action", "$actor", "$haspos", "$dim", "$x", "$y", "$z", "$target", "$qty", "$text", "$data", "$extra", "$eid" })
        {
            insertEntry.Parameters.Add(new SqliteParameter(p, null));
        }

        insertStack = conn.CreateCommand();
        insertStack.CommandText = "INSERT INTO stacks(entry_id, idx, role, class, code, code_id, qty, blob, blob_id, name, fp) VALUES($e, $i, $r, $c, '', $cid, $q, $b, $bid, $name, $fp)";
        foreach (var p in new[] { "$e", "$i", "$r", "$c", "$cid", "$q", "$b", "$bid", "$name", "$fp" })
        {
            insertStack.Parameters.Add(new SqliteParameter(p, null));
        }

        upsertPlayer = conn.CreateCommand();
        // A uid as the name means the name isn't known: it never replaces a known one
        upsertPlayer.CommandText = "INSERT INTO players(uid, name) VALUES($uid, $name)"
            + " ON CONFLICT(uid) DO UPDATE SET name = CASE WHEN excluded.name = excluded.uid THEN name ELSE excluded.name END RETURNING id";
        upsertPlayer.Parameters.Add(new SqliteParameter("$uid", null));
        upsertPlayer.Parameters.Add(new SqliteParameter("$name", null));

        insertAction = conn.CreateCommand();
        insertAction.CommandText = "INSERT INTO actions(code) VALUES($code) ON CONFLICT(code) DO UPDATE SET code = excluded.code RETURNING id";
        insertAction.Parameters.Add(new SqliteParameter("$code", null));

        upsertTarget = conn.CreateCommand();
        upsertTarget.CommandText = "INSERT INTO targets(value) VALUES($value) ON CONFLICT(value) DO UPDATE SET value = excluded.value RETURNING id";
        upsertTarget.Parameters.Add(new SqliteParameter("$value", null));

        upsertCode = conn.CreateCommand();
        upsertCode.CommandText = "INSERT INTO codes(code) VALUES($code) ON CONFLICT(code) DO UPDATE SET code = excluded.code RETURNING id";
        upsertCode.Parameters.Add(new SqliteParameter("$code", null));

        upsertHour = conn.CreateCommand();
        upsertHour.CommandText = "INSERT INTO hours(hour, lo, hi) VALUES($h, $lo, $hi) ON CONFLICT(hour) DO UPDATE SET lo = MIN(lo, excluded.lo), hi = MAX(hi, excluded.hi)";
        foreach (var p in new[] { "$h", "$lo", "$hi" }) upsertHour.Parameters.Add(new SqliteParameter(p, null));

        findBlob = conn.CreateCommand();
        findBlob.CommandText = "SELECT id, bytes FROM blobs WHERE hash = $h";
        findBlob.Parameters.Add(new SqliteParameter("$h", null));

        insertBlob = conn.CreateCommand();
        insertBlob.CommandText = "INSERT INTO blobs(hash, bytes) VALUES($h, $b) RETURNING id";
        foreach (var p in new[] { "$h", "$b" }) insertBlob.Parameters.Add(new SqliteParameter(p, null));
    }

    private void NoteHour(long ts, long id)
    {
        long hour = ts / AuditDatabase.HourMs;
        hourBounds[hour] = hourBounds.TryGetValue(hour, out var b) ? (Math.Min(b.Lo, id), Math.Max(b.Hi, id)) : (id, id);
    }

    private void FlushHours(SqliteTransaction tx)
    {
        upsertHour.Transaction = tx;
        foreach (var (hour, b) in hourBounds)
        {
            upsertHour.Parameters["$h"].Value = hour;
            upsertHour.Parameters["$lo"].Value = b.Lo;
            upsertHour.Parameters["$hi"].Value = b.Hi;
            upsertHour.ExecuteNonQuery();
        }
        hourBounds.Clear();
    }

    /// <summary>Writes the records in one transaction.</summary>
    public void Write(IReadOnlyList<AuditRecord> records)
    {
        if (records.Count == 0) return;
        using var tx = conn.BeginTransaction();
        insertEntry.Transaction = tx;
        insertStack.Transaction = tx;
        upsertPlayer.Transaction = tx;
        insertAction.Transaction = tx;
        upsertTarget.Transaction = tx;
        upsertCode.Transaction = tx;
        findBlob.Transaction = tx;
        insertBlob.Transaction = tx;
        try
        {
            hourBounds.Clear();
            foreach (var r in records)
            {
                WriteOne(r);
            }
            FlushHours(tx);
            tx.Commit();
        }
        catch
        {
            // Ids cached during a rolled-back transaction may not exist
            players.Clear();
            actions.Clear();
            targets.Clear();
            codes.Clear();
            throw;
        }
    }

    /// <summary>
    /// Writes imported records with fixed ids in one transaction, and stores <paramref name="metaValue"/> under
    /// <paramref name="metaKey"/> in the same transaction (the resume point). Ids that already exist are skipped, so
    /// re-running an interrupted import never duplicates entries. Returns how many were new.
    /// </summary>
    public int WriteImported(IReadOnlyList<(long Id, AuditRecord Record)> records, string metaKey, string metaValue)
    {
        if (insertImported == null)
        {
            insertImported = conn.CreateCommand();
            insertImported.CommandText = @"INSERT OR IGNORE INTO entries(id, ts, action_id, actor_id, has_pos, dim, x, y, z, target_id, qty, text, data, extra, entity_id)
VALUES($id, $ts, $action, $actor, $haspos, $dim, $x, $y, $z, $target, $qty, $text, $data, $extra, $eid)";
            foreach (var p in new[] { "$id", "$ts", "$action", "$actor", "$haspos", "$dim", "$x", "$y", "$z", "$target", "$qty", "$text", "$data", "$extra", "$eid" })
            {
                insertImported.Parameters.Add(new SqliteParameter(p, null));
            }
        }

        int added = 0;
        using var tx = conn.BeginTransaction();
        insertImported.Transaction = tx;
        insertStack.Transaction = tx;
        upsertPlayer.Transaction = tx;
        insertAction.Transaction = tx;
        upsertTarget.Transaction = tx;
        upsertCode.Transaction = tx;
        findBlob.Transaction = tx;
        insertBlob.Transaction = tx;
        try
        {
            hourBounds.Clear();
            foreach (var (id, r) in records)
            {
                if (WriteEntry(insertImported, r, id) == null) continue;
                WriteStacks(id, r);
                NoteHour(r.TimestampMs, id);
                added++;
            }
            FlushHours(tx);
            using (var meta = conn.CreateCommand())
            {
                meta.Transaction = tx;
                meta.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
                meta.Parameters.AddWithValue("$k", metaKey);
                meta.Parameters.AddWithValue("$v", metaValue);
                meta.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch
        {
            players.Clear();
            actions.Clear();
            targets.Clear();
            codes.Clear();
            throw;
        }
        return added;
    }

    /// <summary>Rows the backfills have worked through since this writer opened, for their progress.</summary>
    public long BackfillRows { get; private set; }

    /// <summary>
    /// The rows a backfill step still has to work through, for its progress, or -1 when unknown. Counted once per
    /// step, each on a small index that covers the id it walks, so the count never reads entry rows or stack bytes.
    /// </summary>
    public long BackfillRowsLeft(AuditBackfill step)
    {
        try
        {
            switch (step)
            {
                case AuditBackfill.Actions:
                    long renamed = 0;
                    foreach (var r in AuditActions.RenamedActions)
                    {
                        if (FindAction(r.Old) is long old) renamed += CountRange("entries", "id", long.MinValue, long.MaxValue, $"action_id = {old} AND ");
                    }
                    return renamed;
                case AuditBackfill.Targets:
                    return CountLeft("entries INDEXED BY ix_entries_ts", "id", AuditDatabase.TargetsDoneKey, AuditDatabase.TargetsEndKey);
                case AuditBackfill.Codes:
                    // The index on the code text is there until every stack is moved
                    return CountLeft("stacks INDEXED BY ix_stacks_code", "entry_id", AuditDatabase.CodesDoneKey, AuditDatabase.CodesEndKey);
                case AuditBackfill.StackNames:
                    // Runs after the code backfill, so every stack has a code id and is in ix_stacks_codeid
                    return CountLeft("stacks INDEXED BY ix_stacks_codeid", "entry_id", AuditDatabase.StackNamesDoneKey, AuditDatabase.StackNamesEndKey, "code_id IS NOT NULL AND ");
                case AuditBackfill.Follow:
                    return CountLeft("stacks INDEXED BY ix_stacks_codeid", "entry_id", AuditDatabase.FollowDoneKey, AuditDatabase.FollowEndKey, "code_id IS NOT NULL AND ");
                case AuditBackfill.Blobs:
                    return CountLeft("stacks INDEXED BY ix_stacks_codeid", "entry_id", AuditDatabase.BlobsDoneKey, AuditDatabase.BlobsEndKey, "code_id IS NOT NULL AND ");
                case AuditBackfill.ImportTags:
                    long left = 0;
                    foreach (var range in AuditDatabase.ImportRanges(conn))
                    {
                        long done = long.TryParse(GetMeta(range.Key + ":tags_done"), out long d) ? d : range.Base - 1;
                        left += CountRange("entries INDEXED BY ix_entries_ts", "id", done, range.Hi, "");
                    }
                    return left;
                default:
                    return -1;
            }
        }
        catch (SqliteException)
        {
            return -1;
        }
    }

    private long CountLeft(string from, string column, string doneKey, string endKey, string where = "")
    {
        if (!long.TryParse(GetMeta(endKey), out long end)) return 0;
        long.TryParse(GetMeta(doneKey), out long done);
        return CountRange(from, column, done, end, where);
    }

    private long CountRange(string from, string column, long done, long end, string where)
    {
        if (done >= end) return 0;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {from} WHERE {where}{column} > $done AND {column} <= $end";
        cmd.Parameters.AddWithValue("$done", done);
        cmd.Parameters.AddWithValue("$end", end);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public string? GetMeta(string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Names the stacks stored before stacks had a searchable name (see <see cref="AuditDatabase"/>'s AddStackNames),
    /// from their bytes, for about <paramref name="budget"/>, a chunk per transaction. Only the attribute strings can
    /// be read without the world, which covers titles and custom name attributes. Returns whether any are left.
    /// </summary>
    public bool BackfillStackNames(TimeSpan budget, int chunk = 2000)
    {
        if (!long.TryParse(GetMeta(AuditDatabase.StackNamesEndKey), out long end)) return false;
        long.TryParse(GetMeta(AuditDatabase.StackNamesDoneKey), out long done);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (done < end)
        {
            var rows = new List<(long Entry, int Idx, byte[] Blob)>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = $"SELECT s.entry_id, s.idx, {StackBlobs.Columns} FROM stacks s WHERE entry_id > $done AND entry_id <= $end ORDER BY entry_id, idx LIMIT $n";
                sel.Parameters.AddWithValue("$done", done);
                sel.Parameters.AddWithValue("$end", end);
                sel.Parameters.AddWithValue("$n", chunk);
                using var reader = sel.ExecuteReader();
                while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetInt32(1), StackBlobs.Read(reader, 2)));
            }
            // A full chunk may stop inside an entry: that entry is read again next time (only nameless stacks are written)
            long next = rows.Count < chunk ? end : Math.Max(done, rows[^1].Entry - 1);
            if (rows.Count == chunk && next == done) next = rows[^1].Entry;

            using (var tx = conn.BeginTransaction())
            {
                using (var upd = conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE stacks SET name = $name WHERE entry_id = $e AND idx = $i AND name IS NULL";
                    var pName = upd.Parameters.Add(new SqliteParameter("$name", null));
                    var pE = upd.Parameters.Add(new SqliteParameter("$e", null));
                    var pI = upd.Parameters.Add(new SqliteParameter("$i", null));
                    foreach (var (entry, idx, blob) in rows)
                    {
                        if (StackNames.FromBytes(blob) is not { } name) continue;
                        pName.Value = name;
                        pE.Value = entry;
                        pI.Value = idx;
                        upd.ExecuteNonQuery();
                    }
                }
                using (var meta = conn.CreateCommand())
                {
                    meta.Transaction = tx;
                    meta.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v)";
                    meta.Parameters.AddWithValue("$k", AuditDatabase.StackNamesDoneKey);
                    meta.Parameters.AddWithValue("$v", next.ToString());
                    meta.ExecuteNonQuery();
                }
                tx.Commit();
            }
            done = next;
            BackfillRows += rows.Count;
            if (sw.Elapsed >= budget) break;
        }
        return done < end;
    }

    /// <summary>
    /// Rewrites the database file without its free space (VACUUM), then folds the write-ahead log back into it. The
    /// copy is built in the temp folder and passes through the log, so it needs about twice the database's used size
    /// free on disk. Browser queries keep reading meanwhile; writes wait for it.
    /// </summary>
    public void Compact()
    {
        AuditDatabase.Exec(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
        AuditDatabase.Exec(conn, "VACUUM;");
        // A reader still on the old pages keeps part of the log until it finishes: then the next checkpoint takes it
        AuditDatabase.Exec(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
    }

    /// <summary>
    /// The entries by players in a time window, with the stacks an import can match (see <see cref="Import.ImportDuplicates"/>),
    /// except those with an id from <paramref name="exceptLo"/> to <paramref name="exceptHi"/>.
    /// </summary>
    internal List<Import.ImportDuplicates.Stored> StoredAround(long fromMs, long toMs, long exceptLo, long exceptHi)
    {
        var found = new Dictionary<long, Import.ImportDuplicates.Stored>();
        using var cmd = conn.CreateCommand();
        // Rows the backfills haven't moved yet still have their target and codes in place
        cmd.CommandText = $@"SELECT e.id, e.ts, p.uid, a.code, IFNULL(t.value, e.target), e.x, e.y, e.z, e.entity_id, s.role, IFNULL(c.code, s.code), s.qty
FROM entries e INDEXED BY ix_entries_ts
CROSS JOIN players p ON p.id = e.actor_id
CROSS JOIN actions a ON a.id = e.action_id
LEFT JOIN targets t ON t.id = e.target_id
LEFT JOIN stacks s ON s.entry_id = e.id AND (s.role BETWEEN {(int)AuditStackRole.Taken} AND {(int)AuditStackRole.Broken}
    OR s.role = {(int)AuditStackRole.Contents} AND a.code = '{AuditActions.PlayerDeath}')
LEFT JOIN codes c ON c.id = s.code_id
WHERE e.ts BETWEEN $from AND $to AND e.id NOT BETWEEN $lo AND $hi";
        cmd.Parameters.AddWithValue("$from", fromMs);
        cmd.Parameters.AddWithValue("$to", toMs);
        cmd.Parameters.AddWithValue("$lo", exceptLo);
        cmd.Parameters.AddWithValue("$hi", exceptHi);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            long id = reader.GetInt64(0);
            if (!found.TryGetValue(id, out var e))
            {
                found[id] = e = new Import.ImportDuplicates.Stored
                {
                    Id = id,
                    TimestampMs = reader.GetInt64(1),
                    ActorUid = reader.GetString(2),
                    Action = reader.GetString(3),
                    Target = reader.IsDBNull(4) ? null : reader.GetString(4),
                    X = reader.GetInt32(5),
                    Y = reader.GetInt32(6),
                    Z = reader.GetInt32(7),
                    EntityId = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                };
            }
            if (reader.IsDBNull(9)) continue;
            var role = (AuditStackRole)reader.GetInt32(9);
            e.Stacks.Add(new Import.ImportDuplicates.StoredStack
            {
                // What a dead player dropped is on their death's row, as its contents
                Role = role == AuditStackRole.Contents ? AuditStackRole.Dropped : role,
                Code = reader.GetString(10),
                Left = reader.GetInt32(11),
            });
        }
        return found.Values.ToList();
    }

    /// <summary>The lowest entry id, or null when there are none.</summary>
    public long? MinEntryId()
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MIN(id) FROM entries";
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? null : Convert.ToInt64(v);
    }

    /// <summary>Known player names by uid.</summary>
    public Dictionary<string, string> PlayerNames()
    {
        var map = new Dictionary<string, string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT uid, name FROM players";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) map[reader.GetString(0)] = reader.GetString(1);
        return map;
    }

    /// <summary>Names the players stored with only their uid, from names by uid. Returns how many got one.</summary>
    public int NameUnnamedPlayers(IReadOnlyDictionary<string, string> names)
    {
        var found = PlayerNames().Where(p => p.Key == p.Value && names.TryGetValue(p.Key, out var name) && !string.IsNullOrEmpty(name) && name != p.Key)
            .Select(p => p.Key).ToList();
        if (found.Count == 0) return 0;
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE players SET name = $name WHERE uid = $uid";
        cmd.Parameters.Add(new SqliteParameter("$uid", null));
        cmd.Parameters.Add(new SqliteParameter("$name", null));
        foreach (string uid in found)
        {
            cmd.Parameters["$uid"].Value = uid;
            cmd.Parameters["$name"].Value = names[uid];
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        players.Clear();
        return found.Count;
    }

    private void WriteOne(AuditRecord r)
    {
        long id = WriteEntry(insertEntry, r, null)!.Value;
        WriteStacks(id, r);
        NoteHour(r.TimestampMs, id);
    }

    /// <summary>Inserts the entry row. With a fixed id, returns null when that id already exists.</summary>
    private long? WriteEntry(SqliteCommand cmd, AuditRecord r, long? fixedId)
    {
        var p = cmd.Parameters;
        if (fixedId != null) p["$id"].Value = fixedId.Value;
        p["$ts"].Value = r.TimestampMs;
        p["$action"].Value = ActionId(string.IsNullOrEmpty(r.Action) ? AuditActions.ModAudit : r.Action);
        p["$actor"].Value = (object?)PlayerId(r.ActorUid, r.ActorName) ?? DBNull.Value;
        p["$haspos"].Value = r.HasPosition ? 1 : 0;
        p["$dim"].Value = r.Dimension;
        p["$x"].Value = r.X;
        p["$y"].Value = r.Y;
        p["$z"].Value = r.Z;
        p["$target"].Value = r.Target == null ? DBNull.Value : TargetId(r.Target);
        p["$qty"].Value = r.Quantity;
        p["$text"].Value = (object?)r.Text ?? DBNull.Value;
        p["$data"].Value = r.Data is { Count: > 0 } ? JsonConvert.SerializeObject(r.Data) : DBNull.Value;
        p["$extra"].Value = (object?)r.Extra ?? DBNull.Value;
        p["$eid"].Value = EntityIdOf(r.Data) is long eid ? eid : DBNull.Value;
        if (fixedId == null) return Convert.ToInt64(cmd.ExecuteScalar());
        return cmd.ExecuteNonQuery() > 0 ? fixedId : null;
    }

    private void WriteStacks(long id, AuditRecord r)
    {
        for (int i = 0; i < r.Stacks.Count; i++)
        {
            var s = r.Stacks[i];
            var sp = insertStack.Parameters;
            sp["$e"].Value = id;
            sp["$i"].Value = i;
            sp["$r"].Value = (int)s.Role;
            sp["$c"].Value = (int)s.Class;
            sp["$cid"].Value = CodeId(s.Code);
            sp["$q"].Value = s.Quantity;
            bool shared = s.Bytes.Length >= StackBlobs.MinSharedBytes;
            sp["$b"].Value = shared ? Array.Empty<byte>() : s.Bytes;
            sp["$bid"].Value = shared ? BlobId(s.Bytes) : DBNull.Value;
            string? name = s.SearchText;
            if (name != null && name.Length > StackNames.MaxLength) name = name.Substring(0, StackNames.MaxLength);
            sp["$name"].Value = string.IsNullOrEmpty(name) ? DBNull.Value : name;
            sp["$fp"].Value = StackFingerprint.FromBytes(s.Bytes, (int)s.Class, s.Code) is long fp ? fp : DBNull.Value;
            insertStack.ExecuteNonQuery();
            // Before the commit, so a reader that sees the stack also finds its code. A rollback leaves a code with no stacks: harmless
            stackCodes.Add(s.Code);
        }
    }

    /// <summary>The entity an entry is about, from its "entityid" data.</summary>
    internal static long? EntityIdOf(Dictionary<string, string>? data) =>
        data != null && data.TryGetValue("entityid", out var v) && long.TryParse(v, out long id) && id != 0 ? id : null;

    /// <summary>
    /// Fills the Follow columns of the rows stored before they existed (see AddFollowColumns): the stacks' fingerprints
    /// from their bytes and the entries' entity ids from their data, for about <paramref name="budget"/>, a chunk of
    /// entry ids per transaction. Returns whether any are left.
    /// </summary>
    public bool BackfillFollow(TimeSpan budget, int chunk = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (BackfillFollowRows(sw, budget, chunk)) return true;
        if (BackfillCodeOnlyStacks(sw, budget)) return true;
        return RefreshFingerprints(sw, budget, chunk);
    }

    /// <summary>
    /// After <see cref="StackFingerprint.IgnoredKeys"/> changed: the stored stacks with a newly ignored key get their
    /// fingerprint worked out again (a bucket's no longer changes with what is in it). Entry ids in chunks, up to the
    /// newest stored when it began; newer rows already have the new ones. Returns whether any are left.
    /// </summary>
    private bool RefreshFingerprints(System.Diagnostics.Stopwatch sw, TimeSpan budget, int chunk)
    {
        string signature = StackFingerprint.Signature;
        string? stored = GetMeta(AuditDatabase.FollowFpVersionKey);
        var (version, storedKeys) = StackFingerprint.ReadSignature(stored);
        if (version > StackFingerprint.Version || stored == signature) return false;
        // The progress belongs to one version and set of keys: another one scans again from the start
        string endKey = AuditDatabase.FollowFpEndKey + signature, doneKey = AuditDatabase.FollowFpDoneKey + signature;
        if (!long.TryParse(GetMeta(endKey), out long end))
        {
            // From here on the stored ones are a mix. Version 0 says so should the config change back before this is
            // done, with every extra key any of them was made with
            storedKeys = storedKeys.Union(StackFingerprint.RuntimeKeys).ToArray();
            using (var forget = conn.CreateCommand())
            {
                forget.CommandText = "DELETE FROM meta WHERE substr(key, 1, length($end)) = $end OR substr(key, 1, length($done)) = $done";
                forget.Parameters.AddWithValue("$end", AuditDatabase.FollowFpEndKey);
                forget.Parameters.AddWithValue("$done", AuditDatabase.FollowFpDoneKey);
                forget.ExecuteNonQuery();
            }
            SetMeta(AuditDatabase.FollowFpVersionKey, StackFingerprint.SignatureOf(0, storedKeys));
            using var max = conn.CreateCommand();
            max.CommandText = "SELECT IFNULL(MAX(entry_id), 0), IFNULL(MIN(entry_id), 1) - 1 FROM stacks";
            using var reader = max.ExecuteReader();
            reader.Read();
            end = reader.GetInt64(0);
            SetMeta(doneKey, reader.GetInt64(1).ToString());
            SetMeta(endKey, end.ToString());
        }
        long.TryParse(GetMeta(doneKey), out long done);
        var keys = StackFingerprint.VersionKeys.Union(storedKeys).Union(StackFingerprint.RuntimeKeys).Select(System.Text.Encoding.UTF8.GetBytes).ToList();
        while (done < end)
        {
            // Windows of stored rows, not of ids: imported entries spread far below the live ones
            long next;
            using (var win = conn.CreateCommand())
            {
                win.CommandText = "SELECT entry_id FROM stacks WHERE entry_id > $done ORDER BY entry_id LIMIT 1 OFFSET $n";
                win.Parameters.AddWithValue("$done", done);
                win.Parameters.AddWithValue("$n", Math.Max(1, chunk));
                next = win.ExecuteScalar() is long id ? Math.Min(end, id) : end;
            }
            var rows = new List<(long Entry, int Idx, int Class, string Code, byte[] Blob)>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = $"SELECT s.entry_id, s.idx, s.class, IFNULL(c.code, s.code), {StackBlobs.Columns} FROM stacks s LEFT JOIN codes c ON c.id = s.code_id"
                    + " WHERE s.entry_id > $done AND s.entry_id <= $next";
                sel.Parameters.AddWithValue("$done", done);
                sel.Parameters.AddWithValue("$next", next);
                using var reader = sel.ExecuteReader();
                while (reader.Read())
                {
                    byte[] bytes = StackBlobs.Read(reader, 4);
                    if (keys.Any(k => bytes.AsSpan().IndexOf(k) >= 0)) rows.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), bytes));
                }
            }
            using (var tx = conn.BeginTransaction())
            {
                using (var upd = conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE stacks SET fp = $fp WHERE entry_id = $e AND idx = $i";
                    var pFp = upd.Parameters.Add(new SqliteParameter("$fp", null));
                    var pE = upd.Parameters.Add(new SqliteParameter("$e", null));
                    var pI = upd.Parameters.Add(new SqliteParameter("$i", null));
                    foreach (var (entry, idx, cls, code, blob) in rows)
                    {
                        if (StackFingerprint.FromBytes(blob, cls, code) is not long fp) continue;
                        pFp.Value = fp;
                        pE.Value = entry;
                        pI.Value = idx;
                        upd.ExecuteNonQuery();
                    }
                }
                using (var meta = conn.CreateCommand())
                {
                    meta.Transaction = tx;
                    meta.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v)";
                    meta.Parameters.AddWithValue("$k", doneKey);
                    meta.Parameters.AddWithValue("$v", next.ToString());
                    meta.ExecuteNonQuery();
                }
                tx.Commit();
            }
            done = next;
            BackfillRows += rows.Count;
            if (sw.Elapsed >= budget) return true;
        }
        SetMeta(AuditDatabase.FollowFpVersionKey, signature);
        return false;
    }

    /// <summary>
    /// Stacks stored without bytes (imported by code only) were skipped by the first backfill: they get the fingerprint
    /// of their code (see <see cref="StackFingerprint.OfCodeOnly"/>), one stored code at a time, on ix_stacks_codeid.
    /// Waits for the code backfill, which gives the stacks those ids. Returns whether any codes are left.
    /// </summary>
    private bool BackfillCodeOnlyStacks(System.Diagnostics.Stopwatch sw, TimeSpan budget)
    {
        const string Finished = "\u0001done";
        string prev = GetMeta(AuditDatabase.FollowCodeOnlyKey) ?? "";
        if (prev == Finished) return false;
        if (AuditDatabase.CodesMovePending(conn, out _, out _)) return true;
        using var next = conn.CreateCommand();
        next.CommandText = "SELECT id, code FROM codes WHERE code > $prev ORDER BY code LIMIT 1";
        var pPrev = next.Parameters.AddWithValue("$prev", prev);
        using var upd = conn.CreateCommand();
        upd.CommandText = "UPDATE stacks SET fp = CASE class WHEN 0 THEN $fp0 ELSE $fp1 END WHERE code_id = $id AND fp IS NULL AND length(blob) = 0 AND blob_id IS NULL";
        var pFp0 = upd.Parameters.Add(new SqliteParameter("$fp0", null));
        var pFp1 = upd.Parameters.Add(new SqliteParameter("$fp1", null));
        var pId = upd.Parameters.Add(new SqliteParameter("$id", null));
        while (true)
        {
            long id;
            string code;
            using (var reader = next.ExecuteReader())
            {
                if (!reader.Read())
                {
                    reader.Close();
                    SetMeta(AuditDatabase.FollowCodeOnlyKey, Finished);
                    return false;
                }
                id = reader.GetInt64(0);
                code = reader.GetString(1);
            }
            pFp0.Value = StackFingerprint.OfCodeOnly((int)EnumItemClass.Block, code);
            pFp1.Value = StackFingerprint.OfCodeOnly((int)EnumItemClass.Item, code);
            pId.Value = id;
            upd.ExecuteNonQuery();
            SetMeta(AuditDatabase.FollowCodeOnlyKey, code);
            pPrev.Value = code;
            if (sw.Elapsed >= budget) return true;
        }
    }

    private bool BackfillFollowRows(System.Diagnostics.Stopwatch sw, TimeSpan budget, int chunk)
    {
        if (!long.TryParse(GetMeta(AuditDatabase.FollowEndKey), out long end)) return false;
        long.TryParse(GetMeta(AuditDatabase.FollowDoneKey), out long done);
        while (done < end)
        {
            long next = Math.Min(end, done + chunk);
            var rows = new List<(long Entry, int Idx, int Class, string Code, byte[] Blob)>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = $"SELECT s.entry_id, s.idx, s.class, IFNULL(c.code, s.code), {StackBlobs.Columns} FROM stacks s LEFT JOIN codes c ON c.id = s.code_id"
                    + " WHERE s.entry_id > $done AND s.entry_id <= $next AND s.fp IS NULL";
                sel.Parameters.AddWithValue("$done", done);
                sel.Parameters.AddWithValue("$next", next);
                using var reader = sel.ExecuteReader();
                while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), StackBlobs.Read(reader, 4)));
            }
            using (var tx = conn.BeginTransaction())
            {
                using (var upd = conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE stacks SET fp = $fp WHERE entry_id = $e AND idx = $i";
                    var pFp = upd.Parameters.Add(new SqliteParameter("$fp", null));
                    var pE = upd.Parameters.Add(new SqliteParameter("$e", null));
                    var pI = upd.Parameters.Add(new SqliteParameter("$i", null));
                    foreach (var (entry, idx, cls, code, blob) in rows)
                    {
                        if (StackFingerprint.FromBytes(blob, cls, code) is not long fp) continue;
                        pFp.Value = fp;
                        pE.Value = entry;
                        pI.Value = idx;
                        upd.ExecuteNonQuery();
                    }
                }
                using (var ent = conn.CreateCommand())
                {
                    ent.Transaction = tx;
                    ent.CommandText = "UPDATE entries SET entity_id = CAST(json_extract(data, '$.entityid') AS INTEGER)"
                        + " WHERE id > $done AND id <= $next AND entity_id IS NULL AND data LIKE '%\"entityid\"%'";
                    ent.Parameters.AddWithValue("$done", done);
                    ent.Parameters.AddWithValue("$next", next);
                    ent.ExecuteNonQuery();
                }
                using (var meta = conn.CreateCommand())
                {
                    meta.Transaction = tx;
                    meta.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v)";
                    meta.Parameters.AddWithValue("$k", AuditDatabase.FollowDoneKey);
                    meta.Parameters.AddWithValue("$v", next.ToString());
                    meta.ExecuteNonQuery();
                }
                tx.Commit();
            }
            done = next;
            BackfillRows += rows.Count;
            if (sw.Elapsed >= budget) break;
        }
        return done < end;
    }

    private long? PlayerId(string? uid, string? name)
    {
        // Lines without a known uid (e.g. parsed from text) still get a "player" keyed by name, so filtering works
        if (string.IsNullOrEmpty(uid))
        {
            if (string.IsNullOrEmpty(name)) return null;
            uid = "name:" + name;
        }
        // The game has no name for a player who is offline; the uid stands in until it is known
        if (string.IsNullOrEmpty(name)) name = uid;
        if (players.TryGetValue(uid, out var cached) && (cached.Name == name || name == uid)) return cached.Id;
        upsertPlayer.Parameters["$uid"].Value = uid;
        upsertPlayer.Parameters["$name"].Value = name;
        long id = Convert.ToInt64(upsertPlayer.ExecuteScalar());
        players[uid] = (id, name);
        return id;
    }

    private long CodeId(string code)
    {
        if (codes.TryGetValue(code, out long id)) return id;
        upsertCode.Parameters["$code"].Value = code;
        id = Convert.ToInt64(upsertCode.ExecuteScalar());
        codes[code] = id;
        return id;
    }

    /// <summary>The id of these bytes in the blobs table, which gets them if it doesn't have them yet. Needs the current transaction set.</summary>
    private long BlobId(byte[] bytes)
    {
        long hash = StackBlobs.HashOf(bytes);
        findBlob.Parameters["$h"].Value = hash;
        using (var reader = findBlob.ExecuteReader())
        {
            while (reader.Read())
            {
                if (StackBlobs.Unpack((byte[])reader.GetValue(1)).AsSpan().SequenceEqual(bytes)) return reader.GetInt64(0);
            }
        }
        insertBlob.Parameters["$h"].Value = hash;
        insertBlob.Parameters["$b"].Value = StackBlobs.Pack(bytes);
        return Convert.ToInt64(insertBlob.ExecuteScalar());
    }

    /// <summary>
    /// Moves the bytes of the stacks stored before the blobs table (see AuditDatabase.AddStackBlobs) into it, for about
    /// <paramref name="budget"/>, about <paramref name="chunk"/> stacks per transaction. Returns whether any are left.
    /// </summary>
    public bool BackfillBlobs(TimeSpan budget, int chunk = 1000)
    {
        if (!long.TryParse(GetMeta(AuditDatabase.BlobsEndKey), out long end)) return false;
        long.TryParse(GetMeta(AuditDatabase.BlobsDoneKey), out long done);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (done < end)
        {
            // The chunk ends at an entry rather than chunk ids on: imported ids leave wide gaps
            long next;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT entry_id FROM stacks WHERE entry_id > $done AND entry_id <= $end ORDER BY entry_id LIMIT 1 OFFSET $skip";
                sel.Parameters.AddWithValue("$done", done);
                sel.Parameters.AddWithValue("$end", end);
                sel.Parameters.AddWithValue("$skip", chunk - 1);
                next = sel.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) : end;
            }
            var rows = new List<(long Entry, int Idx, byte[] Bytes)>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT entry_id, idx, blob FROM stacks WHERE entry_id > $done AND entry_id <= $next AND blob_id IS NULL AND length(blob) >= $min";
                sel.Parameters.AddWithValue("$done", done);
                sel.Parameters.AddWithValue("$next", next);
                sel.Parameters.AddWithValue("$min", StackBlobs.MinSharedBytes);
                using var reader = sel.ExecuteReader();
                while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetInt32(1), (byte[])reader.GetValue(2)));
            }
            using (var tx = conn.BeginTransaction())
            {
                findBlob.Transaction = tx;
                insertBlob.Transaction = tx;
                using (var move = conn.CreateCommand())
                {
                    move.Transaction = tx;
                    move.CommandText = "UPDATE stacks SET blob = x'', blob_id = $bid WHERE entry_id = $e AND idx = $i";
                    var pBid = move.Parameters.Add(new SqliteParameter("$bid", null));
                    var pE = move.Parameters.Add(new SqliteParameter("$e", null));
                    var pI = move.Parameters.Add(new SqliteParameter("$i", null));
                    foreach (var (entry, idx, bytes) in rows)
                    {
                        pBid.Value = BlobId(bytes);
                        pE.Value = entry;
                        pI.Value = idx;
                        move.ExecuteNonQuery();
                    }
                }
                using (var meta = conn.CreateCommand())
                {
                    meta.Transaction = tx;
                    meta.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v)";
                    meta.Parameters.AddWithValue("$k", AuditDatabase.BlobsDoneKey);
                    meta.Parameters.AddWithValue("$v", next.ToString());
                    meta.ExecuteNonQuery();
                }
                tx.Commit();
            }
            done = next;
            BackfillRows += chunk;
            if (sw.Elapsed >= budget) break;
        }
        return done < end;
    }

    /// <summary>
    /// Moves the codes of the stacks stored before the codes table (see AuditDatabase.AddCodeIds) into it, for about
    /// <paramref name="budget"/>, the stacks of about <paramref name="chunk"/> entries per transaction, and drops the
    /// old code index once all are moved. Returns whether any are left.
    /// </summary>
    public bool BackfillCodes(TimeSpan budget, int chunk = 5000)
    {
        if (!long.TryParse(GetMeta(AuditDatabase.CodesEndKey), out long end)) return false;
        long.TryParse(GetMeta(AuditDatabase.CodesDoneKey), out long done);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (done < end)
        {
            // The chunk ends at an entry rather than chunk ids on: imported ids leave wide gaps
            long next;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT entry_id FROM stacks WHERE entry_id > $done AND entry_id <= $end ORDER BY entry_id LIMIT 1 OFFSET $skip";
                sel.Parameters.AddWithValue("$done", done);
                sel.Parameters.AddWithValue("$end", end);
                sel.Parameters.AddWithValue("$skip", chunk - 1);
                next = sel.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) : end;
            }
            using (var tx = conn.BeginTransaction())
            {
                using (var move = conn.CreateCommand())
                {
                    move.Transaction = tx;
                    move.CommandText = @"INSERT OR IGNORE INTO codes(code) SELECT DISTINCT code FROM stacks WHERE entry_id > $done AND entry_id <= $next AND code_id IS NULL;
UPDATE stacks SET code_id = (SELECT id FROM codes WHERE codes.code = stacks.code), code = '' WHERE entry_id > $done AND entry_id <= $next AND code_id IS NULL;
INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v);";
                    move.Parameters.AddWithValue("$done", done);
                    move.Parameters.AddWithValue("$next", next);
                    move.Parameters.AddWithValue("$k", AuditDatabase.CodesDoneKey);
                    move.Parameters.AddWithValue("$v", next.ToString());
                    move.ExecuteNonQuery();
                }
                // Every stack has its code's id now, so the index on the (now empty) code text goes
                if (next >= end)
                {
                    using var drop = conn.CreateCommand();
                    drop.Transaction = tx;
                    drop.CommandText = "DROP INDEX IF EXISTS ix_stacks_code";
                    drop.ExecuteNonQuery();
                }
                tx.Commit();
            }
            done = next;
            BackfillRows += chunk;
            if (sw.Elapsed >= budget) break;
        }
        return done < end;
    }

    /// <summary>
    /// Fills the hours table for the entries stored before it (see AuditDatabase.AddHours), a day of timestamps per
    /// transaction for about <paramref name="budget"/>, skipping the gaps with no entries. Entries written meanwhile
    /// note their own hours; both merge. Returns whether any are left.
    /// </summary>
    public bool BackfillHours(TimeSpan budget, int hoursPerChunk = 24)
    {
        if (!long.TryParse(GetMeta(AuditDatabase.HoursNextKey), out long next)) return false;
        if (!long.TryParse(GetMeta(AuditDatabase.HoursEndKey), out long end)) return false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (next <= end)
        {
            long from = next / AuditDatabase.HourMs * AuditDatabase.HourMs;
            long to = from + hoursPerChunk * AuditDatabase.HourMs;
            using (var tx = conn.BeginTransaction())
            {
                using (var fill = conn.CreateCommand())
                {
                    fill.Transaction = tx;
                    fill.CommandText = @"INSERT INTO hours(hour, lo, hi) SELECT ts / $hour, MIN(id), MAX(id) FROM entries WHERE ts >= $from AND ts < $to AND ts <= $end GROUP BY ts / $hour
ON CONFLICT(hour) DO UPDATE SET lo = MIN(lo, excluded.lo), hi = MAX(hi, excluded.hi)";
                    fill.Parameters.AddWithValue("$hour", AuditDatabase.HourMs);
                    fill.Parameters.AddWithValue("$from", from);
                    fill.Parameters.AddWithValue("$to", to);
                    fill.Parameters.AddWithValue("$end", end);
                    fill.ExecuteNonQuery();
                }
                // The next chunk starts at the next entry, past any gap
                using (var nextCmd = conn.CreateCommand())
                {
                    nextCmd.Transaction = tx;
                    nextCmd.CommandText = "SELECT MIN(ts) FROM entries WHERE ts >= $to";
                    nextCmd.Parameters.AddWithValue("$to", to);
                    var v = nextCmd.ExecuteScalar();
                    next = v is null or DBNull ? end + 1 : Math.Min(Convert.ToInt64(v), end + 1);
                }
                using (var meta = conn.CreateCommand())
                {
                    meta.Transaction = tx;
                    meta.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v)";
                    meta.Parameters.AddWithValue("$k", AuditDatabase.HoursNextKey);
                    meta.Parameters.AddWithValue("$v", next.ToString());
                    meta.ExecuteNonQuery();
                }
                tx.Commit();
            }
            if (sw.Elapsed >= budget) break;
        }
        return next <= end;
    }

    /// <summary>
    /// Removes the "imported" tag from the data of imported entries stored before it was derived from the id (see
    /// AuditDatabase.ImportRange), only where it is exactly the derived one, a chunk of entries per transaction for
    /// about <paramref name="budget"/>. Data left empty becomes NULL. Returns whether any are left.
    /// </summary>
    public bool BackfillImportTags(TimeSpan budget, int chunk = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var range in AuditDatabase.ImportRanges(conn))
        {
            string doneKey = range.Key + ":tags_done";
            long done = long.TryParse(GetMeta(doneKey), out long d) ? d : range.Base - 1;
            while (done < range.Hi)
            {
                long next;
                using (var sel = conn.CreateCommand())
                {
                    sel.CommandText = "SELECT id FROM entries WHERE id > $done AND id <= $hi ORDER BY id LIMIT 1 OFFSET $skip";
                    sel.Parameters.AddWithValue("$done", done);
                    sel.Parameters.AddWithValue("$hi", range.Hi);
                    sel.Parameters.AddWithValue("$skip", chunk - 1);
                    next = sel.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) : range.Hi;
                }
                using (var tx = conn.BeginTransaction())
                {
                    using (var strip = conn.CreateCommand())
                    {
                        strip.Transaction = tx;
                        strip.CommandText = @"UPDATE entries SET data = NULLIF(json_remove(data, '$.imported'), '{}')
WHERE id > $done AND id <= $next AND data LIKE '%""imported""%' AND json_valid(data) AND json_extract(data, '$.imported') = $file || '#' || ((id - $base) / 2);
INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v);";
                        strip.Parameters.AddWithValue("$done", done);
                        strip.Parameters.AddWithValue("$next", next);
                        strip.Parameters.AddWithValue("$file", range.File);
                        strip.Parameters.AddWithValue("$base", range.Base);
                        strip.Parameters.AddWithValue("$k", doneKey);
                        strip.Parameters.AddWithValue("$v", next.ToString());
                        strip.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                done = next;
                BackfillRows += chunk;
                if (sw.Elapsed >= budget) return done < range.Hi || AnyImportTagsLeft();
            }
        }
        return false;
    }

    private bool AnyImportTagsLeft()
    {
        foreach (var range in AuditDatabase.ImportRanges(conn))
        {
            long done = long.TryParse(GetMeta(range.Key + ":tags_done"), out long d) ? d : range.Base - 1;
            if (done < range.Hi) return true;
        }
        return false;
    }

    private long? FindAction(string code)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM actions WHERE code = $code";
        cmd.Parameters.AddWithValue("$code", code);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>
    /// Converts the entries stored under codes that were merged into others (<see cref="AuditActions.RenamedActions"/>),
    /// keeping what the old code said in their data, and kills and fights of players with players, which had the entity
    /// codes. A chunk of entries per transaction, for about <paramref name="budget"/>. Returns whether any are left.
    /// </summary>
    public bool BackfillActions(TimeSpan budget, int chunk = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Still set to the last write's transaction, which is over
        insertAction.Transaction = null;
        foreach (var r in AuditActions.RenamedActions)
        {
            if (FindAction(r.Old) is not long old) continue;
            long to = ActionId(r.New);
            string data = r.Key == null ? "" : ", data = CASE WHEN data IS NULL OR json_valid(data) THEN json_set(IFNULL(data, '{}'), $key, $value) ELSE data END";
            int moved;
            do
            {
                using var move = conn.CreateCommand();
                move.CommandText = $"UPDATE entries SET action_id = $to{data} WHERE id IN (SELECT id FROM entries WHERE action_id = $old LIMIT $n)";
                move.Parameters.AddWithValue("$to", to);
                move.Parameters.AddWithValue("$old", old);
                move.Parameters.AddWithValue("$n", chunk);
                if (r.Key != null)
                {
                    move.Parameters.AddWithValue("$key", "$." + r.Key);
                    move.Parameters.AddWithValue("$value", r.Value);
                }
                moved = move.ExecuteNonQuery();
                BackfillRows += moved;
                if (moved == chunk && sw.Elapsed >= budget) return true;
            }
            while (moved == chunk);
            using var drop = conn.CreateCommand();
            drop.CommandText = "DELETE FROM actions WHERE id = $old";
            drop.Parameters.AddWithValue("$old", old);
            drop.ExecuteNonQuery();
            actions.Remove(r.Old);
        }
        return SplitPlayerFights(sw, budget, chunk, AuditActions.EntityKill, AuditActions.PlayerKill)
            || SplitPlayerFights(sw, budget, chunk, AuditActions.EntityDamage, AuditActions.PlayerDamage);
    }

    /// <summary>Gives the entries of <paramref name="from"/> that are about a player the code <paramref name="to"/>, oldest first, once.</summary>
    private bool SplitPlayerFights(System.Diagnostics.Stopwatch sw, TimeSpan budget, int chunk, string from, string to)
    {
        string doneKey = "playerfights:" + from;
        string? progress = GetMeta(doneKey);
        if (progress == "done") return false;
        if (FindAction(from) is long old)
        {
            long done = long.TryParse(progress, out long d) ? d : long.MinValue;
            while (true)
            {
                long? next = null;
                using (var sel = conn.CreateCommand())
                {
                    sel.CommandText = "SELECT MAX(id) FROM (SELECT id FROM entries WHERE action_id = $old AND id > $done ORDER BY id LIMIT $n)";
                    sel.Parameters.AddWithValue("$old", old);
                    sel.Parameters.AddWithValue("$done", done);
                    sel.Parameters.AddWithValue("$n", chunk);
                    if (sel.ExecuteScalar() is long max) next = max;
                }
                if (next == null) break;
                using (var move = conn.CreateCommand())
                {
                    move.CommandText = "UPDATE entries SET action_id = $to WHERE action_id = $old AND id > $done AND id <= $next AND instr(data, $about) > 0";
                    move.Parameters.AddWithValue("$to", ActionId(to));
                    move.Parameters.AddWithValue("$old", old);
                    move.Parameters.AddWithValue("$done", done);
                    move.Parameters.AddWithValue("$next", next.Value);
                    move.Parameters.AddWithValue("$about", "\"" + PlayerEntity.UidKey + "\":");
                    BackfillRows += move.ExecuteNonQuery();
                }
                done = next.Value;
                SetMeta(doneKey, done.ToString());
                if (sw.Elapsed >= budget) return true;
            }
        }
        SetMeta(doneKey, "done");
        return false;
    }

    private long TargetId(string value)
    {
        if (targets.TryGetValue(value, out long id)) return id;
        upsertTarget.Parameters["$value"].Value = value;
        id = Convert.ToInt64(upsertTarget.ExecuteScalar());
        if (targets.Count >= MaxCachedTargets) targets.Clear();
        targets[value] = id;
        return id;
    }

    /// <summary>
    /// Moves the targets of the entries stored before the targets table (see AuditDatabase.AddTargetIds) into it, for
    /// about <paramref name="budget"/>, <paramref name="chunk"/> entries per transaction. Returns whether any are left.
    /// </summary>
    public bool BackfillTargets(TimeSpan budget, int chunk = 5000)
    {
        if (!long.TryParse(GetMeta(AuditDatabase.TargetsEndKey), out long end)) return false;
        long.TryParse(GetMeta(AuditDatabase.TargetsDoneKey), out long done);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (done < end)
        {
            // The chunk ends at its last entry rather than chunk ids on: imported ids leave wide gaps
            long next;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT id FROM entries WHERE id > $done AND id <= $end ORDER BY id LIMIT 1 OFFSET $skip";
                sel.Parameters.AddWithValue("$done", done);
                sel.Parameters.AddWithValue("$end", end);
                sel.Parameters.AddWithValue("$skip", chunk - 1);
                next = sel.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) : end;
            }
            using (var tx = conn.BeginTransaction())
            {
                using (var move = conn.CreateCommand())
                {
                    move.Transaction = tx;
                    move.CommandText = @"INSERT OR IGNORE INTO targets(value) SELECT DISTINCT target FROM entries WHERE id > $done AND id <= $next AND target IS NOT NULL;
UPDATE entries SET target_id = (SELECT id FROM targets WHERE value = entries.target), target = NULL WHERE id > $done AND id <= $next AND target IS NOT NULL;
INSERT OR REPLACE INTO meta(key, value) VALUES($k, $v);";
                    move.Parameters.AddWithValue("$done", done);
                    move.Parameters.AddWithValue("$next", next);
                    move.Parameters.AddWithValue("$k", AuditDatabase.TargetsDoneKey);
                    move.Parameters.AddWithValue("$v", next.ToString());
                    move.ExecuteNonQuery();
                }
                tx.Commit();
            }
            done = next;
            BackfillRows += chunk;
            if (sw.Elapsed >= budget) break;
        }
        return done < end;
    }

    private long ActionId(string code)
    {
        if (actions.TryGetValue(code, out long id)) return id;
        insertAction.Parameters["$code"].Value = code;
        id = Convert.ToInt64(insertAction.ExecuteScalar());
        actions[code] = id;
        return id;
    }

    /// <summary>Deletes entries older than the cutoff in small chunks, so the writer never stalls for long.</summary>
    public int DeleteOlderThan(long cutoffMs, int chunk = 5000)
    {
        int total = 0;
        while (true)
        {
            var ids = new List<long>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = "SELECT id FROM entries INDEXED BY ix_entries_ts WHERE ts < $cut LIMIT $n";
                sel.Parameters.AddWithValue("$cut", cutoffMs);
                sel.Parameters.AddWithValue("$n", chunk);
                using var reader = sel.ExecuteReader();
                while (reader.Read()) ids.Add(reader.GetInt64(0));
            }
            if (ids.Count == 0) break;

            using (var tx = conn.BeginTransaction())
            {
                string list = string.Join(",", ids);
                var blobIds = new List<long>();
                using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx;
                    sel.CommandText = $"SELECT DISTINCT blob_id FROM stacks WHERE entry_id IN ({list}) AND blob_id IS NOT NULL";
                    using var reader = sel.ExecuteReader();
                    while (reader.Read()) blobIds.Add(reader.GetInt64(0));
                }
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = $"DELETE FROM stacks WHERE entry_id IN ({list}); DELETE FROM entries WHERE id IN ({list});";
                    del.ExecuteNonQuery();
                }
                // The shared bytes of the deleted stacks that no other stack has. One lookup each, on ix_stacks_blobid
                if (blobIds.Count > 0)
                {
                    using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = $"DELETE FROM blobs WHERE id IN ({string.Join(",", blobIds)}) AND NOT EXISTS (SELECT 1 FROM stacks INDEXED BY ix_stacks_blobid WHERE blob_id = blobs.id)";
                    del.ExecuteNonQuery();
                }
                tx.Commit();
            }
            total += ids.Count;
            if (ids.Count < chunk) break;
        }
        if (total > 0)
        {
            using (var hours = conn.CreateCommand())
            {
                hours.CommandText = "DELETE FROM hours WHERE hour < $h";
                hours.Parameters.AddWithValue("$h", cutoffMs / AuditDatabase.HourMs);
                hours.ExecuteNonQuery();
            }
            // Targets no entry has any more. One lookup per distinct target, on ix_entries_target
            AuditDatabase.Exec(conn, "DELETE FROM targets WHERE NOT EXISTS (SELECT 1 FROM entries INDEXED BY ix_entries_target WHERE target_id = targets.id);");
            targets.Clear();
            AuditDatabase.Exec(conn, "PRAGMA wal_checkpoint(PASSIVE);");
        }
        return total;
    }

    public void Dispose()
    {
        insertEntry.Dispose();
        insertStack.Dispose();
        upsertPlayer.Dispose();
        insertAction.Dispose();
        upsertTarget.Dispose();
        upsertCode.Dispose();
        upsertHour.Dispose();
        findBlob.Dispose();
        insertBlob.Dispose();
        insertImported?.Dispose();
        try { AuditDatabase.Exec(conn, "PRAGMA wal_checkpoint(TRUNCATE);"); } catch { /* best effort */ }
        conn.Dispose();
    }
}

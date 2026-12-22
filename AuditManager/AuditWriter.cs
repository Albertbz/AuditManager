using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// Moves records from any thread to the database on one dedicated background thread.
/// <see cref="Enqueue"/> never blocks: when the queue is full the oldest record is dropped and counted,
/// so a slow disk can never slow down the server tick.
/// </summary>
public sealed class AuditWriter : IDisposable
{
    private AuditDatabase? db;
    private readonly ILogger logger;
    private readonly AuditConfig config;
    private readonly Channel<AuditRecord> channel;
    private readonly ConcurrentQueue<Action<AuditDbWriter>> maintenance = new();
    private readonly Thread thread;
    private readonly CancellationTokenSource stop = new();
    private long dropped;
    private long written;
    private long lastDropWarningMs;
    private long lastRetentionRunMs;
    // Entries stored before the hours table get their hours' id bounds (see AuditDbWriter.BackfillHours)
    private bool actionsPending = true;
    private bool hoursPending = true;
    private int hourSlices;
    // Entries stored before the targets table get their targets moved into it (see AuditDbWriter.BackfillTargets)
    private bool targetsPending = true;
    private int targetSlices;
    // Then the stacks get their codes moved into the codes table (see AuditDbWriter.BackfillCodes)
    private bool codesPending = true;
    private int codeSlices;
    // Then imported entries lose the "imported" tag their id already tells (see AuditDbWriter.BackfillImportTags)
    private bool importTagsPending = true;
    // Stacks stored before they had a searchable name are named a slice at a time (see AuditDbWriter.BackfillStackNames)
    private bool stackNamesPending = true;
    private int stackNameSlices;
    // Then the rows stored before Follow get their fingerprints and entity ids (see AuditDbWriter.BackfillFollow)
    private bool followPending = true;
    private int followSlices;
    // Last the stacks' bytes are moved into the shared blobs table (see AuditDbWriter.BackfillBlobs)
    private bool blobsPending = true;
    private int blobSlices;

    /// <summary>Whether the backfills that bring an older database up to date are still running.</summary>
    public bool BackfillsPending => actionsPending || hoursPending || targetsPending || codesPending || importTagsPending || stackNamesPending || followPending || blobsPending;

    /// <summary>Which backfill is running and roughly how far it has got, or null when none is (or none has run a slice yet).</summary>
    public string? BackfillStatus => backfillStatus;

    private volatile string? backfillStatus;
    private AuditBackfill? progressStep;
    private long progressBase, progressTotal, lastProgressLogMs;

    public long Dropped => Interlocked.Read(ref dropped);
    public long Written => Interlocked.Read(ref written);
    public int Queued => channel.Reader.Count;

    /// <summary>Records can be enqueued right away; they are written once <see cref="Start"/> has been called.</summary>
    public AuditWriter(AuditConfig config, ILogger logger)
    {
        this.config = config;
        this.logger = logger;
        channel = Channel.CreateBounded<AuditRecord>(
            new BoundedChannelOptions(Math.Max(1000, config.MaxQueuedRecords))
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            _ => Interlocked.Increment(ref dropped));
        thread = new Thread(Run) { IsBackground = true, Name = "AuditManager writer", Priority = ThreadPriority.BelowNormal };
    }

    public void Start(AuditDatabase database)
    {
        db = database;
        thread.Start();
    }

    public void Enqueue(AuditRecord record) => channel.Writer.TryWrite(record);

    /// <summary>Runs an action with the write connection on the writer thread.</summary>
    public void EnqueueMaintenance(Action<AuditDbWriter> action) => maintenance.Enqueue(action);

    private void Run()
    {
        AuditDbWriter? writer = null;
        var batch = new List<AuditRecord>(config.WriteBatchSize);
        var reader = channel.Reader;
        // Kept across wake-ups so a timeout leaves it pending instead of cancelling it. Cancelling threw an
        // OperationCanceledException on every idle wake-up (once a second during backfills).
        // Dispose completes the channel, which ends this wait without a token.
        System.Threading.Tasks.Task<bool>? waiting = null;
        try
        {
            writer = db!.OpenWriter();
            while (true)
            {
                // Wake up at least once a minute for retention and maintenance, every second while backfilling
                waiting ??= reader.WaitToReadAsync().AsTask();
                bool more;
                if (waiting.Wait(BackfillsPending ? 1000 : 60_000))
                {
                    more = waiting.Result;
                    waiting = null;
                }
                else
                {
                    more = !stop.IsCancellationRequested;
                }

                if (!more && stop.IsCancellationRequested)
                {
                    // Shutdown: flush whatever is left
                    Drain(writer, batch, int.MaxValue);
                    break;
                }

                // Let records accumulate a little so they share one transaction
                if (reader.Count < config.WriteBatchSize && !stop.IsCancellationRequested)
                {
                    stop.Token.WaitHandle.WaitOne(config.WriteIntervalMs);
                }
                Drain(writer, batch, config.WriteBatchSize * 10);
                RunMaintenance(writer);
                if (!more) break;
            }
        }
        catch (Exception e)
        {
            logger.Error("Audit writer stopped, audit records are no longer saved: {0}", e);
        }
        finally
        {
            writer?.Dispose();
        }
    }

    private void Drain(AuditDbWriter writer, List<AuditRecord> batch, int max)
    {
        int total = 0;
        while (total < max)
        {
            batch.Clear();
            while (batch.Count < config.WriteBatchSize && channel.Reader.TryRead(out var r)) batch.Add(r);
            if (batch.Count == 0) break;
            try
            {
                writer.Write(batch);
                Interlocked.Add(ref written, batch.Count);
            }
            catch (Exception e)
            {
                Interlocked.Add(ref dropped, batch.Count);
                logger.Error("Failed to write {0} audit records: {1}", batch.Count, e.Message);
            }
            total += batch.Count;
        }

        long d = Dropped;
        long now = Environment.TickCount64;
        if (d > 0 && now - lastDropWarningMs > 60_000)
        {
            lastDropWarningMs = now;
            logger.Warning("{0} audit records have been dropped since start because the queue was full or a write failed.", d);
        }
    }

    private void RunMaintenance(AuditDbWriter writer)
    {
        while (maintenance.TryDequeue(out var action))
        {
            try { action(writer); }
            catch (Exception e) { logger.Error("Audit maintenance task failed: {0}", e); }
        }

        long now = Environment.TickCount64;
        if (config.RetentionDays > 0 && (lastRetentionRunMs == 0 || now - lastRetentionRunMs > 3_600_000))
        {
            lastRetentionRunMs = now;
            var sw = Stopwatch.StartNew();
            long cutoff = DateTimeOffset.UtcNow.AddDays(-config.RetentionDays).ToUnixTimeMilliseconds();
            try
            {
                int n = writer.DeleteOlderThan(cutoff);
                if (n > 0) logger.Notification("Deleted {0} audit entries older than {1} days in {2} ms.", n, config.RetentionDays, sw.ElapsedMilliseconds);
            }
            catch (Exception e)
            {
                logger.Error("Audit retention cleanup failed: {0}", e.Message);
            }
        }

        if (actionsPending)
        {
            try
            {
                actionsPending = writer.BackfillActions(TimeSpan.FromMilliseconds(200));
                NoteProgress(writer, AuditBackfill.Actions, actionsPending);
            }
            catch (Exception e)
            {
                // The entries keep their old action codes, shown as they are; tried again on the next start
                actionsPending = false;
                logger.Error("Converting merged actions failed: {0}", e.Message);
            }
        }
        else if (hoursPending)
        {
            try
            {
                hoursPending = writer.BackfillHours(TimeSpan.FromMilliseconds(200));
                if (hoursPending && hourSlices++ == 0) logger.Notification("Indexing stored entries by hour for faster time filters...");
                if (!hoursPending && hourSlices > 0) logger.Notification("Stored entries are indexed by hour.");
                NoteProgress(writer, AuditBackfill.Hours, hoursPending);
            }
            catch (Exception e)
            {
                // Time filters keep measuring their windows on the ts index
                hoursPending = false;
                logger.Error("Indexing stored entries by hour failed: {0}", e.Message);
            }
        }
        else if (targetsPending)
        {
            try
            {
                targetsPending = writer.BackfillTargets(TimeSpan.FromMilliseconds(200));
                if (targetsPending && targetSlices++ == 0) logger.Notification("Compacting stored entry targets for faster text search...");
                if (!targetsPending && targetSlices > 0) logger.Notification("Stored entry targets are compacted.");
                NoteProgress(writer, AuditBackfill.Targets, targetsPending);
            }
            catch (Exception e)
            {
                // The entries keep their targets in place, where the text filter still finds them
                targetsPending = false;
                logger.Error("Compacting stored entry targets failed: {0}", e.Message);
            }
        }
        else if (codesPending)
        {
            try
            {
                codesPending = writer.BackfillCodes(TimeSpan.FromMilliseconds(200));
                if (codesPending && codeSlices++ == 0) logger.Notification("Compacting stored item stack codes...");
                if (!codesPending && codeSlices > 0) logger.Notification("Stored item stack codes are compacted.");
                NoteProgress(writer, AuditBackfill.Codes, codesPending);
            }
            catch (Exception e)
            {
                // The stacks keep their codes in place, where the item filter still finds them
                codesPending = false;
                logger.Error("Compacting stored item stack codes failed: {0}", e.Message);
            }
        }
        else if (importTagsPending)
        {
            try
            {
                importTagsPending = writer.BackfillImportTags(TimeSpan.FromMilliseconds(200));
                NoteProgress(writer, AuditBackfill.ImportTags, importTagsPending);
            }
            catch (Exception e)
            {
                // The tags stay stored, where the browser still reads them
                importTagsPending = false;
                logger.Error("Compacting imported entries' tags failed: {0}", e.Message);
            }
        }
        else if (stackNamesPending)
        {
            try
            {
                stackNamesPending = writer.BackfillStackNames(TimeSpan.FromMilliseconds(200));
                if (stackNamesPending && stackNameSlices++ == 0) logger.Notification("Making stored item stacks searchable by their custom names and titles...");
                if (!stackNamesPending && stackNameSlices > 0) logger.Notification("Stored item stacks are now searchable by their custom names and titles.");
                NoteProgress(writer, AuditBackfill.StackNames, stackNamesPending);
            }
            catch (Exception e)
            {
                stackNamesPending = false;
                logger.Error("Naming stored item stacks for the text filter failed: {0}", e.Message);
            }
        }
        else if (followPending)
        {
            try
            {
                followPending = writer.BackfillFollow(TimeSpan.FromMilliseconds(200));
                db!.FollowBackfillPending = followPending;
                if (followPending && followSlices++ == 0) logger.Notification("Making stored entries followable (item fingerprints and entity ids)...");
                if (!followPending && followSlices > 0) logger.Notification("Stored entries are now followable.");
                NoteProgress(writer, AuditBackfill.Follow, followPending);
            }
            catch (Exception e)
            {
                followPending = false;
                db!.FollowBackfillPending = false;
                logger.Error("Making stored entries followable failed: {0}", e.Message);
            }
        }
        else if (blobsPending)
        {
            try
            {
                blobsPending = writer.BackfillBlobs(TimeSpan.FromMilliseconds(200));
                if (blobsPending && blobSlices++ == 0) logger.Notification("Compacting stored item data...");
                if (!blobsPending && blobSlices > 0) logger.Notification("Stored item data is compacted. New entries reuse the space it freed; /audit compact shrinks the file by it.");
                NoteProgress(writer, AuditBackfill.Blobs, blobsPending);
            }
            catch (Exception e)
            {
                // The stacks keep their bytes in place, where they are still read
                blobsPending = false;
                logger.Error("Compacting stored item data failed: {0}", e.Message);
            }
        }
    }

    /// <summary>Stops accepting records, flushes the queue and waits (bounded) for the thread to finish.</summary>
    public void Dispose()
    {
        channel.Writer.TryComplete();
        stop.Cancel();
        if (thread.IsAlive && !thread.Join(TimeSpan.FromSeconds(15)))
        {
            logger.Warning("Audit writer did not finish flushing within 15 seconds; {0} records may be lost.", Queued);
        }
        stop.Dispose();
    }

    /// <summary>
    /// After a slice of <paramref name="step"/>: updates <see cref="BackfillStatus"/>, and logs how far the step has got
    /// once a minute. A step's rows are counted when it first runs here (once per server start).
    /// </summary>
    private void NoteProgress(AuditDbWriter writer, AuditBackfill step, bool pending)
    {
        if (!pending)
        {
            backfillStatus = null;
            return;
        }
        long now = Environment.TickCount64;
        if (progressStep != step)
        {
            progressStep = step;
            lastProgressLogMs = now;
            if (step == AuditBackfill.Hours)
            {
                // Walked by timestamp, so measured by time
                long.TryParse(writer.GetMeta(AuditDatabase.HoursNextKey), out progressBase);
                long.TryParse(writer.GetMeta(AuditDatabase.HoursEndKey), out long end);
                progressTotal = end - progressBase + 1;
            }
            else
            {
                progressBase = writer.BackfillRows;
                progressTotal = writer.BackfillRowsLeft(step);
            }
        }

        double? fraction = null;
        if (step == AuditBackfill.Hours)
        {
            if (progressTotal > 0 && long.TryParse(writer.GetMeta(AuditDatabase.HoursNextKey), out long next))
                fraction = (double)(next - progressBase) / progressTotal;
        }
        else if (progressTotal > 0)
        {
            fraction = (double)(writer.BackfillRows - progressBase) / progressTotal;
        }
        // The counts are close, not exact: a step still running never shows as done
        string percent = fraction is double f ? Math.Clamp((int)(f * 100), 0, 99) + "%" : "?";
        string label = StepLabel(step);
        backfillStatus = $"step {(int)step + 1} of {StepCount}, {label}, {percent}";

        if (now - lastProgressLogMs >= 60_000)
        {
            lastProgressLogMs = now;
            logger.Notification("{0}: {1} done (step {2} of {3}).", label, percent, (int)step + 1, StepCount);
        }
    }

    private const int StepCount = 8;

    private static string StepLabel(AuditBackfill step) => step switch
    {
        AuditBackfill.Actions => "converting merged actions",
        AuditBackfill.Hours => "indexing stored entries by hour",
        AuditBackfill.Targets => "compacting stored entry targets",
        AuditBackfill.Codes => "compacting stored item stack codes",
        AuditBackfill.ImportTags => "compacting imported entries' tags",
        AuditBackfill.StackNames => "making stored item stacks searchable by name",
        AuditBackfill.Follow => "making stored entries followable",
        _ => "compacting stored item data",
    };
}

/// <summary>The backfills that bring an older database up to date, in the order they run.</summary>
public enum AuditBackfill
{
    Actions,
    Hours,
    Targets,
    Codes,
    ImportTags,
    StackNames,
    Follow,
    Blobs,
}

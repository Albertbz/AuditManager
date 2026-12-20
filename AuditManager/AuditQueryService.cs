using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// Runs browser queries on thread-pool threads, limited in parallelism and time, so admins browsing
/// never touch the server main thread or starve the writer.
/// </summary>
public sealed class AuditQueryService : IDisposable
{
    private readonly AuditDatabase db;
    private readonly AuditConfig config;
    private readonly ILogger logger;
    private readonly SemaphoreSlim slots;
    // Newest request serial per player: superseded requests that are still waiting are skipped
    private readonly ConcurrentDictionary<string, int> latestSerial = new();
    private readonly ConcurrentDictionary<string, long> lastStartMs = new();
    private readonly CancellationTokenSource shutdown = new();

    public AuditQueryService(AuditDatabase db, AuditConfig config, ILogger logger)
    {
        this.db = db;
        this.config = config;
        this.logger = logger;
        slots = new SemaphoreSlim(Math.Max(1, config.MaxConcurrentQueries));
    }

    /// <summary>Starts a query; <paramref name="onDone"/> is called on a worker thread.</summary>
    public void Submit(string playerUid, AuditQueryRequest request, Action<AuditQueryResponse> onDone)
    {
        latestSerial[playerUid] = request.Serial;
        Task.Run(async () =>
        {
            AuditQueryResponse response;
            try
            {
                // Rate limit per admin: wait out the remaining interval instead of rejecting
                long now = Environment.TickCount64;
                lastStartMs.TryGetValue(playerUid, out long last);
                long wait = config.MinQueryIntervalMs - (now - last);
                if (wait > 0) await Task.Delay((int)wait, shutdown.Token);

                await slots.WaitAsync(shutdown.Token);
                try
                {
                    // A newer request from the same admin arrived while this one waited
                    if (latestSerial.TryGetValue(playerUid, out int newest) && newest != request.Serial) return;
                    lastStartMs[playerUid] = Environment.TickCount64;

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, config.QueryTimeoutSeconds)));
                    try
                    {
                        response = request.FollowMode == FollowModes.Trail
                            ? db.QueryTrail(request, TrailOptions(), cts.Token)
                            : db.Query(request, Math.Max(1, config.PageSize), cts.Token);
                    }
                    catch (Exception e) when (cts.IsCancellationRequested && (e is OperationCanceledException || e is SqliteException))
                    {
                        response = new AuditQueryResponse { Serial = request.Serial, Error = "timeout" };
                    }
                }
                finally
                {
                    slots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                logger.Error("Audit query failed: {0}", e);
                response = new AuditQueryResponse { Serial = request.Serial, Error = "error" };
            }

            onDone(response);
        });
    }

    private AuditTrail.Options TrailOptions() => new()
    {
        PickupRadius = config.TrailPickupRadius,
        PickupMinutes = config.TrailPickupMinutes,
        MaxHops = Math.Clamp(config.TrailMaxHops, 1, 1000),
    };

    /// <summary>Loads one stack on a worker thread; <paramref name="onDone"/> gets null if it doesn't exist.</summary>
    public void LoadStack(long entryId, int index, Action<AuditStackData?> onDone)
    {
        Task.Run(async () =>
        {
            AuditStackData? data = null;
            try
            {
                await slots.WaitAsync(shutdown.Token);
                try { data = db.LoadStack(entryId, index); }
                finally { slots.Release(); }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { logger.Error("Loading audit stack failed: {0}", e); }
            onDone(data);
        });
    }

    /// <summary>Runs any blocking database function on a worker thread.</summary>
    public void Run<T>(System.Func<AuditDatabase, T> func, Action<T?> onDone)
    {
        Task.Run(async () =>
        {
            T? result = default;
            try
            {
                await slots.WaitAsync(shutdown.Token);
                try { result = func(db); }
                finally { slots.Release(); }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { logger.Error("Audit database task failed: {0}", e); }
            onDone(result);
        });
    }

    public void Forget(string playerUid)
    {
        latestSerial.TryRemove(playerUid, out _);
        lastStartMs.TryRemove(playerUid, out _);
    }

    public void Dispose()
    {
        shutdown.Cancel();
    }
}

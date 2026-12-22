using System;
using System.Collections.Generic;
using System.Linq;

namespace AuditManager.Import;

/// <summary>
/// Finds the imported records whose event is already in the audit database: captured live while the other mod was
/// logging too, or brought in by an earlier import of the same events.
/// <para>
/// The two mods don't write the same rows. The other one logs a visit to a container as one event, where the live
/// capture has a row per move, and the live capture adds up what was picked up within half a second. So items are
/// matched by what the stored rows account for: an event is a duplicate when the stored rows of the same player, around
/// the same time and place, cover all of its items. What a row covers is used up, so one stored row never hides two
/// events, and an event only partly covered is imported whole.
/// </para>
/// </summary>
internal sealed class ImportDuplicates
{
    /// <summary>How far apart in time the two mods' rows of one event may be.</summary>
    internal const long WindowMs = 5_000;
    /// <summary>The same for containers, where one event of the source stands for a whole visit.</summary>
    internal const long ContainerWindowMs = 180_000;
    /// <summary>A picked up or dropped item is logged at the item or at the player.</summary>
    private const int ItemDistance = 8;
    /// <summary>A container of more than one block may be logged at another of its blocks.</summary>
    private const int ContainerDistance = 1;
    /// <summary>Rows are kept this long behind the current batch, so what they covered is remembered.</summary>
    private const long KeepMs = 3_600_000;

    /// <summary>A stored entry and what of it hasn't been matched yet.</summary>
    internal sealed class Stored
    {
        public long Id, TimestampMs;
        public string ActorUid = "", Action = "";
        public string? Target;
        public int X, Y, Z;
        public long? EntityId;
        /// <summary>The entry itself (its block, kill or mount) was matched.</summary>
        public bool Used;
        public readonly List<StoredStack> Stacks = new();
    }

    internal sealed class StoredStack
    {
        public AuditStackRole Role;
        public string Code = "";
        /// <summary>How many of them aren't matched yet.</summary>
        public int Left;
    }

    private readonly AuditDbWriter db;
    private readonly long ownLo, ownHi;
    private readonly HashSet<long> loaded = new();
    // By player, oldest first
    private Dictionary<string, List<Stored>> byActor = new();

    /// <param name="ownLo">The lowest id of the running import, whose own entries are not looked at: events the source
    /// really has twice stay.</param>
    /// <param name="ownHi">The highest id of the running import.</param>
    public ImportDuplicates(AuditDbWriter db, long ownLo, long ownHi)
    {
        this.db = db;
        this.ownLo = ownLo;
        this.ownHi = ownHi;
    }

    /// <summary>Removes the records already stored from the batch. Returns how many.</summary>
    public int Remove(List<(long Id, AuditRecord Record)> batch)
    {
        if (batch.Count == 0) return 0;
        Load(batch);
        return byActor.Count == 0 ? 0 : batch.RemoveAll(b => IsStored(b.Record));
    }

    /// <summary>Reads the stored entries around the batch's events, leaving out the times it has none in.</summary>
    private void Load(List<(long Id, AuditRecord Record)> batch)
    {
        var times = batch.Select(b => b.Record.TimestampMs).OrderBy(t => t).ToList();
        long keepFrom = times[0] - KeepMs;
        foreach (var list in byActor.Values)
        {
            list.RemoveAll(s => s.TimestampMs < keepFrom && loaded.Remove(s.Id));
        }

        long from = times[0], to = times[0];
        var added = new HashSet<string>();
        foreach (long t in times.Append(long.MaxValue))
        {
            if (t != long.MaxValue && t - to <= 2 * ContainerWindowMs)
            {
                to = t;
                continue;
            }
            foreach (var s in db.StoredAround(from - ContainerWindowMs, to + ContainerWindowMs, ownLo, ownHi))
            {
                if (!loaded.Add(s.Id)) continue;
                if (!byActor.TryGetValue(s.ActorUid, out var list)) byActor[s.ActorUid] = list = new List<Stored>();
                list.Add(s);
                added.Add(s.ActorUid);
            }
            from = to = t;
        }
        foreach (string uid in added) byActor[uid].Sort((a, b) => a.TimestampMs != b.TimestampMs ? a.TimestampMs.CompareTo(b.TimestampMs) : a.Id.CompareTo(b.Id));
    }

    private bool IsStored(AuditRecord r)
    {
        if (r.ActorUid == null || !byActor.TryGetValue(r.ActorUid, out var stored)) return false;
        switch (r.Action)
        {
            case AuditActions.BlockBreak:
                return Use(r, stored, s => SameBlock(r, s, AuditStackRole.Broken) && s.Action is AuditActions.BlockBreak
                    or AuditActions.GroundTake or AuditActions.ItemPickup or AuditActions.CarryPickup);
            case AuditActions.BlockPlace:
                return Use(r, stored, s => SameBlock(r, s, AuditStackRole.Placed) && s.Action is AuditActions.BlockPlace
                    or AuditActions.GroundPut or AuditActions.BlockChange or AuditActions.CarryPlace);
            case AuditActions.PlayerKill:
                // The source has the code of any player, the live capture who it was. Imports from before player kills had
                // an action of their own stored them as killed entities
                return Use(r, stored, s => (s.Action == r.Action || s.Action == AuditActions.EntityKill && s.Target == r.Target) && Near(r, s, ItemDistance));
            case AuditActions.EntityKill or AuditActions.EntityMount or AuditActions.EntityDismount:
                long? entity = AuditDbWriter.EntityIdOf(r.Data);
                return Use(r, stored, s => s.Action == r.Action
                    && (entity != null && s.EntityId != null ? entity == s.EntityId : s.Target == r.Target && Near(r, s, ItemDistance)));
            case AuditActions.ItemDrop:
                return Cover(r, stored, AuditStackRole.Dropped, WindowMs, s => Near(r, s, ItemDistance));
            case AuditActions.ItemPickup:
                return Cover(r, stored, AuditStackRole.PickedUp, WindowMs, s => Near(r, s, ItemDistance));
            case AuditActions.InventoryTake or AuditActions.GroundTake:
                return Cover(r, stored, AuditStackRole.Taken, ContainerWindowMs, s => SameContainer(r, s));
            case AuditActions.InventoryPut or AuditActions.GroundPut:
                return Cover(r, stored, AuditStackRole.Put, ContainerWindowMs, s => SameContainer(r, s));
            default:
                return false;
        }
    }

    /// <summary>Matches the record to the oldest stored entry in the window that fits and isn't matched yet.</summary>
    private static bool Use(AuditRecord r, List<Stored> stored, Func<Stored, bool> fits)
    {
        var match = Around(stored, r.TimestampMs, WindowMs).FirstOrDefault(s => !s.Used && fits(s));
        if (match == null) return false;
        match.Used = true;
        return true;
    }

    /// <summary>The record's items of this role, by code.</summary>
    private static Dictionary<string, int> Wanted(AuditRecord r, AuditStackRole role)
    {
        var wanted = new Dictionary<string, int>();
        foreach (var s in r.Stacks)
        {
            if (s.Role == role) wanted[s.Code] = wanted.GetValueOrDefault(s.Code) + s.Quantity;
        }
        return wanted;
    }

    /// <summary>
    /// Whether the stored entries that fit have all of the record's items of this role. If so they are used up, those
    /// at the very same spot first, then the oldest: the events come in order of time, so the newer entries are left for
    /// the events after this one, which can't reach as far back. If not, nothing is.
    /// </summary>
    private static bool Cover(AuditRecord r, List<Stored> stored, AuditStackRole role, long window, Func<Stored, bool> fits)
    {
        var wanted = Wanted(r, role);
        if (wanted.Count == 0) return false;

        var uses = new List<(StoredStack Stack, int Quantity)>();
        foreach (var s in Around(stored, r.TimestampMs, window).Where(fits)
            .OrderBy(s => Near(r, s, 0) ? 0 : 1).ThenBy(s => s.TimestampMs))
        {
            foreach (var stack in s.Stacks)
            {
                if (stack.Role != role || stack.Left <= 0 || !wanted.TryGetValue(stack.Code, out int left)) continue;
                int n = Math.Min(left, stack.Left);
                uses.Add((stack, n));
                if (left == n) wanted.Remove(stack.Code);
                else wanted[stack.Code] = left - n;
            }
            if (wanted.Count == 0) break;
        }
        if (wanted.Count > 0) return false;
        foreach (var (stack, n) in uses) stack.Left -= n;
        return true;
    }

    private static IEnumerable<Stored> Around(List<Stored> stored, long ts, long window)
    {
        int lo = 0, hi = stored.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (stored[mid].TimestampMs < ts - window) lo = mid + 1;
            else hi = mid;
        }
        for (; lo < stored.Count && stored[lo].TimestampMs <= ts + window; lo++) yield return stored[lo];
    }

    /// <summary>The same block at the same spot. The live capture's stack may be another variant of it (a sign facing elsewhere).</summary>
    private static bool SameBlock(AuditRecord r, Stored s, AuditStackRole role) =>
        Near(r, s, 0) && (s.Target == r.Target || s.Stacks.Any(k => k.Role == role && k.Code == r.Target));

    private static bool SameContainer(AuditRecord r, Stored s) =>
        AuditDbWriter.EntityIdOf(r.Data) is long entity && s.EntityId != null ? entity == s.EntityId : Near(r, s, ContainerDistance);

    private static bool Near(AuditRecord r, Stored s, int distance) =>
        Math.Abs(r.X - s.X) <= distance && Math.Abs(r.Y - s.Y) <= distance && Math.Abs(r.Z - s.Z) <= distance;
}

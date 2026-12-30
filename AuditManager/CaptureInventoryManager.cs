using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// The InventoryManager mod (when it is installed): admins opening the inventory of another player, who may be offline,
/// and moving items out of it and into it. Each is a row of the admin about that player.
/// <para>
/// It logs lines of text for these, and its window is an opened container to the game, so without this each move would
/// be a line and a "Took from container" row. Both are left out once the row is recorded: the line here
/// (<see cref="Suppressing"/>), the container row by <see cref="CaptureInventory"/> (<see cref="Records"/>).
/// </para>
/// <para>
/// The mod counts a player's items before and after each action of an admin, and compares the two for its lines. The
/// stacks it counts are noted along with it, so the rows say the same as the lines, with the items themselves. Its types
/// are never referenced at compile time: its methods are found by name and patched.
/// </para>
/// </summary>
internal sealed class CaptureInventoryManager : IDisposable
{
    public const string ModId = "playerinventorymanager";

    /// <summary>The class of the inventories its window opens for the admin: "invmanager-{inventory}-{uid}".</summary>
    private const string ViewClassName = "invmanager";

    /// <summary>What a bag holds is counted on its own, as the mod does: a bag is the same one when something is put in it.</summary>
    private static readonly string[] IgnoredAttributes = GlobalConstants.IgnoredStackAttributes.Append("backpack").ToArray();

    internal static CaptureInventoryManager? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly MethodInfo? partName;
    private readonly bool recordsMoves;

    /// <summary>A stack counted in one of the player's inventories ("hotbar", "bags"...), with its size at that moment.</summary>
    internal sealed record Counted(string Part, ItemStack Stack, int Size);

    /// <summary>What was taken from or put into one player's inventories, and which ones.</summary>
    internal sealed class Moved
    {
        public readonly List<(ItemStack Stack, int Quantity)> Stacks = new();
        public readonly List<string> Parts = new();
    }

    /// <summary>The stacks in each of the mod's counts, for as long as the mod keeps the count.</summary>
    private readonly ConditionalWeakTable<object, List<Counted>> counts = new();

    /// <summary>What the line being written on this thread says is recorded as a row.</summary>
    [ThreadStatic] internal static bool Suppressing;
    /// <summary>An admin in creative mode just made an item straight in one of the player's slots.</summary>
    [ThreadStatic] internal static bool Creating;

    public static bool Present(ICoreAPI api) => api.ModLoader.IsModEnabled(ModId);

    private static bool On => Instance is { } self && self.config.CaptureInventoryManager;

    /// <summary>Whether what moves in and out of this inventory is recorded here: it is a player's, opened by an admin.</summary>
    public static bool Records(IInventory? inv) => inv?.ClassName == ViewClassName && On && Instance!.recordsMoves;

    public CaptureInventoryManager(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        Type? lines = AccessTools.TypeByName("InventoryManager.ChangeLog");
        Type? count = AccessTools.TypeByName("InventoryManager.Snapshot");
        partName = lines == null ? null : AccessTools.Method(lines, "NameOf");
        Patch(harmony, lines, "Opened", nameof(OpenedPrefix), null, nameof(LineFinalizer), "opening inventories");
        Patch(harmony, lines, "Closed", nameof(ClosedPrefix), null, nameof(LineFinalizer), "closing inventories");
        recordsMoves = Patch(harmony, count, "Add", null, nameof(CountPostfix), null, "counting items")
            && Patch(harmony, lines, "Changed", nameof(ChangedPrefix), null, nameof(LineFinalizer), "moving items");
    }

    private bool Patch(Harmony harmony, Type? type, string method, string? prefix, string? postfix, string? finalizer, string what)
    {
        try
        {
            var target = type == null ? null : AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == method);
            if (target == null)
            {
                sapi.Logger.Warning("[auditmanager] InventoryManager is installed but its method for {0} was not found (another InventoryManager version?); "
                    + "that is recorded from its log lines only.", what);
                return false;
            }
            HarmonyMethod? Own(string? name) => name == null ? null : new HarmonyMethod(typeof(CaptureInventoryManager), name);
            harmony.Patch(target, prefix: Own(prefix), postfix: Own(postfix), finalizer: Own(finalizer));
            return true;
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch InventoryManager for {0}: {1}", what, e.Message);
            return false;
        }
    }

    /// <summary>Runs a recording. When it fails, the mod's line is kept in its place.</summary>
    private static void Try(Action<CaptureInventoryManager> record)
    {
        if (!On) return;
        try { record(Instance!); }
        catch (Exception e) { Instance?.sapi.Logger.Debug("[auditmanager] InventoryManager capture failed: {0}", e.Message); }
    }

    // ---- Harmony patches (the arguments by position: admin, player, uid...) ----

    public static void OpenedPrefix(string __0, string __1, string __2, bool __3) => Try(self =>
    {
        var row = self.Row(AuditActions.InventoryManagerOpen, __0, __1, __2);
        if (!__3) row.WithData("player", "offline");
        self.log.Record(row);
        Suppressing = true;
    });

    /// <summary>Closing the window is no action, like closing a chest.</summary>
    public static void ClosedPrefix() => Try(_ => Suppressing = true);

    public static void CountPostfix(object __instance, object __0, ItemStack? __1) => Try(self =>
    {
        if (__1 is not { StackSize: > 0 }) return;
        string part = self.partName?.Invoke(null, new[] { __0 }) as string ?? __0.ToString()!;
        self.counts.GetOrCreateValue(__instance).Add(new Counted(part, __1, __1.StackSize));
    });

    public static void ChangedPrefix(string __0, string __1, string __2, object __3, object __4) => Try(self =>
    {
        var (taken, put) = Compare(self.CountOf(__3), self.CountOf(__4), (a, b) => a.Equals(self.sapi.World, b, IgnoredAttributes));
        bool created = Creating;
        if (taken.Stacks.Count > 0 && !created) self.log.Record(self.MoveRow(AuditActions.InventoryManagerTake, AuditStackRole.Taken, taken, "from", __0, __1, __2));
        if (put.Stacks.Count > 0)
        {
            var row = self.MoveRow(AuditActions.InventoryManagerPut, created ? AuditStackRole.MadeInto : AuditStackRole.Put, put, "into", __0, __1, __2);
            // What was in the slot is gone
            if (created) foreach (var (stack, quantity) in taken.Stacks) row.Stack(AuditStackRole.Other, stack, quantity);
            self.log.Record(row);
        }
        Suppressing = taken.Stacks.Count + put.Stacks.Count > 0;
    });

    public static void LineFinalizer()
    {
        Suppressing = false;
        Creating = false;
    }

    // ---- Rows ----

    private List<Counted> CountOf(object count) => counts.TryGetValue(count, out var stacks) ? stacks : new List<Counted>();

    /// <summary>A row of the admin about the player, where the admin is: the player can be anywhere, or offline.</summary>
    private AuditRecord Row(string action, string admin, string player, string uid)
    {
        var rec = PlayerEntity.About(AuditRecord.Create(action).WithTarget(player), uid, sapi.World.PlayerByUid(uid)?.Entity?.Code?.ToString());
        return sapi.World.AllOnlinePlayers.FirstOrDefault(p => p.PlayerName == admin) is { } online ? rec.By(online).At(online.Entity) : rec.By(null, admin);
    }

    private AuditRecord MoveRow(string action, AuditStackRole role, Moved moved, string where, string admin, string player, string uid)
    {
        var row = Row(action, admin, player, uid).WithData(where, string.Join(", ", moved.Parts));
        foreach (var (stack, quantity) in moved.Stacks) row.Stack(role, stack, quantity);
        return row.Qty(moved.Stacks.Sum(s => s.Quantity));
    }

    /// <summary>
    /// What went out and came in between two counts. Compared for each inventory on its own, like the mod does; the same
    /// item in several (shift-clicked into the hotbar and the bags) is one stack.
    /// </summary>
    internal static (Moved Taken, Moved Put) Compare(List<Counted> before, List<Counted> after, System.Func<ItemStack, ItemStack, bool> same)
    {
        Moved taken = new(), put = new();
        foreach (string part in before.Concat(after).Select(c => c.Part).Distinct())
        {
            var kinds = new List<(ItemStack Kind, List<Counted> Before, List<Counted> After)>();
            void Sort(IEnumerable<Counted> stacks, bool isAfter)
            {
                foreach (var c in stacks.Where(c => c.Part == part))
                {
                    int at = kinds.FindIndex(k => ReferenceEquals(k.Kind, c.Stack) || same(k.Kind, c.Stack));
                    if (at < 0)
                    {
                        at = kinds.Count;
                        kinds.Add((c.Stack, new(), new()));
                    }
                    (isAfter ? kinds[at].After : kinds[at].Before).Add(c);
                }
            }
            Sort(before, false);
            Sort(after, true);
            foreach (var (_, was, now) in kinds)
            {
                int difference = now.Sum(c => c.Size) - was.Sum(c => c.Size);
                if (difference == 0) continue;
                var (moved, side, other) = difference < 0 ? (taken, was, now) : (put, now, was);
                // Of several alike (bags with different things in them): the one that is only there on this side
                var stack = (side.Find(c => !other.Exists(o => ReferenceEquals(o.Stack, c.Stack))) ?? side[0]).Stack;
                int known = moved.Stacks.FindIndex(s => same(s.Stack, stack));
                if (known < 0) moved.Stacks.Add((stack, Math.Abs(difference)));
                else moved.Stacks[known] = (moved.Stacks[known].Stack, moved.Stacks[known].Quantity + Math.Abs(difference));
                if (!moved.Parts.Contains(part)) moved.Parts.Add(part);
            }
        }
        return (taken, put);
    }

    public void Dispose()
    {
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

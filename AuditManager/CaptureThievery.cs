using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// The Thievery mod (when it is installed), which logs nothing of its own but keys put on and taken off its key hooks:
/// <list type="bullet">
/// <item>Locks picked, and picks that failed and locked the player out; locks opened and shut with a key. What a ruin's
/// lock gives for being opened is on that row.</item>
/// <item>Keys bound to a lock, named and copied into a mold; locks' ids copied and pasted with a lock tool.</item>
/// <item>Pickpocketing, on the thief, with the items out of the victim's inventory.</item>
/// <item>Breaching charges going off, as explosions; and what a reinforced container lost to a charge or a bomb.</item>
/// </list>
/// <para>
/// It also gets in the way of vanilla's records in two places, mended here: a click on a chest with a lockpick, key or
/// lock tool counts as handled though the chest stays shut (<see cref="ClickPostfix"/>), and its key mold leaves out
/// vanilla's "Took" lines (<see cref="MoldPostfix"/>).
/// </para>
/// <para>
/// Thievery's types are never referenced at compile time: its methods are found by name and patched. Most of what it does
/// comes in as network packets, so outside any <see cref="InteractionFrame"/>. A row is only made when something changed:
/// its server takes the client's word for most things.
/// </para>
/// </summary>
internal sealed class CaptureThievery : IDisposable
{
    public const string ModId = "thievery";

    /// <summary>Who Thievery reinforces the locked blocks of ruins as, and how the ids of their locks start.</summary>
    private const string RuinUid = "010100110100111101010011", RuinLock = "structlock_";
    /// <summary>The owner named on rows about a ruin's lock.</summary>
    internal const string RuinOwner = "(ruin)";

    /// <summary>Put on a lockpick while it is used, and taken off after: not part of the item.</summary>
    internal const string SessionKey = "thievery.lockpickSessionToken";

    /// <summary>How long the row of an opened ruin lock waits for its loot: the client asks for it right after.</summary>
    private const int RewardWaitMs = 2000;

    /// <summary>
    /// Failed pickpocketing of the same victim this soon after the last is the same attempt: Thievery trips over a victim
    /// with nothing to steal, and tries again every tick until it fails.
    /// </summary>
    private const long SameAttemptMs = 5000;

    internal static CaptureThievery? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;
    private readonly Type? modConfig;
    private int patched, missing;

    /// <summary>Rows of ruin locks just opened, waiting for the loot that comes with it.</summary>
    private readonly Dictionary<BlockPos, AuditRecord> awaitingReward = new();
    private readonly Dictionary<(string Thief, string Victim), long> failedPickpockets = new();

    /// <summary>A block's lock at some moment.</summary>
    internal sealed record Lock(string? Uid, bool Locked, string? Type, bool RewardGiven)
    {
        public bool Exists => !string.IsNullOrEmpty(Uid) || !string.IsNullOrEmpty(Type);
    }

    /// <summary>A reinforced block as it was before a blast: what was in it, and its lock.</summary>
    internal sealed record Guarded(BlockPos Pos, int BlockId, string? Code, ItemStack? Icon, ItemStack?[] Slots, Lock? Lock, CaptureReinforcement.Strength Reinforced);

    /// <summary>A lock about to be toggled.</summary>
    public sealed class LockState
    {
        internal BlockPos Pos = null!;
        internal Lock Before = null!;
    }

    /// <summary>A pickpocketing attempt running on this thread.</summary>
    private sealed class Attempt
    {
        public ItemStack?[]? Before;
        public bool Tried;
    }

    /// <summary>What the methods around it were collecting on this thread, while a pickpocketing attempt runs.</summary>
    private sealed record OuterAttempt(Attempt? Attempt, List<ItemStack>? Drops);

    private sealed record Breach(BlockPos Pos, ItemStack? Charge, string? Uid, float Radius, List<Guarded> Guarded, Dictionary<BlockPos, int> Strengths);

    private sealed record Reward(BlockPos Pos, ItemStack?[] Slots, List<ItemStack>? Outer);

    [ThreadStatic] private static Attempt? attempt;
    /// <summary>Collects the items dropped while one of the patched methods runs on this thread.</summary>
    [ThreadStatic] private static List<ItemStack>? drops;

    public static bool Present(ICoreAPI api) => api.ModLoader.IsModEnabled(ModId);

    public CaptureThievery(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;
        modConfig = AccessTools.TypeByName("Thievery.Config.ModConfig");

        Type? system = AccessTools.TypeByName("Thievery.ThieveryModSystem");
        Type? pickpocket = AccessTools.TypeByName("Thievery.StickyFingers.EntityBehaviorPickpocket");
        Patch(harmony, Method(system, "OnLockPickCompletePacket"), nameof(LockPrefix), nameof(PickPostfix), null, "picking locks");
        Patch(harmony, Method(system, "OnLockPickLockoutPacket"), null, nameof(LockoutPostfix), null, "failing to pick locks");
        Patch(harmony, Method(system, "OnUseKeyOnLockPacket"), nameof(LockPrefix), nameof(KeyUsePostfix), null, "using keys");
        Patch(harmony, Method(system?.GetNestedType("WorldgenPickRewardGiver", BindingFlags.Public | BindingFlags.NonPublic), "GrantWorldgenPickRewardOnce"),
            nameof(RewardPrefix), null, nameof(RewardFinalizer), "the loot of ruin locks");
        Patch(harmony, Method(system, "OnBindKeyToLockPacket"), nameof(HeldPrefix), nameof(BindPostfix), null, "binding keys to locks");
        Patch(harmony, HandlerOf(system, "KeyNameUpdatePacket"), nameof(HeldPrefix), nameof(NamePostfix), null, "naming keys");
        Patch(harmony, Method(system, "OnTransformMoldRequest"), nameof(MoldSlotPrefix), nameof(ImprintPostfix), null, "copying keys into molds");
        Patch(harmony, Method(AccessTools.TypeByName("Thievery.LockAndKey.ItemLockTool"), "OnHeldInteractStart"), nameof(LockToolPrefix), nameof(LockToolPostfix), null, "lock tools");
        Patch(harmony, Method(pickpocket, "AttemptPickpocket"), nameof(AttemptPrefix), null, nameof(AttemptFinalizer), "pickpocketing");
        Patch(harmony, Method(pickpocket, "StealOne"), nameof(StealPrefix), null, null, "pickpocketed items");
        Patch(harmony, Method(AccessTools.TypeByName("Thievery.LockAndKey.BreachingCharge.BlockEntityBreachingCharge"), "BreachArea"),
            nameof(BreachPrefix), null, nameof(BreachFinalizer), "breaching charges");
        // Vanilla's, as Thievery changes them
        Patch(harmony, Method(typeof(BlockBehaviorLockable), nameof(BlockBehaviorLockable.OnBlockInteractStart)), null, nameof(ClickPostfix), null, "clicks on locks");
        Patch(harmony, Method(typeof(BlockEntityToolMold), nameof(BlockEntityToolMold.OnPlayerInteract)), nameof(MoldPrefix), nameof(MoldPostfix), null, "taking cast keys");
        sapi.Event.OnEntitySpawn += OnEntitySpawn;

        sapi.Logger.Debug("[auditmanager] Recording Thievery natively: {0} of {1} methods patched.", patched, patched + missing);
    }

    #region Setup

    private static MethodInfo? Method(Type? type, string name) => type == null ? null : AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == name);

    /// <summary>The server's handler of a packet that is written as a lambda, so has no name to go by.</summary>
    private static MethodInfo? HandlerOf(Type? system, string packet)
    {
        if (system == null) return null;
        return system.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public).Prepend(system).SelectMany(AccessTools.GetDeclaredMethods)
            .FirstOrDefault(m => m.GetParameters() is { Length: 2 } p && p[0].ParameterType == typeof(IServerPlayer) && p[1].ParameterType.Name == packet);
    }

    private void Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string? finalizer, string what)
    {
        if (target == null)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Thievery is installed but its method for {0} was not found (another Thievery version?); that won't be recorded.", what);
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureThievery), prefix) { priority = Priority.First },
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureThievery), postfix) { priority = Priority.Last },
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(CaptureThievery), finalizer));
            patched++;
        }
        catch (Exception e)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Could not patch Thievery for {0}: {1}", what, e.Message);
        }
    }

    private static bool On => Instance is { } self && self.config.CaptureThievery;

    /// <summary>Runs a recording while the capture is on. One that fails is logged, and Thievery goes on as if it weren't recorded.</summary>
    private static void Try(Action<CaptureThievery> record)
    {
        if (!On || Instance is not { } self) return;
        try { record(self); }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] Thievery capture failed: {0}", e.Message); }
    }

    /// <summary>A field or property of one of Thievery's objects.</summary>
    private static T? Get<T>(object? of, string name)
    {
        if (of == null) return default;
        var type = of.GetType();
        object? value = type.GetProperty(name, AccessTools.all) is { } p ? p.GetValue(of) : type.GetField(name, AccessTools.all)?.GetValue(of);
        return value is T t ? t : default;
    }

    #endregion

    #region Locks

    private Lock? LockAt(BlockPos pos)
    {
        var data = sapi.World.BlockAccessor.GetBlockEntity(pos)?.Behaviors?.FirstOrDefault(b => b.GetType().Name == "BlockEntityThieveryLockData");
        return data == null ? null : new Lock(Get<string>(data, "LockUID"), Get<bool>(data, "LockedState"), Get<string>(data, "LockType"), Get<bool>(data, "WorldGenPickRewardGranted"));
    }

    private CaptureReinforcement.Strength? ReinforcementAt(BlockPos pos)
        => CaptureReinforcement.Read(sapi.ModLoader.GetModSystem<ModSystemBlockReinforcement>(), pos);

    private static bool IsRuin(Lock? l, CaptureReinforcement.Strength? r)
        => l?.Uid?.StartsWith(RuinLock, StringComparison.Ordinal) == true || r?.OwnerUid == RuinUid;

    private static void AddOwner(AuditRecord row, Lock? l, CaptureReinforcement.Strength? r)
    {
        if (IsRuin(l, r)) row.WithData("owner", RuinOwner);
        else if (r != null) CaptureReinforcement.AddOwner(row, row.ActorUid, r);
    }

    /// <summary>A row about the lock on a block: the block, the lock's type and whose it is.</summary>
    private AuditRecord LockRow(string action, IServerPlayer player, BlockPos pos, Lock l, ItemStack? tool)
    {
        var row = AuditRecord.Create(action).By(player).At(pos).WithTarget(sapi.World.BlockAccessor.GetBlock(pos).Code?.ToString())
            .Stack(AuditStackRole.Container, blocks.BlockStack(pos), 1).Stack(AuditStackRole.Other, Tool(tool), 1);
        if (!string.IsNullOrEmpty(l.Type)) row.WithData("lock", l.Type);
        AddOwner(row, l, ReinforcementAt(pos));
        return row;
    }

    private static ItemStack? Held(IServerPlayer? player) => player?.InventoryManager?.ActiveHotbarSlot?.Itemstack;

    /// <summary>The tool without what Thievery only marks it with while it is used.</summary>
    internal static ItemStack? Tool(ItemStack? held)
    {
        if (held?.Attributes?.HasAttribute(SessionKey) != true) return held;
        var tool = held.Clone();
        tool.Attributes.RemoveAttribute(SessionKey);
        return tool;
    }

    public static void LockPrefix(object __1, out LockState? __state)
    {
        LockState? state = null;
        Try(self =>
        {
            if (Get<BlockPos>(__1, "BlockPos") is { } pos && self.LockAt(pos) is { } before) state = new LockState { Pos = pos.Copy(), Before = before };
        });
        __state = state;
    }

    public static void PickPostfix(IServerPlayer __0, LockState? __state) => Try(self => self.RecordToggle(AuditActions.ThieveryPick, __0, __state, true));

    // Only an aged key, found in a ruin, earns the loot of its lock
    public static void KeyUsePostfix(IServerPlayer __0, LockState? __state)
        => Try(self => self.RecordToggle(AuditActions.ThieveryKeyUse, __0, __state, Held(__0)?.Collectible?.Code?.Path == "key-aged"));

    private void RecordToggle(string action, IServerPlayer player, LockState? state, bool earnsLoot)
    {
        if (state == null || LockAt(state.Pos) is not { } now || now.Locked == state.Before.Locked) return;
        var row = LockRow(action, player, state.Pos, now, Held(player)).WithData("now", now.Locked ? "locked" : "unlocked");
        if (!earnsLoot || now.Locked || now.RewardGiven || !IsRuin(now, ReinforcementAt(state.Pos)))
        {
            log.Record(row);
            return;
        }
        var pos = state.Pos;
        FlushAwaiting(pos);
        awaitingReward[pos] = row;
        sapi.Event.RegisterCallback(_ =>
        {
            if (awaitingReward.TryGetValue(pos, out var waiting) && waiting == row) FlushAwaiting(pos);
        }, RewardWaitMs);
    }

    private void FlushAwaiting(BlockPos pos)
    {
        if (awaitingReward.Remove(pos, out var row)) log.Record(row);
    }

    public static void LockoutPostfix(IServerPlayer __0, object __1) => Try(self =>
    {
        if (Get<BlockPos>(__1, "BlockPos") is not { } pos || self.LockAt(pos) is not { } l) return;
        // Thievery ignores it for another lock than the one there
        if (Get<string>(__1, "LockUid") is { Length: > 0 } uid && !string.IsNullOrEmpty(l.Uid) && uid != l.Uid) return;
        object? game = Get<object>(self.modConfig?.GetProperty("Instance", AccessTools.all)?.GetValue(null), "MiniGame");
        string time = Get<bool>(game, "PermanentLockBreak") ? "for good" : Math.Max(1, Get<int>(game, "ProbeLockoutMinutes")).ToString(CultureInfo.InvariantCulture) + " min";
        self.log.Record(self.LockRow(AuditActions.ThieveryPickFail, __0, pos, l, Held(__0))
            .WithData("locked out", IsRuin(l, self.ReinforcementAt(pos)) ? time + ", for everyone" : time));
    });

    #endregion

    #region Loot of ruin locks

    private static ItemStack?[] Snapshot(IInventory? inventory) => inventory?.Select(s => s?.Itemstack?.Clone()).ToArray() ?? Array.Empty<ItemStack?>();

    private IInventory? InventoryAt(BlockPos pos) => (sapi.World.BlockAccessor.GetBlockEntity(pos) as IBlockEntityContainer)?.Inventory;

    /// <summary>How many of a slot's stack were taken from it (negative: added).</summary>
    private static int Missing(ItemStack? before, ItemStack? now) => (before?.StackSize ?? 0) - (now?.StackSize ?? 0);

    public static void RewardPrefix(BlockPos __1, out object? __state)
    {
        Reward? state = null;
        Try(self =>
        {
            state = new Reward(__1.Copy(), Snapshot(self.InventoryAt(__1)), drops);
            drops = new List<ItemStack>();
        });
        __state = state;
    }

    public static void RewardFinalizer(IServerPlayer __4, object? __state)
    {
        if (__state is not Reward state) return;
        var fell = drops ?? new List<ItemStack>();
        drops = state.Outer;
        Try(self =>
        {
            var found = new List<(AuditStackRole Role, ItemStack Stack, int Count)>();
            var now = self.InventoryAt(state.Pos);
            for (int i = 0; now != null && i < Math.Min(now.Count, state.Slots.Length); i++)
            {
                int added = -Missing(state.Slots[i], now[i]?.Itemstack);
                if (added > 0 && now[i]?.Itemstack is { } loot) found.Add((AuditStackRole.MadeInto, loot, added));
            }
            foreach (var s in fell) found.Add((AuditStackRole.MadeOnGround, s, s.StackSize));
            if (found.Count > 0)
            {
                if (!self.awaitingReward.TryGetValue(state.Pos, out var row))
                {
                    // Came too late for the row of the lock
                    if (self.LockAt(state.Pos) is not { } l) return;
                    self.awaitingReward[state.Pos] = row = self.LockRow(AuditActions.ThieveryPick, __4, state.Pos, l, Held(__4)).WithData("now", "unlocked");
                }
                foreach (var (role, stack, count) in found) row.Stack(role, stack, count);
            }
            self.FlushAwaiting(state.Pos);
        });
    }

    private void OnEntitySpawn(Entity entity)
    {
        if (drops != null && entity is EntityItem { Itemstack: { } stack }) drops.Add(stack.Clone());
    }

    #endregion

    #region Keys and lock tools

    public static void HeldPrefix(IServerPlayer __0, out ItemStack? __state)
    {
        ItemStack? held = null;
        Try(_ => held = Held(__0)?.Clone());
        __state = held;
    }

    private static string? Attr(ItemStack? stack, string key) => stack?.Attributes?.GetString(key) is { Length: > 0 } s ? s : null;

    public static void BindPostfix(IServerPlayer __0, object __1, ItemStack? __state) => Try(self =>
    {
        if (__state == null || Held(__0) is not { } key || Attr(key, "keyUID") == Attr(__state, "keyUID")) return;
        if (Get<BlockPos>(__1, "BlockPos") is not { } pos || self.LockAt(pos) is not { } l) return;
        self.log.Record(self.LockRow(AuditActions.ThieveryKey, __0, pos, l, null).WithData(AuditActions.HowKey, AuditActions.KeyBound)
            .Stack(AuditStackRole.Before, __state).Stack(AuditStackRole.After, key));
    });

    public static void NamePostfix(IServerPlayer __0, ItemStack? __state) => Try(self =>
    {
        if (__state == null || Held(__0) is not { } key || Attr(key, "keyName") is not { } name || name == Attr(__state, "keyName")) return;
        var row = AuditRecord.Create(AuditActions.ThieveryKey).By(__0).At(__0.Entity).WithTarget(key.Collectible?.Code?.ToString())
            .WithData(AuditActions.HowKey, AuditActions.KeyNamed).WithData("name", name)
            .Stack(AuditStackRole.Before, __state).Stack(AuditStackRole.After, key);
        if (Attr(__state, "keyName") is { } was) row.WithData("was", was);
        self.log.Record(row);
    });

    private ItemStack? MoldSlot(object packet)
    {
        int slot = Get<int>(packet, "SlotIndex");
        return Get<BlockPos>(packet, "BlockPos") is { } pos && InventoryAt(pos) is { } inv && slot >= 0 && slot < inv.Count ? inv[slot]?.Itemstack : null;
    }

    public static void MoldSlotPrefix(object __1, out ItemStack? __state)
    {
        ItemStack? mold = null;
        Try(self => mold = self.MoldSlot(__1)?.Clone());
        __state = mold;
    }

    public static void ImprintPostfix(IServerPlayer __0, object __1, ItemStack? __state) => Try(self =>
    {
        if (__state == null || self.MoldSlot(__1) is not { } mold || mold.Collectible == __state.Collectible) return;
        var pos = Get<BlockPos>(__1, "BlockPos")!;
        var row = AuditRecord.Create(AuditActions.ThieveryKey).By(__0).At(pos).WithTarget(self.sapi.World.BlockAccessor.GetBlock(pos).Code?.ToString())
            .WithData(AuditActions.HowKey, AuditActions.KeyImprinted)
            .Stack(AuditStackRole.Consumed, __state).Stack(AuditStackRole.MadeInto, mold).Stack(AuditStackRole.Other, Held(__0));
        if (Attr(mold, "keyName") is { } name) row.WithData("name", name);
        self.log.Record(row);
    });

    /// <summary>A lock tool about to be used on a lock.</summary>
    public sealed class ToolState
    {
        internal ItemStack Tool = null!;
        internal Lock Lock = null!;
    }

    public static void LockToolPrefix(ItemSlot slot, EntityAgent byEntity, BlockSelection? blockSel, out ToolState? __state)
    {
        ToolState? state = null;
        if (byEntity?.World?.Side == EnumAppSide.Server && blockSel?.Position != null)
        {
            Try(self =>
            {
                if (slot?.Itemstack is { } tool && self.LockAt(blockSel.Position) is { } l) state = new ToolState { Tool = tool.Clone(), Lock = l };
            });
        }
        __state = state;
    }

    public static void LockToolPostfix(ItemSlot slot, EntityAgent byEntity, BlockSelection? blockSel, ToolState? __state)
    {
        if (__state == null) return;
        Try(self =>
        {
            if ((byEntity as EntityPlayer)?.Player is not IServerPlayer player || self.LockAt(blockSel!.Position) is not { } now) return;
            string? how = now.Uid != __state.Lock.Uid ? AuditActions.LockPasted
                : slot?.Itemstack is { } tool && Attr(tool, "lockUID") != Attr(__state.Tool, "lockUID") ? AuditActions.LockCopied : null;
            if (how == null) return;
            self.log.Record(self.LockRow(AuditActions.ThieveryLockTool, player, blockSel.Position, now, __state.Tool).WithData(AuditActions.HowKey, how));
        });
    }

    #endregion

    #region Pickpocketing

    public static void AttemptPrefix(out object? __state)
    {
        __state = null;
        if (!On) return;
        __state = new OuterAttempt(attempt, drops);
        attempt = new Attempt();
        drops = new List<ItemStack>();
    }

    /// <summary>The victim's bags, which is all Thievery steals from.</summary>
    private static IInventory? Bags(Entity? victim) => (victim as EntityPlayer)?.Player?.InventoryManager?.GetOwnInventory("backpack");

    /// <summary>The roll succeeded: what the victim has before something is taken. (The stack Thievery hands on is empty by the time the thief has it.)</summary>
    public static void StealPrefix(EntityAgent __1) => Try(_ =>
    {
        if (attempt is not { } a) return;
        a.Tried = true;
        a.Before = Snapshot(Bags(__1));
    });

    /// <summary>A finalizer, as Thievery throws when there was nothing to steal.</summary>
    public static void AttemptFinalizer(EntityAgent __0, EntityAgent __1, object? __state)
    {
        if (__state is not OuterAttempt outer) return;
        var a = attempt;
        var fell = drops ?? new List<ItemStack>();
        attempt = outer.Attempt;
        drops = outer.Drops;
        Try(self =>
        {
            if (a == null || __0 is not EntityPlayer { Player: { } thief } || __1 is not EntityPlayer { Player: { } } victim) return;
            var row = PlayerEntity.About(AuditRecord.Create(AuditActions.ThieveryPickpocket).By(thief).At(victim).WithTarget(victim.Player.PlayerName),
                victim.PlayerUID, victim.Code?.ToString());
            var bags = Bags(victim);
            for (int i = 0; a.Before != null && bags != null && i < Math.Min(bags.Count, a.Before.Length); i++)
            {
                int gone = Missing(a.Before[i], bags[i]?.Itemstack);
                if (gone <= 0) continue;
                // What the thief had no room for lies at their feet
                int dropped = Math.Min(gone, fell.Where(s => s.Collectible == a.Before[i]!.Collectible).Sum(s => s.StackSize));
                row.Stack(AuditStackRole.Taken, a.Before[i], gone - dropped).Stack(AuditStackRole.Contents, a.Before[i], dropped);
            }
            if (row.Stacks.Count > 0)
            {
                self.log.Record(row.Qty(row.Stacks.Sum(s => s.Quantity)));
                return;
            }
            row.Action = AuditActions.ThieveryPickpocketFail;
            if (a.Tried) row.WithData("reason", "nothing to steal");
            if (self.IsNewAttempt(thief.PlayerUID, victim.PlayerUID)) self.log.Record(row);
        });
    }

    private bool IsNewAttempt(string thief, string victim)
    {
        long now = Environment.TickCount64;
        foreach (var old in failedPickpockets.Where(f => now - f.Value >= SameAttemptMs).Select(f => f.Key).ToList()) failedPickpockets.Remove(old);
        return failedPickpockets.TryAdd((thief, victim), now);
    }

    #endregion

    #region Blasts

    /// <summary>A reinforced block about to take a blast, or null when there is nothing in it to lose.</summary>
    internal static Guarded? Guard(BlockPos pos)
    {
        Guarded? guarded = null;
        Try(self =>
        {
            if (self.ReinforcementAt(pos) is not { } strength) return;
            var slots = Snapshot(self.InventoryAt(pos));
            var l = self.LockAt(pos);
            if (l?.Exists != true && slots.All(s => s == null)) return;
            var block = self.sapi.World.BlockAccessor.GetBlock(pos);
            guarded = new Guarded(pos.Copy(), block.Id, block.Code?.ToString(), self.blocks.BlockStack(pos), slots, l, strength);
        });
        return guarded;
    }

    /// <summary>A row for each of the blocks that is still there after the blast, but not with all it had.</summary>
    internal static void RecordLosses(List<Guarded> all, string? uid, string? name)
    {
        foreach (var g in all)
        {
            Try(self =>
            {
                if (self.sapi.World.BlockAccessor.GetBlock(g.Pos).Id != g.BlockId) return;
                var row = AuditRecord.Create(AuditActions.ThieveryBlast).By(uid, name).At(g.Pos).WithTarget(g.Code).Stack(AuditStackRole.Container, g.Icon, 1);
                var now = self.InventoryAt(g.Pos);
                int items = 0;
                for (int i = 0; now != null && i < Math.Min(now.Count, g.Slots.Length); i++)
                {
                    int gone = Missing(g.Slots[i], now[i]?.Itemstack);
                    if (gone <= 0) continue;
                    row.Stack(AuditStackRole.Consumed, g.Slots[i], gone);
                    items += gone;
                }
                bool unlocked = g.Lock?.Exists == true && self.LockAt(g.Pos)?.Exists != true;
                if (unlocked) row.WithData("lock lost", string.IsNullOrEmpty(g.Lock!.Type) ? "yes" : g.Lock.Type);
                if (items == 0 && !unlocked) return;
                AddOwner(row, g.Lock, g.Reinforced);
                self.log.Record(row.Qty(items));
            });
        }
    }

    public static void BreachPrefix(BlockEntity __instance, out object? __state)
    {
        Breach? breach = null;
        Try(self =>
        {
            if (!self.config.CaptureExplosions || __instance.Api?.Side != EnumAppSide.Server) return;
            var at = __instance.Pos;
            float radius = Get<float>(__instance, "scanRadius");
            breach = new Breach(at.Copy(), __instance.Block is { Id: > 0 } block ? new ItemStack(block) : null, Get<string>(__instance, "ignitedByPlayerUid"), radius, new(), new());
            // The blocks Thievery is about to go over
            int r = (int)Math.Ceiling(radius);
            var reinforcement = self.sapi.ModLoader.GetModSystem<ModSystemBlockReinforcement>();
            for (int x = -r; x <= r; x++)
            {
                for (int y = -r; y <= r; y++)
                {
                    for (int z = -r; z <= r; z++)
                    {
                        var pos = at.AddCopy(x, y, z);
                        if (at.DistanceTo(pos) > radius || CaptureReinforcement.Read(reinforcement, pos) is not { } strength) continue;
                        breach.Strengths[pos] = strength.Value;
                        if (Guard(pos) is { } guarded) breach.Guarded.Add(guarded);
                    }
                }
            }
        });
        __state = breach;
    }

    public static void BreachFinalizer(object? __state)
    {
        if (__state is not Breach b) return;
        Try(self =>
        {
            string? uid = string.IsNullOrEmpty(b.Uid) ? null : b.Uid;
            string? name = uid == null ? null : self.sapi.World.PlayerByUid(uid)?.PlayerName ?? self.sapi.PlayerData.GetPlayerDataByUid(uid)?.LastKnownPlayername;
            RecordLosses(b.Guarded, uid, name);
            var row = AuditRecord.Create(AuditActions.Explosion).By(uid, name).At(b.Pos).WithTarget(b.Charge?.Collectible?.Code?.ToString())
                .Stack(AuditStackRole.Container, b.Charge).WithData("radius", b.Radius.ToString("0.#", CultureInfo.InvariantCulture));
            // It breaks no blocks, only their reinforcement
            int weakened = 0, gone = 0;
            foreach (var (pos, before) in b.Strengths)
            {
                int now = self.ReinforcementAt(pos)?.Value ?? 0;
                if (now <= 0) gone++;
                else if (now < before) weakened++;
            }
            if (weakened > 0) row.WithData("reinforcement weakened", weakened);
            if (gone > 0) row.WithData("reinforcement gone", gone);
            self.log.Record(row);
        });
    }

    #endregion

    #region Vanilla's records

    /// <summary>
    /// With a lockpick, key or lock tool in hand, Thievery says the block handled the click, before the block sees it:
    /// vanilla then reports it as used, and a chest would count as opened. Nothing in vanilla returns this pair.
    /// </summary>
    public static void ClickPostfix(IWorldAccessor world, IPlayer byPlayer, ref EnumHandling handling, bool __result)
    {
        if (world?.Side != EnumAppSide.Server) return;
        CaptureBlocks.ClickTakenFrom = __result && handling == EnumHandling.PreventSubsequent ? byPlayer?.PlayerUID : null;
    }

    /// <summary>A key mold about to be clicked: how full it is, and what was cast in it.</summary>
    public sealed class MoldState
    {
        internal int Fill;
        internal ItemStack[]? Cast;
    }

    public static void MoldPrefix(BlockEntityToolMold __instance, out MoldState? __state)
    {
        MoldState? state = null;
        if (__instance.Api?.Side == EnumAppSide.Server && __instance.Block?.GetType().Name == "BlockKeyMold")
        {
            Try(_ => state = new MoldState
            {
                Fill = __instance.FillLevel,
                Cast = __instance.FillLevel > 0 && __instance.IsHardened ? __instance.GetStateAwareMoldedStacks() : null,
            });
        }
        __state = state;
    }

    /// <summary>
    /// Records vanilla's lines for a tool mold emptied or picked up, which Thievery's own version of the method leaves out:
    /// the interaction's frame makes the same rows of them as for any other mold.
    /// </summary>
    public static void MoldPostfix(BlockEntityToolMold __instance, IPlayer byPlayer, bool __result, MoldState? __state)
    {
        if (!__result || __state == null || byPlayer == null) return;
        Try(self =>
        {
            void Took(int count, AssetLocation? code) => self.log.Record(AuditRecord.Create(AuditActions.VanillaAudit).By(byPlayer).At(__instance.Pos)
                .WithText($"{byPlayer.PlayerName} Took {count}x{code} from Tool mold at {__instance.Pos}."));
            if (__state.Fill > 0)
            {
                foreach (var s in __state.Cast ?? Array.Empty<ItemStack>()) Took(s.StackSize, s.Collectible?.Code);
            }
            else if (self.sapi.World.BlockAccessor.GetBlock(__instance.Pos).Id == 0)
            {
                Took(1, new AssetLocation(ModId, "keymold-burned-key-north"));
            }
        });
    }

    #endregion

    public void Dispose()
    {
        sapi.Event.OnEntitySpawn -= OnEntitySpawn;
        foreach (var pos in awaitingReward.Keys.ToList()) FlushAwaiting(pos);
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

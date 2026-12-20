using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Blocks that fall: cave-ins (unstable rock collapsing) and loose blocks such as sand and gravel. The game turns the block
/// into a falling block entity, removes it and sets it down where the entity lands, all without block events. Each
/// falling block gives one <see cref="AuditActions.BlockFall"/> row where it ended, with where it fell from: it landed as
/// a block (Placed), or on something it can't replace and broke into items (Dropped). One that never landed (it fell
/// onto a pile that took it in, or its chunk was unloaded) is recorded where it was last, as gone (Broken).
/// <c>via</c> is <c>cave-in</c> or <c>falling</c>.
/// <para>
/// The rows are attributed to the player who set the fall off: while a player breaks or places a block, uses an item
/// or block, starts an explosion or a fire that burns a block away, falls that start are theirs. A cave-in runs in
/// steps (layer after layer, a few hundred ms apart) and sand falls on the next tick, so the cause is remembered for
/// the blocks a fall is about to take (<see cref="pending"/>) and for each falling block, which passes it on to the
/// blocks its removal and landing set off. Falls nobody set off show as the server's.
/// </para>
/// </summary>
internal sealed class CaptureFalling : IDisposable
{
    internal static CaptureFalling? Instance;

    /// <summary>How long a cause is kept for a block that is about to fall.</summary>
    private const long PendingMs = 30_000;
    private const int MaxPending = 8192;

    public const string CaveIn = "cave-in";
    public const string Falling = "falling";

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;

    public sealed class Cause
    {
        public string Uid = "";
        public string? Name;
    }

    private sealed class FallInfo
    {
        public BlockPos From = null!;
        public int OriginalId;
        public string Kind = Falling;
        public Cause? Cause;
        /// <summary>The block as it was before it fell: its stack, and a pile's contents and block entity data.</summary>
        public AuditRecord? Original;
        public EntityBlockFalling Entity = null!;
        public long LeftMs;
    }

    /// <summary>A falling block that hasn't landed after this long is recorded as it is.</summary>
    private const long LostMs = 120_000;
    /// <summary>The blocks that left their spot and haven't ended their fall.</summary>
    private readonly HashSet<FallInfo> airborne = new();
    private readonly long tickListener;

    /// <summary>Who set off what is happening on this thread right now.</summary>
    [ThreadStatic] private static Cause? ambient;

    /// <summary>Blocks about to fall (a later cave-in layer, sand falling next tick) and who set them off.</summary>
    private readonly Dictionary<(int X, int Y, int Z, int Dim), (Cause Cause, long Ms)> pending = new();
    private readonly ConditionalWeakTable<EntityBlockFalling, FallInfo> falls = new();

    public CaptureFalling(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;
        tickListener = sapi.Event.RegisterGameTickListener(_ => Sweep(false), 5000);

        var fb = typeof(EntityBlockFalling);
        Patch(harmony, AccessTools.Constructor(fb, new[] { typeof(Block), typeof(BlockEntity), typeof(BlockPos), typeof(AssetLocation),
                typeof(float), typeof(bool), typeof(float) }), null, nameof(CreatedPostfix), null, "falling blocks");
        var init = AccessTools.Method(fb, nameof(EntityBlockFalling.Initialize));
        var update = AccessTools.Method(fb, "UpdateBlock");
        Patch(harmony, init, null, nameof(InitializePostfix), null, "falling blocks leaving");
        Patch(harmony, update, nameof(UpdatePrefix), nameof(UpdatePostfix), nameof(UpdateFinalizer), "falling blocks landing");
        Patch(harmony, AccessTools.Method(fb, "DropItems"), null, nameof(DropPostfix), null, "falling blocks breaking into items");
        // Recorded here, not as a player's direct edit when a fall starts inside their item use or interaction
        foreach (var m in new[] { init, update })
        {
            if (m == null) continue;
            try
            {
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(CaptureDirectEdits), nameof(CaptureDirectEdits.SuppressPrefix)),
                    finalizer: new HarmonyMethod(typeof(CaptureDirectEdits), nameof(CaptureDirectEdits.SuppressFinalizer)));
            }
            catch (Exception e) { sapi.Logger.Debug("[auditmanager] falling block suppress patch failed: {0}", e.Message); }
        }

        // Where a fall starts later than its cause: the blocks a cave-in takes and the sand that falls next tick
        var rock = typeof(BlockBehaviorUnstableRock);
        Patch(harmony, AccessTools.Method(rock, "getNearestUnstableBlocks"), null, nameof(CollapsePostfix), null, "cave-ins");
        Patch(harmony, AccessTools.Method(rock, "collapseLayer"), nameof(LayerPrefix), null, nameof(CauseFinalizer), "cave-in layers");
        Patch(harmony, AccessTools.Method(typeof(BlockBehaviorUnstableFalling), "TryFalling"), nameof(TryFallingPrefix), null, null, "sand and gravel falling");

        // Causes
        Type? sysBlocks = AccessTools.TypeByName("Vintagestory.Server.ServerSystemBlockSimulation");
        Patch(harmony, sysBlocks == null ? null : AccessTools.Method(sysBlocks, "HandleBlockPlaceOrBreak"),
            nameof(PlaceOrBreakPrefix), null, nameof(CauseFinalizer), "falls set off by mining and building");
        Patch(harmony, AccessTools.Method(typeof(BlockAccessorBase), nameof(BlockAccessorBase.BreakBlock)),
            nameof(BreakPrefix), null, nameof(CauseFinalizer), "falls set off by tool breaks");
        Type? server = AccessTools.TypeByName("Vintagestory.Server.ServerMain");
        Patch(harmony, server == null ? null : AccessTools.Method(server, "CreateExplosion"),
            nameof(ExplosionPrefix), null, nameof(CauseFinalizer), "falls set off by explosions");
        Patch(harmony, AccessTools.Method(typeof(BEBehaviorBurning), nameof(BEBehaviorBurning.KillFire)),
            nameof(BurnPrefix), null, nameof(CauseFinalizer), "falls set off by fire");
    }

    private void Patch(Harmony harmony, MethodBase? target, string? prefix, string? postfix, string? finalizer, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureFalling), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureFalling), postfix),
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(CaptureFalling), finalizer));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch for {0}; it won't be audited: {1}", what, e.Message);
        }
    }

    private bool Enabled => config.CaptureBlocks;

    private void Fail(string what, Exception e) => sapi.Logger.Debug("[auditmanager] {0} capture failed: {1}", what, e.Message);

    private static string PosText(BlockPos pos) => $"{pos.X},{pos.Y},{pos.Z},{pos.dimension}";

    #region Causes

    private Cause? CauseOf(IPlayer? player) => player is IServerPlayer sp ? new Cause { Uid = sp.PlayerUID, Name = sp.PlayerName } : null;

    private Cause? CauseOf(string? uid)
    {
        if (string.IsNullOrEmpty(uid)) return null;
        return new Cause { Uid = uid, Name = sapi.World.PlayerByUid(uid)?.PlayerName ?? sapi.PlayerData.GetPlayerDataByUid(uid)?.LastKnownPlayername };
    }

    /// <summary>Who set off what runs now: the innermost cause, else the player whose item use or interaction is running.</summary>
    private Cause? Current() => ambient ?? CauseOf(CaptureDirectEdits.ScopePlayer);

    /// <summary>Makes <paramref name="cause"/> the ambient cause; the finalizer puts the one before back.</summary>
    private static void Enter(Cause? cause, out (bool Set, Cause? Before) state)
    {
        state = (false, null);
        if (cause == null) return;
        state = (true, ambient);
        ambient = cause;
    }

    public static void CauseFinalizer((bool Set, Cause? Before) __state)
    {
        if (__state.Set) ambient = __state.Before;
    }

    public static void PlaceOrBreakPrefix(object client, out (bool, Cause?) __state)
    {
        __state = default;
        if (Instance is not { } self || !self.Enabled) return;
        try { Enter(self.CauseOf(ConnectedClients.PlayerOf(client)), out __state); }
        catch (Exception e) { self.Fail("fall cause", e); }
    }

    public static void BreakPrefix(IPlayer byPlayer, out (bool, Cause?) __state)
    {
        __state = default;
        if (Instance is not { } self || !self.Enabled || byPlayer is not IServerPlayer) return;
        Enter(self.CauseOf(byPlayer), out __state);
    }

    public static void ExplosionPrefix(string ignitedByPlayerUid, out (bool, Cause?) __state)
    {
        __state = default;
        if (Instance is not { } self || !self.Enabled) return;
        Enter(self.CauseOf(ignitedByPlayerUid), out __state);
    }

    public static void BurnPrefix(BEBehaviorBurning __instance, string ___startedByPlayerUid, out (bool, Cause?) __state)
    {
        __state = default;
        if (Instance is not { } self || !self.Enabled || __instance?.Api?.Side != EnumAppSide.Server) return;
        Enter(self.CauseOf(___startedByPlayerUid), out __state);
    }

    private void Remember(BlockPos pos, Cause cause)
    {
        long now = Environment.TickCount64;
        if (pending.Count >= MaxPending / 2)
        {
            foreach (var k in pending.Where(kv => now - kv.Value.Ms > PendingMs).Select(kv => kv.Key).ToList()) pending.Remove(k);
            if (pending.Count >= MaxPending) pending.Clear();
        }
        pending[(pos.X, pos.Y, pos.Z, pos.dimension)] = (cause, now);
    }

    private Cause? Remembered(BlockPos pos)
        => pending.TryGetValue((pos.X, pos.Y, pos.Z, pos.dimension), out var p) && Environment.TickCount64 - p.Ms <= PendingMs ? p.Cause : null;

    /// <summary>A cave-in picked the blocks it takes: they fall layer by layer, the later layers after their cause is gone.</summary>
    public static void CollapsePostfix(List<BlockPos> __result)
    {
        if (__result == null || Instance is not { } self || !self.Enabled || self.Current() is not { } cause) return;
        foreach (var pos in __result) self.Remember(pos, cause);
    }

    /// <summary>A later cave-in layer: its cause (and so the cave-ins it sets off in turn) is the first one's.</summary>
    public static void LayerPrefix(IOrderedEnumerable<BlockPos> yorderedPositions, out (bool, Cause?) __state)
    {
        __state = default;
        if (Instance is not { } self || !self.Enabled || ambient != null || yorderedPositions == null) return;
        try
        {
            var first = yorderedPositions.FirstOrDefault();
            if (first != null) Enter(self.Remembered(first), out __state);
        }
        catch (Exception e) { self.Fail("cave-in", e); }
    }

    /// <summary>Sand or gravel that will fall on the next tick.</summary>
    public static void TryFallingPrefix(IWorldAccessor world, BlockPos pos)
    {
        if (world?.Side != EnumAppSide.Server || pos == null || Instance is not { } self || !self.Enabled || self.Current() is not { } cause) return;
        self.Remember(pos.Copy(), cause);
    }

    #endregion

    #region Falling blocks

    /// <summary>A falling block is made: the block is still in place, so this is when what it is gets read.</summary>
    public static void CreatedPostfix(EntityBlockFalling __instance, BlockPos initialPos)
    {
        if (Instance is not { } self || !self.Enabled || __instance == null || initialPos == null) return;
        try
        {
            var ba = self.sapi.World.BlockAccessor;
            BlockPos pos = initialPos.Copy();
            Block original = ba.GetBlock(pos);
            var info = new FallInfo
            {
                Entity = __instance,
                From = pos,
                OriginalId = original.Id,
                Kind = original.HasBehavior<BlockBehaviorUnstableRock>() ? CaveIn : Falling,
                Cause = self.Current() ?? self.Remembered(pos),
            };
            if (original.Id != 0)
            {
                info.Original = self.blocks.BuildBreakRecord(null, pos);
            }
            self.falls.AddOrUpdate(__instance, info);
        }
        catch (Exception e) { self.Fail("falling block", e); }
    }

    /// <summary>The block was removed (on spawn), or a coal pile only lost some of its coal and stayed.</summary>
    private void NoteLeft(FallInfo info)
    {
        if (info.LeftMs != 0 || info.Original == null) return;
        if (sapi.World.BlockAccessor.GetBlock(info.From).Id == info.OriginalId) return;
        info.LeftMs = Environment.TickCount64;
        airborne.Add(info);
    }

    /// <summary>The fall's row, without the stacks that say how it ended.</summary>
    private static AuditRecord Fall(FallInfo info, BlockPos end, string? code)
    {
        var record = AuditRecord.Create(AuditActions.BlockFall).At(end).WithTarget(code).Qty(1)
            .WithData("via", info.Kind)
            .WithData("from", PosText(info.From));
        if (info.Cause != null) record.By(info.Cause.Uid, info.Cause.Name);
        if (info.Original?.Data?.GetValueOrDefault("blockentity") is { } be) record.WithData("blockentity", be);
        // Kept for a later rollback
        if (info.Original?.Extra != null) record.WithExtra(info.Original.Extra);
        return record;
    }

    private static void AddContents(AuditRecord record, FallInfo info)
    {
        if (info.Original == null) return;
        foreach (var s in info.Original.Stacks)
        {
            if (s.Role == AuditStackRole.Contents) record.Stack(s);
        }
    }

    /// <summary>The fall ended with this row.</summary>
    private void End(FallInfo info, AuditRecord record)
    {
        airborne.Remove(info);
        log.Record(record);
    }

    /// <summary>Records the blocks whose falling entity is gone, or that have been falling for too long (or all), without a landing.</summary>
    private void Sweep(bool all)
    {
        if (airborne.Count == 0) return;
        long now = Environment.TickCount64;
        foreach (var info in airborne.Where(i => all || !i.Entity.Alive || now - i.LeftMs > LostMs).ToList())
        {
            try
            {
                BlockPos end = info.Entity.Pos.AsBlockPos;
                var record = Fall(info, end, info.Original!.Target);
                foreach (var s in info.Original.Stacks) record.Stack(s);
                // What took it in: a pile of the same, snow
                if (!info.Entity.Alive && sapi.World.BlockAccessor.GetBlock(end) is { Id: > 0 } onto) record.WithData("onto", onto.Code?.ToString());
                End(info, record);
            }
            catch (Exception e)
            {
                airborne.Remove(info);
                Fail("falling block", e);
            }
        }
    }

    public static void InitializePostfix(EntityBlockFalling __instance)
    {
        if (Instance is not { } self || __instance?.World?.Side != EnumAppSide.Server || !self.falls.TryGetValue(__instance, out var info)) return;
        try { self.NoteLeft(info); }
        catch (Exception e) { self.Fail("falling block", e); }
    }

    public sealed class UpdateState
    {
        public (bool, Cause?) Cause;
        public int OldId = -1;
    }

    /// <summary>
    /// The block leaving (remove) or landing. Both update the neighbours, which may set off more falls: those are this
    /// fall's cause's too.
    /// </summary>
    public static void UpdatePrefix(EntityBlockFalling __instance, bool remove, BlockPos pos, out UpdateState? __state)
    {
        __state = null;
        if (Instance is not { } self || __instance?.World?.Side != EnumAppSide.Server || !self.falls.TryGetValue(__instance, out var info)) return;
        __state = new UpdateState();
        Enter(info.Cause, out __state.Cause);
        if (!remove && pos != null) __state.OldId = self.sapi.World.BlockAccessor.GetBlock(pos).Id;
    }

    public static void UpdatePostfix(EntityBlockFalling __instance, bool remove, BlockPos pos, UpdateState? __state)
    {
        if (__state == null || Instance is not { } self || !self.falls.TryGetValue(__instance, out var info)) return;
        try
        {
            self.NoteLeft(info);
            if (remove || pos == null) return;
            var world = self.sapi.World;
            Block now = world.BlockAccessor.GetBlock(pos);
            if (now.Id == 0 || now.Id == __state.OldId) return;
            ItemStack placed;
            try { placed = now.OnPickBlock(world, pos) ?? new ItemStack(now); } catch { placed = new ItemStack(now); }
            var record = Fall(info, pos, now.Code?.ToString()).Stack(AuditStackRole.Placed, placed);
            AddContents(record, info);
            if (__state.OldId > 0 && world.GetBlock(__state.OldId)?.Code is { } old) record.WithData("replaced", old.ToString());
            self.End(info, record);
        }
        catch (Exception e) { self.Fail("falling block landing", e); }
    }

    public static void UpdateFinalizer(UpdateState? __state)
    {
        if (__state != null) CauseFinalizer(__state.Cause);
    }

    /// <summary>It landed on something it can't replace and broke into its drops (and a container's contents).</summary>
    public static void DropPostfix(EntityBlockFalling __instance, BlockPos pos, ItemStack[] ___drops)
    {
        if (Instance is not { } self || __instance?.World?.Side != EnumAppSide.Server || pos == null || !self.falls.TryGetValue(__instance, out var info)) return;
        try
        {
            self.NoteLeft(info);
            var record = Fall(info, pos, __instance.Block?.Code?.ToString());
            foreach (var stack in ___drops ?? Array.Empty<ItemStack>())
            {
                if (stack == null) continue;
                record.Stack(AuditStackRole.Dropped, stack);
            }
            // (its contents drop too: the game empties the block entity it took along)
            AddContents(record, info);
            self.End(info, record);
        }
        catch (Exception e) { self.Fail("falling block drops", e); }
    }

    #endregion

    public void Dispose()
    {
        Sweep(true);
        sapi.Event.UnregisterGameTickListener(tickListener);
        if (Instance == this) Instance = null;
    }
}

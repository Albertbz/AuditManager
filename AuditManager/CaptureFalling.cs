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
/// <para>
/// Stratum (a server fork) has its own falling block system: falls wait in a queue, those with no player near are worked out
/// without a falling entity, and stuck entities are settled in place. Its methods are found by name
/// (<see cref="PatchStratum"/>); without it, none of that applies.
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

    internal sealed class FallInfo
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
    /// <summary>Block updates the server has queued for its next tick, who set them off and how many are queued there.</summary>
    private readonly Dictionary<(int X, int Y, int Z, int Dim), (Cause Cause, long Ms, int Count)> updates = new();
    /// <summary>Stratum: blocks waiting in its queue to fall, for as long as that takes.</summary>
    private readonly Dictionary<(int X, int Y, int Z, int Dim), (Cause Cause, long Ms)> requested = new();
    /// <summary>Inside a cave-in layer: the checks it puts off are its cause's too.</summary>
    [ThreadStatic] private static int layers;
    private static readonly FieldInfo? DropsField = AccessTools.Field(typeof(EntityBlockFalling), "drops");

    public CaptureFalling(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;
        tickListener = sapi.Event.RegisterGameTickListener(_ => { Sweep(false); Forget(); }, 5000);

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
        Patch(harmony, AccessTools.Method(rock, "collapseLayer"), nameof(LayerPrefix), null, nameof(LayerFinalizer), "cave-in layers");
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

        // A block leaving or landing updates its neighbours a tick later
        Type? map = AccessTools.TypeByName("Vintagestory.Server.ServerWorldMap");
        Patch(harmony, map == null ? null : AccessTools.Method(map, "TriggerNeighbourBlockUpdate", new[] { typeof(BlockPos) }),
            nameof(QueueUpdatePrefix), null, null, "falls set off by other falls");
        Patch(harmony, server == null ? null : AccessTools.Method(server, "TriggerNeighbourBlocksUpdate", new[] { typeof(BlockPos) }),
            nameof(RunUpdatePrefix), null, nameof(CauseFinalizer), "falls set off by other falls");

        PatchStratum(harmony);
    }

    /// <summary>Stratum's falling block system, when the server has it.</summary>
    private void PatchStratum(Harmony harmony)
    {
        Type? system = AccessTools.TypeByName("Vintagestory.GameContent.ModSystemFallingBlocks");
        if (system == null) return;
        isWaiting = AccessTools.Method(system, "IsPositionActiveOrPending", new[] { typeof(BlockPos) });
        stratumInstance = AccessTools.Property(system, "Instance");
        Type? events = AccessTools.TypeByName("Vintagestory.Server.ServerEventAPI");
        Patch(harmony, events == null ? null : AccessTools.Method(events, "RegisterCallback", new[] { typeof(Action<float>), typeof(int) }),
            nameof(CallbackPrefix), null, null, "Stratum's cave-in chains");
        Patch(harmony, Declared(system, "RequestSpawn", "initialPos"), nameof(RequestPrefix), null, null, "Stratum's queued falls");
        Patch(harmony, Declared(system, "SimulateInstantFall", "block", "startPos", "drops", "doRemoveBlock"),
            nameof(InstantPrefix), null, nameof(InstantFinalizer), "Stratum's instant falls");
        Patch(harmony, Declared(system, "SpawnDrops", "pos", "drops"), nameof(InstantDropsPrefix), null, null, "Stratum's instant falls breaking into items");
    }

    private static MethodInfo? Declared(Type type, string name, params string[] parameters)
        => AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == name && parameters.All(n => m.GetParameters().Any(p => p.Name == n)));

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

    private static (int, int, int, int) Key(BlockPos pos) => (pos.X, pos.Y, pos.Z, pos.dimension);

    /// <summary>A block changed, and the server will update its neighbours later: what that sets off is still this cause's.</summary>
    public static void QueueUpdatePrefix(BlockPos pos)
    {
        if (pos == null) return;
        if (instant is { } fall) fall.Updated(pos);
        if (Instance is not { } self || !self.Enabled || self.Current() is not { } cause || self.updates.Count >= MaxPending) return;
        var key = Key(pos);
        self.updates[key] = (cause, Environment.TickCount64, self.updates.TryGetValue(key, out var queued) ? queued.Count + 1 : 1);
    }

    public static void RunUpdatePrefix(BlockPos pos, out (bool, Cause?) __state)
    {
        __state = default;
        // (one called directly, not from the queue, runs inside its cause)
        if (Instance is not { } self || self.updates.Count == 0 || pos == null || self.Current() != null) return;
        var key = Key(pos);
        if (!self.updates.TryGetValue(key, out var queued)) return;
        if (queued.Count > 1) self.updates[key] = (queued.Cause, queued.Ms, queued.Count - 1);
        else self.updates.Remove(key);
        Enter(queued.Cause, out __state);
    }

    /// <summary>Drops the causes of updates that never ran and of queued falls that were called off.</summary>
    private void Forget()
    {
        long now = Environment.TickCount64;
        foreach (var k in updates.Where(kv => now - kv.Value.Ms > PendingMs).Select(kv => kv.Key).ToList()) updates.Remove(k);
        if (requested.Count == 0) return;
        try
        {
            object? system = stratumInstance?.GetValue(null);
            foreach (var k in requested.Where(kv => now - kv.Value.Ms > PendingMs).Select(kv => kv.Key).ToList())
            {
                if (system == null || isWaiting?.Invoke(system, new object[] { new BlockPos(k.X, k.Y, k.Z, k.Dim) }) is not true) requested.Remove(k);
            }
        }
        catch (Exception e)
        {
            requested.Clear();
            Fail("queued falls", e);
        }
    }

    private void Remember(BlockPos pos, Cause cause)
    {
        long now = Environment.TickCount64;
        if (pending.Count >= MaxPending / 2)
        {
            foreach (var k in pending.Where(kv => now - kv.Value.Ms > PendingMs).Select(kv => kv.Key).ToList()) pending.Remove(k);
            if (pending.Count >= MaxPending) pending.Clear();
        }
        pending[Key(pos)] = (cause, now);
    }

    private Cause? Remembered(BlockPos pos)
        => pending.TryGetValue(Key(pos), out var p) && Environment.TickCount64 - p.Ms <= PendingMs ? p.Cause : null;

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
        layers++;
        if (Instance is not { } self || !self.Enabled || ambient != null || yorderedPositions == null) return;
        try
        {
            var first = yorderedPositions.FirstOrDefault();
            if (first != null) Enter(self.Remembered(first), out __state);
        }
        catch (Exception e) { self.Fail("cave-in", e); }
    }

    public static void LayerFinalizer((bool Set, Cause? Before) __state)
    {
        if (layers > 0) layers--;
        CauseFinalizer(__state);
    }

    /// <summary>Stratum checks around a cave-in a moment later, instead of at once: what those checks bring down is its cause's.</summary>
    public static void CallbackPrefix(ref Action<float> __0)
    {
        if (layers == 0 || __0 == null || Instance is not { } self || !self.Enabled || self.Current() is not { } cause) return;
        var run = __0;
        __0 = dt =>
        {
            Enter(cause, out var state);
            try { run(dt); }
            finally { CauseFinalizer(state); }
        };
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
                Cause = self.TakeRequested(pos) ?? self.Current() ?? self.Remembered(pos),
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

    /// <summary>It is a block again, at <paramref name="pos"/>.</summary>
    private void Landed(FallInfo info, BlockPos pos, int oldId)
    {
        var world = sapi.World;
        Block now = world.BlockAccessor.GetBlock(pos);
        ItemStack placed;
        try { placed = now.OnPickBlock(world, pos) ?? new ItemStack(now); } catch { placed = new ItemStack(now); }
        var record = Fall(info, pos, now.Code?.ToString()).Stack(AuditStackRole.Placed, placed);
        AddContents(record, info);
        if (oldId > 0 && world.GetBlock(oldId)?.Code is { } old) record.WithData("replaced", old.ToString());
        End(info, record);
    }

    /// <summary>It broke into its drops (and a container's contents: the game empties the block entity it took along).</summary>
    private void Broke(FallInfo info, BlockPos pos, string? code, ItemStack[]? drops)
    {
        var record = Fall(info, pos, code);
        foreach (var stack in drops ?? Array.Empty<ItemStack>())
        {
            if (stack != null) record.Stack(AuditStackRole.Dropped, stack);
        }
        AddContents(record, info);
        End(info, record);
    }

    /// <summary>It is gone without landing: what took it in (a pile of the same, snow) is at <paramref name="end"/>.</summary>
    private void TakenIn(FallInfo info, BlockPos end, bool ended)
    {
        var record = Fall(info, end, info.Original!.Target);
        foreach (var s in info.Original.Stacks) record.Stack(s);
        if (ended && sapi.World.BlockAccessor.GetBlock(end) is { Id: > 0 } onto) record.WithData("onto", onto.Code?.ToString());
        End(info, record);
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
                TakenIn(info, info.Entity.Pos.AsBlockPos, !info.Entity.Alive);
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
            Block now = self.sapi.World.BlockAccessor.GetBlock(pos);
            if (now.Id == 0 || now.Id == __state.OldId) return;
            self.Landed(info, pos, __state.OldId);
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
            self.Broke(info, pos, __instance.Block?.Code?.ToString(), ___drops);
        }
        catch (Exception e) { self.Fail("falling block drops", e); }
    }

    #endregion

    #region Stratum

    private MethodInfo? isWaiting;
    private PropertyInfo? stratumInstance;

    /// <summary>A fall Stratum works out at once: one without a falling entity, or an entity it settles where it is.</summary>
    public sealed class InstantFall
    {
        internal FallInfo Info = null!;
        internal bool Settles;
        internal int BlockId;
        internal BlockPos Start = null!;
        /// <summary>Where it should end going straight down, and what was there.</summary>
        internal BlockPos Spot = null!;
        internal int SpotId;
        internal BlockPos? Placed;
        internal BlockPos? Dropped;
        internal ItemStack[]? Drops;
        internal InstantFall? Outer;
        internal (bool, Cause?) Cause;

        /// <summary>Called for each block update during the fall: the one where the block now is, is its landing.</summary>
        internal void Updated(BlockPos pos)
        {
            if (Placed != null || pos.X != Start.X || pos.Z != Start.Z || pos.dimension != Start.dimension) return;
            if (Instance?.sapi.World.BlockAccessor.GetBlock(pos).Id == BlockId) Placed = pos.Copy();
        }
    }

    [ThreadStatic] private static InstantFall? instant;

    private Cause? TakeRequested(BlockPos pos) => requested.Remove(Key(pos), out var r) ? r.Cause : null;

    /// <summary>A block was put in the queue. It may wait there for minutes in a big collapse, so its cause is kept until it falls.</summary>
    public static void RequestPrefix(BlockPos initialPos)
    {
        if (Instance is not { } self || !self.Enabled || initialPos == null) return;
        try
        {
            if ((self.Current() ?? self.Remembered(initialPos)) is { } cause) self.requested[Key(initialPos)] = (cause, Environment.TickCount64);
            else self.requested.Remove(Key(initialPos));
        }
        catch (Exception e) { self.Fail("queued fall", e); }
    }

    /// <summary>The falling entity being settled: it gave its own drops along.</summary>
    private FallInfo? SettlingAt(BlockPos start, ItemStack[]? drops)
    {
        if (drops is { Length: > 0 }) return airborne.FirstOrDefault(i => ReferenceEquals(DropsField?.GetValue(i.Entity), drops));
        return airborne.FirstOrDefault(i => i.From.Equals(start)) ?? airborne.FirstOrDefault(i => i.Entity.Pos.AsBlockPos.Equals(start));
    }

    private BlockPos SpotBelow(BlockPos start)
    {
        var ba = sapi.World.BlockAccessor;
        var pos = start.Copy();
        while (pos.Y > 0)
        {
            var below = pos.DownCopy();
            Block block = ba.GetMostSolidBlock(below);
            if (block.Replaceable < 6000 && !block.IsLiquid()) break;
            pos = below;
        }
        return pos;
    }

    public static void InstantPrefix(Block block, BlockPos startPos, ItemStack[] drops, bool doRemoveBlock, out InstantFall? __state)
    {
        __state = null;
        if (Instance is not { } self || !self.Enabled || block == null || startPos == null) return;
        try
        {
            var ba = self.sapi.World.BlockAccessor;
            var start = startPos.Copy();
            FallInfo? info;
            if (doRemoveBlock)
            {
                Block original = ba.GetBlock(start);
                if (original.Id == 0) return;
                info = new FallInfo
                {
                    From = start,
                    OriginalId = original.Id,
                    Kind = original.HasBehavior<BlockBehaviorUnstableRock>() ? CaveIn : Falling,
                    Cause = self.TakeRequested(start) ?? self.Current() ?? self.Remembered(start),
                    Original = self.blocks.BuildBreakRecord(null, start),
                };
            }
            else info = self.SettlingAt(start, drops);
            if (info == null) return;

            var spot = self.SpotBelow(start);
            var fall = new InstantFall
            {
                Info = info, Settles = !doRemoveBlock, BlockId = block.Id, Start = start, Spot = spot, SpotId = ba.GetBlock(spot).Id, Outer = instant,
            };
            Enter(info.Cause, out fall.Cause);
            instant = fall;
            __state = fall;
        }
        catch (Exception e) { self.Fail("instant fall", e); }
    }

    public static void InstantDropsPrefix(BlockPos pos, ItemStack[] drops)
    {
        if (instant is not { } fall || fall.Dropped != null || pos == null) return;
        fall.Dropped = pos.Copy();
        fall.Drops = drops;
    }

    public static void InstantFinalizer(InstantFall? __state)
    {
        if (__state is not { } fall) return;
        instant = fall.Outer;
        CauseFinalizer(fall.Cause);
        if (Instance is not { } self) return;
        try
        {
            var ba = self.sapi.World.BlockAccessor;
            if (fall.Placed is { } placed)
            {
                // (the spot it left counts as replaced only when something else was there)
                bool known = placed.Equals(fall.Spot) && !(placed.Equals(fall.Start) && !fall.Settles);
                self.Landed(fall.Info, placed, known ? fall.SpotId : 0);
            }
            else if (fall.Dropped is { } dropped) self.Broke(fall.Info, dropped, self.sapi.World.GetBlock(fall.BlockId)?.Code?.ToString(), fall.Drops);
            // A settled entity without a landing is recorded once it is gone (Sweep). Still in place: it didn't fall.
            else if (!fall.Settles && ba.GetBlock(fall.Start).Id != fall.Info.OriginalId)
            {
                var below = fall.Spot.DownCopy();
                self.TakenIn(fall.Info, ba.GetBlock(fall.Spot).Id != 0 ? fall.Spot : below, true);
            }
        }
        catch (Exception e) { self.Fail("instant fall", e); }
    }

    #endregion

    public void Dispose()
    {
        Sweep(true);
        sapi.Event.UnregisterGameTickListener(tickListener);
        if (Instance == this) Instance = null;
    }
}

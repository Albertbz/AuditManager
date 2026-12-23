using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Blocks and decor a player changes through a held item or a block interaction, where the game (or a mod) sets the
/// block directly instead of going through the place/break events: chisels, wrenches, scythes, clay forming,
/// knapping, candles, firepit building, harvesting bushes, snow scooping and any mod item that does the same.
/// <para>
/// While the server runs a player's held-item use or block interaction, a <see cref="Scope"/> names the player.
/// Every block accessor's <c>SetBlock</c>/<c>ExchangeBlock</c> and decor change inside that scope is recorded.
/// Captures that record the same change in more detail (tilling, planting, fires, spills, tool breaks) suppress it.
/// </para>
/// </summary>
internal sealed class CaptureDirectEdits : IDisposable
{
    internal static CaptureDirectEdits? Instance;

    /// <summary>Chisel edits on the same block by the same player within this window make one record.</summary>
    private const long ChiselGroupMs = 60_000;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;
    private readonly Dictionary<(string Uid, int X, int Y, int Z), long> lastChisel = new();

    public sealed class Scope
    {
        public IServerPlayer Player = null!;
        public string Via = "use";
        /// <summary>
        /// The right-clicked block on a block-use start. Toggling it in place (gates, levers: an ExchangeBlock) is a use,
        /// not an edit, so it isn't recorded here; with block-use capture on, no change to it is (the "Used block" row
        /// says what it became).
        /// </summary>
        public BlockPos? SkipPos;
        public bool SkipAll;
        public Scope? Outer;
    }

    [ThreadStatic] private static Scope? scope;
    /// <summary>The player whose held-item use or block interaction is running on this thread, if any.</summary>
    internal static IServerPlayer? ScopePlayer => scope?.Player;
    /// <summary>A more specific capture is recording the change being made.</summary>
    [ThreadStatic] private static int suppress;
    /// <summary>Inside a block change already being recorded (accessors calling each other).</summary>
    [ThreadStatic] private static int depth;

    public CaptureDirectEdits(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;

        // Scopes: held item use (start/step/stop/cancel all route through these) and block interactions
        var co = typeof(CollectibleObject);
        foreach (string name in new[] { nameof(CollectibleObject.OnHeldUseStart), nameof(CollectibleObject.OnHeldUseStep),
                     nameof(CollectibleObject.OnHeldUseStop), nameof(CollectibleObject.OnHeldUseCancel) })
        {
            Patch(harmony, AccessTools.Method(co, name), nameof(HeldPrefix), null, nameof(ScopeFinalizer), "held item use (" + name + ")");
        }
        Type? sysBlocks = AccessTools.TypeByName("Vintagestory.Server.ServerSystemBlockSimulation");
        Patch(harmony, sysBlocks == null ? null : AccessTools.Method(sysBlocks, "HandleBlockInteract"),
            nameof(InteractPrefix), null, nameof(InteractFinalizer), "block interactions");
        Patch(harmony, sysBlocks == null ? null : AccessTools.Method(sysBlocks, "callOnUsingBlock"),
            nameof(UsingBlockPrefix), null, nameof(ScopeFinalizer), "held block interactions");

        // Block changes, on every block accessor that implements them
        int patched = 0;
        // Not Assembly.GetTypes(): it throws on a dedicated server, which lacks the libraries the game's client types need
        foreach (Type t in AccessTools.GetTypesFromAssembly(typeof(BlockAccessorBase).Assembly).Where(t => typeof(BlockAccessorBase).IsAssignableFrom(t) && !t.IsAbstract))
        {
            foreach (var m in new[]
                     {
                         AccessTools.DeclaredMethod(t, nameof(IBlockAccessor.SetBlock), new[] { typeof(int), typeof(BlockPos), typeof(ItemStack) }),
                         AccessTools.DeclaredMethod(t, nameof(IBlockAccessor.SetBlock), new[] { typeof(int), typeof(BlockPos), typeof(int) }),
                         AccessTools.DeclaredMethod(t, nameof(IBlockAccessor.ExchangeBlock), new[] { typeof(int), typeof(BlockPos) }),
                     })
            {
                if (m == null || m.IsAbstract) continue;
                string prefix = m.Name == nameof(IBlockAccessor.ExchangeBlock) ? nameof(ExchangePrefix) : nameof(ChangePrefix);
                if (Patch(harmony, m, prefix, nameof(ChangePostfix), nameof(ChangeFinalizer), null)) patched++;
            }
        }
        if (patched == 0) sapi.Logger.Warning("[auditmanager] No block accessor SetBlock found; direct block changes by items won't be audited.");

        Patch(harmony, AccessTools.Method(typeof(BlockAccessorBase), nameof(BlockAccessorBase.SetDecor), new[] { typeof(Block), typeof(BlockPos), typeof(int) }),
            nameof(SetDecorPrefix), nameof(DecorPostfix), nameof(DecorFinalizer), "decor placed by items");
        Patch(harmony, AccessTools.Method(typeof(BlockAccessorBase), nameof(BlockAccessorBase.BreakDecor)),
            nameof(BreakDecorPrefix), nameof(DecorPostfix), nameof(DecorFinalizer), "decor removed by items");

        // Chisel voxel edits change only the block entity
        Patch(harmony, AccessTools.Method(typeof(BlockEntityChisel), "UpdateVoxel"), null, nameof(ChiselPostfix), null, "chisel edits");

        // Changes other captures record in more detail
        Patch(harmony, AccessTools.Method(typeof(ItemHoe), nameof(ItemHoe.DoTill)), nameof(SuppressPrefix), null, nameof(SuppressFinalizer), null);
        Patch(harmony, AccessTools.Method(typeof(BlockEntityFarmland), nameof(BlockEntityFarmland.TryPlant)), nameof(SuppressPrefix), null, nameof(SuppressFinalizer), null);
        Patch(harmony, AccessTools.Method(typeof(BlockLiquidContainerBase), "SpillContents"), nameof(SuppressPrefix), null, nameof(SuppressFinalizer), null);
        Patch(harmony, AccessTools.Method(typeof(BlockBehaviorCanIgnite), nameof(BlockBehaviorCanIgnite.OnHeldInteractStop)), nameof(SuppressPrefix), null, nameof(SuppressFinalizer), null);
        Patch(harmony, AccessTools.Method(typeof(BlockAccessorBase), nameof(BlockAccessorBase.BreakBlock)), nameof(BreakSuppressPrefix), null, nameof(SuppressFinalizer), null);
    }

    private bool Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string? finalizer, string? what)
    {
        if (target == null)
        {
            if (what != null) sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return false;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureDirectEdits), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureDirectEdits), postfix),
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(CaptureDirectEdits), finalizer));
            return true;
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch {0}: {1}", what ?? target.Name, e.Message);
            return false;
        }
    }

    private void Fail(string what, Exception e) => sapi.Logger.Debug("[auditmanager] {0} capture failed: {1}", what, e.Message);

    #region Scopes

    private static bool Enter(IServerPlayer player, string via, BlockPos? skipPos = null, bool skipAll = false)
    {
        if (scope == null)
        {
            // Outermost scope: clear anything an exception may have left behind
            suppress = 0;
            depth = 0;
        }
        scope = new Scope { Player = player, Via = via, SkipPos = skipPos, SkipAll = skipAll, Outer = scope };
        return true;
    }

    public static void HeldPrefix(ItemSlot slot, EntityAgent byEntity, out bool __state)
    {
        __state = false;
        var self = Instance;
        if (self == null || !self.config.CaptureBlocks || byEntity?.World?.Side != EnumAppSide.Server) return;
        if (byEntity is not Vintagestory.API.Common.EntityPlayer ep || self.sapi.World.PlayerByUid(ep.PlayerUID) is not IServerPlayer player) return;
        __state = Enter(player, slot?.Itemstack?.Collectible?.Code?.ToString() ?? "hand");
    }

    public static void UsingBlockPrefix(object player, Block block, out bool __state)
    {
        __state = false;
        if (Instance is not { } self || !self.config.CaptureBlocks || player is not IServerPlayer sp) return;
        __state = Enter(sp, "use");
    }

    public static void ScopeFinalizer(bool __state)
    {
        if (__state) scope = scope?.Outer;
    }

    public static void InteractPrefix(Packet_Client packet, object client, out bool __state)
    {
        __state = false;
        CaptureBlocks.UsedBlockBefore = null;
        CaptureBlocks.ClickTakenFrom = null;
        var self = Instance;
        var p = packet?.HandInteraction;
        if (self == null || p == null) return;
        try
        {
            if (ConnectedClients.PlayerOf(client) is not { } player) return;
            var pos = new BlockPos(p.X, p.Y, p.Z);
            bool start = p.EnumHandInteract == (int)EnumHandInteractNw.StartBlockUse;
            // Read the used block before the interaction runs, so "Used block" names it even when the use removes it
            var main = LargeBlocks.MainPos(self.sapi.World, pos);
            if (self.config.CaptureBlockUse) CaptureBlocks.UsedBlockBefore = (player.PlayerUID, pos, main, self.sapi.World.BlockAccessor.GetBlock(main).Id);
            if (self.config.CaptureBlocks) __state = Enter(player, "use", start ? main : null, self.config.CaptureBlockUse);
        }
        catch (Exception e) { self.Fail("block use", e); }
    }

    public static void InteractFinalizer(bool __state)
    {
        CaptureBlocks.UsedBlockBefore = null;
        if (__state) scope = scope?.Outer;
    }

    public static void SuppressPrefix(out bool __state)
    {
        suppress++;
        __state = true;
    }

    public static void BreakSuppressPrefix(IPlayer byPlayer, out bool __state)
    {
        // Tool breaks by a player are recorded by CaptureWorldEdits; a break without a player is recorded here
        __state = byPlayer is IServerPlayer;
        if (__state) suppress++;
    }

    public static void SuppressFinalizer(bool __state)
    {
        if (__state && suppress > 0) suppress--;
    }

    #endregion

    #region Block changes

    public sealed class Change
    {
        public Scope Scope = null!;
        public BlockPos Pos = null!;
        public int Solid, Fluid;
        public bool Exchange;
        public AuditRecord? BreakRecord;
    }

    private static bool Active => scope != null && suppress == 0 && depth == 0;

    public static void ExchangePrefix(BlockPos __1, out Change? __state)
    {
        ChangePrefix(__1, out __state);
        if (__state != null) __state.Exchange = true;
    }

    public static void ChangePrefix(BlockPos __1, out Change? __state)
    {
        __state = null;
        if (!Active || Instance is not { } self || __1 == null) return;
        try
        {
            var ba = self.sapi.World.BlockAccessor;
            var pos = __1.Copy();
            var change = new Change
            {
                Scope = scope!, Pos = pos,
                Solid = ba.GetBlock(pos, BlockLayersAccess.Solid).Id,
                Fluid = ba.GetBlock(pos, BlockLayersAccess.Fluid).Id,
            };
            // Snapshot now: the block entity is gone once the block is replaced
            if (change.Solid != 0) change.BreakRecord = self.blocks.BuildBreakRecord(change.Scope.Player, pos);
            depth++;
            __state = change;
        }
        catch (Exception e) { self.Fail("block change", e); }
    }

    public static void ChangePostfix(Change? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            if (__state.Scope.SkipPos is { } skip && skip.Equals(__state.Pos) && (__state.Scope.SkipAll || __state.Exchange)) return;
            var ba = self.sapi.World.BlockAccessor;
            self.RecordLayer(__state, __state.Solid, ba.GetBlock(__state.Pos, BlockLayersAccess.Solid), __state.BreakRecord);
            self.RecordLayer(__state, __state.Fluid, ba.GetBlock(__state.Pos, BlockLayersAccess.Fluid), null);
        }
        catch (Exception e) { self.Fail("block change", e); }
    }

    public static void ChangeFinalizer(Change? __state)
    {
        if (__state != null && depth > 0) depth--;
    }

    public static void DecorFinalizer(DecorChange? __state)
    {
        if (__state != null && depth > 0) depth--;
    }

    private void RecordLayer(Change change, int oldId, Block now, AuditRecord? breakRecord)
    {
        if (now.Id == oldId) return;
        var player = change.Scope.Player;
        AuditRecord record;
        if (now.Id == 0)
        {
            record = breakRecord ?? AuditRecord.Create(AuditActions.BlockBreak).By(player).At(change.Pos)
                .WithTarget(sapi.World.GetBlock(oldId)?.Code?.ToString()).Qty(1)
                .Stack(AuditStackRole.Broken, sapi.World.GetBlock(oldId) is { Id: > 0 } old ? new ItemStack(old) : null);
        }
        else
        {
            record = AuditRecord.Create(oldId == 0 ? AuditActions.BlockPlace : AuditActions.BlockChange).By(player).At(change.Pos)
                .WithTarget(now.Code?.ToString()).Qty(1)
                .Stack(AuditStackRole.Placed, PickStack(now, change.Pos));
            if (oldId != 0 && sapi.World.GetBlock(oldId)?.Code is { } oldCode) record.WithData("replaced", oldCode.ToString());
            // Placed in creative mode: a copy, the held stack stays (see AuditTrail.Before)
            CaptureBlocks.MarkCreative(record, player);
            // Keep what was there for a later rollback
            if (breakRecord?.Extra != null) record.WithExtra(breakRecord.Extra);
        }
        record.WithData("via", change.Scope.Via);
        log.Record(record);
    }

    private ItemStack PickStack(Block block, BlockPos pos)
    {
        try { return block.OnPickBlock(sapi.World, pos) ?? new ItemStack(block); }
        catch { return new ItemStack(block); }
    }

    #endregion

    #region Decor

    public sealed class DecorChange
    {
        public Scope Scope = null!;
        public BlockPos Pos = null!;
        public Dictionary<int, Block> Before = null!;
    }

    public static void SetDecorPrefix(BlockPos __1, out DecorChange? __state) => __state = DecorSnapshot(__1);

    public static void BreakDecorPrefix(BlockPos __0, out DecorChange? __state) => __state = DecorSnapshot(__0);

    private static DecorChange? DecorSnapshot(BlockPos pos)
    {
        if (!Active || Instance is not { } self || pos == null) return null;
        try
        {
            var before = self.sapi.World.BlockAccessor.GetSubDecors(pos);
            depth++;
            return new DecorChange { Scope = scope!, Pos = pos.Copy(), Before = before == null ? new() : new Dictionary<int, Block>(before) };
        }
        catch (Exception e) { self.Fail("decor change", e); return null; }
    }

    public static void DecorPostfix(DecorChange? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            var after = self.sapi.World.BlockAccessor.GetSubDecors(__state.Pos) ?? new Dictionary<int, Block>();
            foreach (var (index, decor) in __state.Before)
            {
                if (decor == null || decor.Id == 0 || (after.TryGetValue(index, out var still) && still?.Id == decor.Id)) continue;
                self.RecordDecor(__state, AuditActions.BlockBreak, AuditStackRole.Broken, decor, index);
            }
            foreach (var (index, decor) in after)
            {
                if (decor == null || decor.Id == 0 || (__state.Before.TryGetValue(index, out var was) && was?.Id == decor.Id)) continue;
                self.RecordDecor(__state, AuditActions.BlockPlace, AuditStackRole.Placed, decor, index);
            }
        }
        catch (Exception e) { self.Fail("decor change", e); }
    }

    private void RecordDecor(DecorChange change, string action, AuditStackRole role, Block decor, int index)
    {
        log.Record(AuditRecord.Create(action).By(change.Scope.Player).At(change.Pos)
            .WithTarget(decor.Code?.ToString()).Qty(1)
            .Stack(role, new ItemStack(decor))
            .WithData("decor", index.ToString())
            .WithData("via", change.Scope.Via));
    }

    #endregion

    #region Chisel

    public static void ChiselPostfix(BlockEntityChisel __instance, IPlayer byPlayer, bool isBreak)
    {
        if (Instance is not { } self || !self.config.CaptureBlocks || byPlayer is not IServerPlayer player || __instance?.Api?.Side != EnumAppSide.Server) return;
        try
        {
            BlockPos pos = __instance.Pos;
            long now = Environment.TickCount64;
            var key = (player.PlayerUID, pos.X, pos.Y, pos.Z);
            if (self.lastChisel.TryGetValue(key, out long last) && now - last < ChiselGroupMs) return;
            self.lastChisel[key] = now;
            if (self.lastChisel.Count > 512)
            {
                foreach (var k in self.lastChisel.Where(kv => now - kv.Value >= ChiselGroupMs).Select(kv => kv.Key).ToList()) self.lastChisel.Remove(k);
            }

            Block block = self.sapi.World.BlockAccessor.GetBlock(pos);
            if (block.Id == 0) return; // the last voxel went: the block removal is recorded on its own
            var record = AuditRecord.Create(AuditActions.BlockChange).By(player).At(pos)
                .WithTarget(block.Code?.ToString()).Qty(1)
                .Stack(AuditStackRole.Placed, self.PickStack(block, pos))
                .WithData("edit", isBreak ? "remove voxels" : "add voxels")
                .WithData("via", player.InventoryManager?.ActiveHotbarSlot?.Itemstack?.Collectible?.Code?.ToString() ?? "chisel");
            self.log.Record(record);
        }
        catch (Exception e) { self.Fail("chisel", e); }
    }

    #endregion

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

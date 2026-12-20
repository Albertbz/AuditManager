using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Player block changes that bypass the break/place events, because the game (or a mod) changes the world directly:
/// <list type="bullet">
/// <item>Extra blocks a player breaks through <see cref="IBlockAccessor.BreakBlock"/>: axe tree felling, scythe and
/// shears area cuts, multiblock parts, and any mod tool that breaks blocks for a player.</item>
/// <item>Liquids poured out of buckets, jugs and other liquid containers.</item>
/// <item>Fires lit with a firestarter, torch or other igniter, the fire spreading, and the blocks it burns away.
/// Spread and burned blocks are "Fire spread" and "Burned block" rows, attributed to the player who started the fire.</item>
/// <item>Decor broken by a player (left-click on decor).</item>
/// </list>
/// Other direct changes made through held items and block interactions are in <see cref="CaptureDirectEdits"/>.
/// </summary>
internal sealed class CaptureWorldEdits : IDisposable
{
    internal static CaptureWorldEdits? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;

    public CaptureWorldEdits(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;

        Patch(harmony, AccessTools.Method(typeof(BlockAccessorBase), nameof(BlockAccessorBase.BreakBlock)),
            nameof(BreakPrefix), nameof(BreakPostfix), "blocks broken by tools (tree felling, scythes, shears)");
        Patch(harmony, AccessTools.Method(typeof(BlockLiquidContainerBase), "SpillContents"),
            nameof(SpillPrefix), nameof(SpillPostfix), "liquids poured from containers");
        Patch(harmony, AccessTools.Method(typeof(BlockBehaviorCanIgnite), nameof(BlockBehaviorCanIgnite.OnHeldInteractStop)),
            nameof(IgnitePrefix), nameof(IgnitePostfix), "fires lit with igniters");
        Patch(harmony, AccessTools.Method(typeof(BEBehaviorBurning), nameof(BEBehaviorBurning.OnFirePlaced),
                new[] { typeof(BlockPos), typeof(BlockPos), typeof(string), typeof(bool) }),
            null, nameof(FireSpreadPostfix), "fire spreading");
        Patch(harmony, AccessTools.Method(typeof(BEBehaviorBurning), nameof(BEBehaviorBurning.KillFire)),
            nameof(BurnPrefix), nameof(BurnPostfix), "blocks burned by fire");

        Type? sysBlocks = AccessTools.TypeByName("Vintagestory.Server.ServerSystemBlockSimulation");
        Patch(harmony, sysBlocks == null ? null : AccessTools.Method(sysBlocks, "HandleBlockPlaceOrBreak"),
            nameof(PlaceOrBreakPrefix), nameof(PlaceOrBreakPostfix), "decor breaking");
    }

    private void Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureWorldEdits), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureWorldEdits), postfix));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch for {0}; it won't be audited: {1}", what, e.Message);
        }
    }

    private bool Enabled => config.CaptureBlocks;

    private string? HeldCode(IServerPlayer player) => player.InventoryManager?.ActiveHotbarSlot?.Itemstack?.Collectible?.Code?.ToString();

    private void Fail(string what, Exception e) => sapi.Logger.Debug("[auditmanager] {0} capture failed: {1}", what, e.Message);

    #region Tool breaks (tree felling, scythe, shears...)

    public sealed class BreakState
    {
        public AuditRecord Record = null!;
        public int BlockId;
    }

    public static void BreakPrefix(BlockPos pos, IPlayer byPlayer, out BreakState? __state)
    {
        __state = null;
        var self = Instance;
        // Client-side calls (singleplayer shares the process) have a client player and are skipped here
        if (self == null || !self.Enabled || byPlayer is not IServerPlayer player || pos == null) return;
        // The block the player mines normally is already recorded through the break events
        if (self.blocks.IsPendingBreak(player.PlayerUID, pos)) return;
        try
        {
            int id = self.sapi.World.BlockAccessor.GetBlock(pos).Id;
            if (id == 0) return;
            var record = self.blocks.BuildBreakRecord(player, pos.Copy());
            string? tool = self.HeldCode(player);
            if (tool != null) record.WithData("via", tool);
            __state = new BreakState { Record = record, BlockId = id };
        }
        catch (Exception e) { self.Fail("tool break", e); }
    }

    public static void BreakPostfix(BlockPos pos, BreakState? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            if (self.sapi.World.BlockAccessor.GetBlock(pos).Id != __state.BlockId) self.log.Record(__state.Record);
        }
        catch (Exception e) { self.Fail("tool break", e); }
    }

    #endregion

    #region Liquids

    public static void SpillPrefix(ItemSlot containerSlot, EntityAgent byEntity, BlockSelection blockSel, out (BlockPos Pos, int Id)[]? __state)
    {
        __state = null;
        var self = Instance;
        if (self == null || !self.Enabled || blockSel?.Position == null || self.PlayerOf(byEntity) == null) return;
        var ba = self.sapi.World.BlockAccessor;
        BlockPos a = blockSel.Position.Copy(), b = blockSel.Position.AddCopy(blockSel.Face);
        __state = new[] { (a, ba.GetBlock(a, BlockLayersAccess.Fluid).Id), (b, ba.GetBlock(b, BlockLayersAccess.Fluid).Id) };
    }

    public static void SpillPostfix(ItemSlot containerSlot, EntityAgent byEntity, (BlockPos Pos, int Id)[]? __state)
    {
        if (__state == null || Instance is not { } self || self.PlayerOf(byEntity) is not { } player) return;
        try
        {
            var ba = self.sapi.World.BlockAccessor;
            foreach (var (pos, oldId) in __state)
            {
                Block now = ba.GetBlock(pos, BlockLayersAccess.Fluid);
                if (now.Id == oldId || now.Id == 0) continue;
                var record = AuditRecord.Create(AuditActions.BlockPlace).By(player).At(pos)
                    .WithTarget(now.Code?.ToString()).Qty(1)
                    .Stack(AuditStackRole.Placed, new ItemStack(now))
                    .WithData("via", "spill");
                if (containerSlot?.Itemstack?.Collectible?.Code is { } container) record.WithData("container", container.ToString());
                if (oldId != 0 && self.sapi.World.GetBlock(oldId)?.Code is { } old) record.WithData("replaced", old.ToString());
                self.log.Record(record);
            }
        }
        catch (Exception e) { self.Fail("liquid spill", e); }
    }

    #endregion

    #region Fire

    public static void IgnitePrefix(EntityAgent byEntity, BlockSelection blockSel, out (BlockPos Pos, int Id)? __state)
    {
        __state = null;
        var self = Instance;
        if (self == null || !self.Enabled || blockSel?.Position == null || self.PlayerOf(byEntity) == null) return;
        BlockPos pos = blockSel.Position.AddCopy(blockSel.Face);
        __state = (pos, self.sapi.World.BlockAccessor.GetBlock(pos).Id);
    }

    public static void IgnitePostfix(ItemSlot slot, EntityAgent byEntity, (BlockPos Pos, int Id)? __state)
    {
        if (__state is not { } st || Instance is not { } self || self.PlayerOf(byEntity) is not { } player) return;
        try
        {
            Block now = self.sapi.World.BlockAccessor.GetBlock(st.Pos);
            if (now.Id == st.Id || now.Code?.Path != "fire") return;
            var record = AuditRecord.Create(AuditActions.BlockPlace).By(player).At(st.Pos)
                .WithTarget(now.Code.ToString()).Qty(1)
                .WithData("via", "ignite").WithData("placed", now.Code.ToString());
            // The igniter is the icon: the fire block itself has none
            if (slot?.Itemstack != null) record.Stack(AuditStackRole.Placed, slot.Itemstack, 1);
            self.log.Record(record);
        }
        catch (Exception e) { self.Fail("fire", e); }
    }

    /// <summary>The fire starter's name, also when they are offline by now.</summary>
    private string? NameOf(string uid)
        => sapi.World.PlayerByUid(uid)?.PlayerName ?? sapi.PlayerData.GetPlayerDataByUid(uid)?.LastKnownPlayername;

    public static void FireSpreadPostfix(BEBehaviorBurning __instance, BlockPos firePos, BlockPos fuelPos, string startedByPlayerUid, bool didSpread)
    {
        if (!didSpread || string.IsNullOrEmpty(startedByPlayerUid) || Instance is not { } self || !self.Enabled) return;
        if (__instance?.Api?.Side != EnumAppSide.Server || !__instance.IsBurning || firePos == null) return;
        try
        {
            Block fire = self.sapi.World.BlockAccessor.GetBlock(firePos);
            var record = AuditRecord.Create(AuditActions.FireSpread).By(startedByPlayerUid, self.NameOf(startedByPlayerUid)).At(firePos)
                .WithTarget(fire.Code?.ToString()).Qty(1);
            if (fuelPos != null && self.sapi.World.BlockAccessor.GetBlock(fuelPos).Code is { } fuel) record.WithData("burning", fuel.ToString());
            self.log.Record(record);
        }
        catch (Exception e) { self.Fail("fire spread", e); }
    }

    public sealed class BurnState
    {
        public BlockPos Pos = null!;
        public int BlockId;
        public AuditRecord Record = null!;
    }

    public static void BurnPrefix(BEBehaviorBurning __instance, bool consumeFuel, string ___startedByPlayerUid, out BurnState? __state)
    {
        __state = null;
        if (!consumeFuel || string.IsNullOrEmpty(___startedByPlayerUid) || Instance is not { } self || !self.Enabled) return;
        if (__instance?.Api?.Side != EnumAppSide.Server || __instance.FuelPos == null) return;
        try
        {
            BlockPos pos = __instance.FuelPos.Copy();
            int id = self.sapi.World.BlockAccessor.GetBlock(pos).Id;
            if (id == 0) return;
            var record = self.blocks.BuildBreakRecord(null, pos)
                .By(___startedByPlayerUid, self.NameOf(___startedByPlayerUid));
            record.Action = AuditActions.FireBurn;
            __state = new BurnState { Pos = pos, BlockId = id, Record = record };
        }
        catch (Exception e) { self.Fail("fire burn", e); }
    }

    public static void BurnPostfix(BurnState? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            if (self.sapi.World.BlockAccessor.GetBlock(__state.Pos).Id != __state.BlockId) self.log.Record(__state.Record);
        }
        catch (Exception e) { self.Fail("fire burn", e); }
    }

    #endregion

    #region Decor

    public sealed class DecorState
    {
        public IServerPlayer Player = null!;
        public BlockPos Pos = null!;
        public Dictionary<int, Block> Decors = null!;
    }

    public static void PlaceOrBreakPrefix(Packet_Client packet, object client, out DecorState? __state)
    {
        __state = null;
        var self = Instance;
        var p = packet?.BlockPlaceOrBreak;
        // Mode 2 is "break decor"; normal places and breaks go through the block events
        if (self == null || !self.Enabled || p == null || p.Mode != 2) return;
        try
        {
            if (ConnectedClients.PlayerOf(client) is not { } player) return;
            var pos = new BlockPos(p.X, p.Y, p.Z);
            var decors = self.sapi.World.BlockAccessor.GetSubDecors(pos);
            if (decors == null || decors.Count == 0) return;
            __state = new DecorState { Player = player, Pos = pos, Decors = new Dictionary<int, Block>(decors) };
        }
        catch (Exception e) { self.Fail("decor break", e); }
    }

    public static void PlaceOrBreakPostfix(DecorState? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            var now = self.sapi.World.BlockAccessor.GetSubDecors(__state.Pos);
            foreach (var (index, decor) in __state.Decors)
            {
                if (decor == null || decor.Id == 0) continue;
                if (now != null && now.TryGetValue(index, out var still) && still?.Id == decor.Id) continue;
                self.log.Record(AuditRecord.Create(AuditActions.BlockBreak).By(__state.Player).At(__state.Pos)
                    .WithTarget(decor.Code?.ToString()).Qty(1)
                    .Stack(AuditStackRole.Broken, new ItemStack(decor))
                    .WithData("decor", index.ToString()));
            }
        }
        catch (Exception e) { self.Fail("decor break", e); }
    }

    #endregion

    private IServerPlayer? PlayerOf(EntityAgent? entity)
        => entity is Vintagestory.API.Common.EntityPlayer ep && ep.World?.Side == EnumAppSide.Server ? sapi.World.PlayerByUid(ep.PlayerUID) as IServerPlayer : null;

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

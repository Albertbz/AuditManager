using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Tilling soil into farmland and planting crops. Both swap the block with a plain <c>SetBlock</c>, which raises
/// no place event, so they are patched: <see cref="ItemHoe.DoTill"/> (soil -> farmland) and
/// <see cref="BlockEntityFarmland.TryPlant"/> (every seed that plants on farmland goes through it).
/// Tilling is recorded as a block change (soil replaced by farmland), planting as a block place (crop into the air above).
/// </summary>
internal sealed class CaptureFarming : IDisposable
{
    internal static CaptureFarming? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    public CaptureFarming(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        MethodInfo? till = AccessTools.Method(typeof(ItemHoe), nameof(ItemHoe.DoTill));
        if (till == null) sapi.Logger.Warning("[auditmanager] ItemHoe.DoTill not found; tilling won't be audited.");
        else harmony.Patch(till,
            prefix: new HarmonyMethod(typeof(CaptureFarming), nameof(TillPrefix)),
            postfix: new HarmonyMethod(typeof(CaptureFarming), nameof(TillPostfix)));

        MethodInfo? plant = AccessTools.Method(typeof(BlockEntityFarmland), nameof(BlockEntityFarmland.TryPlant));
        if (plant == null) sapi.Logger.Warning("[auditmanager] BlockEntityFarmland.TryPlant not found; planting won't be audited.");
        else harmony.Patch(plant, postfix: new HarmonyMethod(typeof(CaptureFarming), nameof(PlantPostfix)));
    }

    public static void TillPrefix(EntityAgent byEntity, BlockSelection blockSel, out int __state)
    {
        __state = 0;
        if (byEntity?.World.Side != EnumAppSide.Server || blockSel?.Position == null) return;
        __state = byEntity.World.BlockAccessor.GetBlock(blockSel.Position).Id;
    }

    public static void TillPostfix(EntityAgent byEntity, BlockSelection blockSel, int __state)
    {
        if (__state == 0 || Instance == null) return;
        try { Instance.RecordTill(byEntity, blockSel.Position, __state); }
        catch (Exception e) { Instance.sapi.Logger.Debug("[auditmanager] till capture failed: {0}", e.Message); }
    }

    public static void PlantPostfix(BlockEntityFarmland __instance, bool __result, Block block, ItemSlot itemslot, EntityAgent byEntity)
    {
        if (!__result || Instance == null || __instance.Api?.Side != EnumAppSide.Server) return;
        try { Instance.RecordPlant(__instance, block, itemslot, byEntity); }
        catch (Exception e) { Instance.sapi.Logger.Debug("[auditmanager] plant capture failed: {0}", e.Message); }
    }

    private void RecordTill(EntityAgent byEntity, BlockPos pos, int oldId)
    {
        if (!config.CaptureBlocks || sapi.World.PlayerByUid((byEntity as Vintagestory.API.Common.EntityPlayer)?.PlayerUID) is not IServerPlayer player) return;
        Block now = sapi.World.BlockAccessor.GetBlock(pos);
        if (now.Id == oldId) return; // nothing was tilled
        Block old = sapi.World.GetBlock(oldId);
        var record = AuditRecord.Create(AuditActions.BlockChange).By(player).At(pos)
            .WithTarget(now.Code?.ToString()).Qty(1)
            .Stack(AuditStackRole.Placed, new ItemStack(now))
            .WithData("via", "till");
        if (old?.Code != null) record.WithData("replaced", old.Code.ToString());
        log.Record(record);
    }

    private void RecordPlant(BlockEntityFarmland farmland, Block crop, ItemSlot itemslot, EntityAgent byEntity)
    {
        if (!config.CaptureBlocks || sapi.World.PlayerByUid((byEntity as Vintagestory.API.Common.EntityPlayer)?.PlayerUID) is not IServerPlayer player) return;
        BlockPos cropPos = farmland.Pos.UpCopy();
        var record = AuditRecord.Create(AuditActions.BlockPlace).By(player).At(cropPos)
            .WithTarget(crop.Code?.ToString()).Qty(1)
            .WithData("via", "plant");
        // The seed hasn't been taken out of the slot yet at this point
        if (itemslot?.Itemstack != null) record.Stack(AuditStackRole.Placed, itemslot.Itemstack, 1);
        else record.Stack(AuditStackRole.Placed, new ItemStack(crop));
        log.Record(record);
    }

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

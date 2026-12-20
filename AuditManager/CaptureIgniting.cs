using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Players lighting a block with a torch, firestarter or other igniter: bombs, firepits, kilns, forges, ovens, coal and
/// firewood piles, charcoal pits, torches that went out... Patched where the igniting items do it and not in the blocks, as
/// the game also lights blocks by itself in the name of whoever is nearest (a charcoal pit that burns through). A fire in
/// the open is a "Placed block" row (<see cref="CaptureWorldEdits"/>).
/// </summary>
internal sealed class CaptureIgniting : IDisposable
{
    internal static CaptureIgniting? Instance;

    /// <summary>Longer than any block takes to light, and not a moment at which the blocks spawn particles.</summary>
    private const float LongEnough = 10f;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;

    /// <summary>A block that can be lit, before the player lets go of the igniter.</summary>
    public sealed class State
    {
        public IServerPlayer Player = null!;
        public BlockPos Pos = null!;
        public Block Block = null!;
        public ItemStack? Icon, Igniter;
    }

    public CaptureIgniting(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;
        Patch(harmony, AccessTools.DeclaredMethod(typeof(BlockBehaviorCanIgnite), "OnHeldInteractStop"), "blocks lit with torches");
        var firestarter = AccessTools.DeclaredMethod(typeof(ItemFirestarter), "OnHeldInteractStop");
        Patch(harmony, firestarter, "blocks lit with firestarters");
        if (firestarter == null) return;
        try
        {
            // The block it turns into is on the "Lit" row (torches are covered by CaptureDirectEdits)
            harmony.Patch(firestarter, prefix: new HarmonyMethod(typeof(CaptureDirectEdits), nameof(CaptureDirectEdits.SuppressPrefix)),
                finalizer: new HarmonyMethod(typeof(CaptureDirectEdits), nameof(CaptureDirectEdits.SuppressFinalizer)));
        }
        catch (Exception e) { sapi.Logger.Debug("[auditmanager] firestarter suppress patch failed: {0}", e.Message); }
    }

    private void Patch(Harmony harmony, MethodInfo? target, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CaptureIgniting), nameof(IgnitePrefix)),
                postfix: new HarmonyMethod(typeof(CaptureIgniting), nameof(IgnitePostfix)));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch for {0}; it won't be audited: {1}", what, e.Message);
        }
    }

    private void Fail(Exception e) => sapi.Logger.Debug("[auditmanager] igniting capture failed: {0}", e.Message);

    /// <summary>Whether the block could be lit right now: it stops being so once it is.</summary>
    private bool Unlit(EntityAgent by, BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        // A firepit only notes that its fuel may burn, and stays "ignitable" until its next tick
        if (ba.GetBlockEntity(pos) is BlockEntityFirepit { canIgniteFuel: true }) return false;
        return ba.GetBlock(pos).GetInterface<IIgnitable>(sapi.World, pos)?.OnTryIgniteBlock(by, pos, LongEnough) == EnumIgniteState.IgniteNow;
    }

    public static void IgnitePrefix(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, out State? __state)
    {
        __state = null;
        if (Instance is not { } self || !self.config.CaptureBlocks || blockSel?.Position == null || byEntity?.World?.Side != EnumAppSide.Server) return;
        if ((byEntity as Vintagestory.API.Common.EntityPlayer)?.Player is not IServerPlayer player) return;
        try
        {
            var pos = blockSel.Position.Copy();
            if (!self.Unlit(byEntity, pos)) return;
            __state = new State
            {
                Player = player, Pos = pos, Block = self.sapi.World.BlockAccessor.GetBlock(pos),
                Icon = self.blocks.BlockStack(pos), Igniter = slot?.Itemstack?.Clone(),
            };
        }
        catch (Exception e) { self.Fail(e); }
    }

    public static void IgnitePostfix(EntityAgent byEntity, State? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            Block now = self.sapi.World.BlockAccessor.GetBlock(__state.Pos);
            bool changed = now.Id != __state.Block.Id;
            // Let go too early, no access, or a firestarter that didn't catch
            if (!changed && self.Unlit(byEntity, __state.Pos)) return;
            var row = AuditRecord.Create(AuditActions.BlockIgnite).By(__state.Player).At(__state.Pos).WithTarget(__state.Block.Code?.ToString())
                .Stack(AuditStackRole.Container, __state.Icon, 1).Stack(AuditStackRole.Other, __state.Igniter, 1);
            if (changed) row.WithData("became", now.Code?.ToString());
            self.log.Record(row);
        }
        catch (Exception e) { self.Fail(e); }
    }

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

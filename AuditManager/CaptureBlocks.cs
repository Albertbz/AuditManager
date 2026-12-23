using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Player block breaks and places. The break is captured in two steps: <c>BreakBlock</c> runs before the block is
/// removed (so the block, its pick stack and its block entity data are still there), <c>DidBreakBlock</c> confirms it.
/// </summary>
internal sealed class CaptureBlocks : IDisposable
{
    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly Dictionary<string, PendingBreak> pendingBreaks = new();

    /// <summary>A break about to happen: its row, and what is needed to tell whether the block was really removed.</summary>
    private sealed record PendingBreak(AuditRecord Record, BlockPos Pos, int BlockId, CaptureReinforcement.Strength? Reinforced);

    public CaptureBlocks(ICoreServerAPI sapi, IAuditLog log, AuditConfig config)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        sapi.Event.BreakBlock += OnBreakBlock;
        sapi.Event.DidBreakBlock += OnDidBreakBlock;
        sapi.Event.DidPlaceBlock += OnDidPlaceBlock;
        sapi.Event.DidUseBlock += OnDidUseBlock;
    }

    private void OnBreakBlock(IServerPlayer byPlayer, BlockSelection blockSel, ref float dropQuantityMultiplier, ref EnumHandling handling)
    {
        if (!config.CaptureBlocks || byPlayer == null || blockSel?.Position == null) return;
        try
        {
            // Any part of a large block breaks all of it, with what is in it
            var record = BuildBreakRecord(byPlayer, LargeBlocks.MainPos(sapi.World, blockSel.Position).Copy());
            pendingBreaks[byPlayer.PlayerUID] = new PendingBreak(record, blockSel.Position.Copy(), sapi.World.BlockAccessor.GetBlock(blockSel.Position).Id,
                CaptureReinforcement.StrengthAt(sapi, blockSel.Position));
        }
        catch (Exception e)
        {
            sapi.Logger.Debug("[auditmanager] break pre-capture failed: {0}", e.Message);
        }
    }

    /// <summary>
    /// A break record for the block at <paramref name="pos"/> as it is now (before it is removed): the block, its pick
    /// stack, a container's contents and the block entity data. Shared with breaks that bypass the break events.
    /// </summary>
    internal AuditRecord BuildBreakRecord(IServerPlayer? byPlayer, BlockPos pos)
    {
        var world = sapi.World;
        Block block = world.BlockAccessor.GetBlock(pos);
        var record = AuditRecord.Create(AuditActions.BlockBreak).By(byPlayer).At(pos).WithTarget(block.Code?.ToString()).Qty(1);

        ItemStack? pick = null;
        if (!CaptureWrittenWord.IsHolder(world.BlockAccessor.GetBlockEntity(pos)))
        {
            try { pick = block.OnPickBlock(world, pos); } catch { /* some blocks need context we don't have */ }
        }
        record.Stack(AuditStackRole.Broken, pick ?? new ItemStack(block));
        MarkCreative(record, byPlayer);

        BlockEntity? be = world.BlockAccessor.GetBlockEntity(pos);
        if (be != null)
        {
            record.WithData("blockentity", be.GetType().Name);
            if (be is IBlockEntityContainer container) record.Contents(container.Inventory);
            // The piece being worked on lies on the anvil outside any inventory
            else if (be is BlockEntityAnvil anvil) record.Stack(AuditStackRole.Contents, anvil.WorkItemStack);
            // Tool racks and mods' racks and stands: an inventory the game doesn't count as a container (a pile is the items themselves)
            else if (be is not BlockEntityItemPile) record.Contents(CaptureInventory.InventoryOf(be) is var kept and not InventoryBasePlayer ? kept : null);
            // Written Word's piles of sheets and lecterns hold their items outside an inventory
            CaptureWrittenWord.AddHeld(be, record);
            if (config.CaptureBlockEntityData)
            {
                var tree = new TreeAttribute();
                be.ToTreeAttributes(tree);
                record.WithExtra(tree.ToBytes());
            }
        }
        return record;
    }

    /// <summary>True while the player's normal mining break of this block is in progress (already being recorded).</summary>
    internal bool IsPendingBreak(string playerUid, BlockPos pos)
        => pendingBreaks.TryGetValue(playerUid, out var p) && (p.Pos.Equals(pos) || IsAt(p.Record, pos));

    private static bool IsAt(AuditRecord r, BlockPos pos) => r.X == pos.X && r.Y == pos.Y && r.Z == pos.Z;

    /// <summary>
    /// The block a player right-clicked, read before the interaction ran (set by <see cref="CaptureDirectEdits"/>).
    /// DidUseBlock fires after the interaction, when e.g. a picked-up stone is already gone. For a part of a large block,
    /// the block is the one it belongs to and MainPos is where that stands.
    /// </summary>
    [ThreadStatic] internal static (string Uid, BlockPos Pos, BlockPos MainPos, int BlockId)? UsedBlockBefore;

    /// <summary>
    /// Another mod answered the player's click on this thread in the block's place, so the block itself did nothing
    /// (Thievery, for a lockpick, key or lock tool on a lockable block): neither used nor opened.
    /// </summary>
    [ThreadStatic] internal static string? ClickTakenFrom;

    private void OnDidBreakBlock(IServerPlayer byPlayer, int oldblockId, BlockSelection blockSel)
    {
        if (!config.CaptureBlocks || byPlayer == null || blockSel?.Position == null) return;
        if (pendingBreaks.Remove(byPlayer.PlayerUID, out var pending) && pending.Pos.Equals(blockSel.Position))
        {
            // A reinforced block stays: the game raises the event all the same, but the break only wore the reinforcement down
            if (pending.Reinforced is { } before && sapi.World.BlockAccessor.GetBlock(blockSel.Position).Id == pending.BlockId)
            {
                CaptureReinforcement.Instance?.RecordWeakened(byPlayer, blockSel.Position, before);
                return;
            }
            // Only this part of a large block came off: the block still stands, with its items in it
            if (!IsAt(pending.Record, blockSel.Position)
                && sapi.World.BlockAccessor.GetBlock(LargeBlocks.PosOf(pending.Record)).Code?.ToString() == pending.Record.Target)
            {
                pending.Record.Stacks.RemoveAll(s => s.Role == AuditStackRole.Contents);
            }
            log.Record(pending.Record);
            return;
        }

        // No pre-capture (another mod cancelled ours, or the event order differed): record what we know
        Block old = sapi.World.GetBlock(oldblockId);
        log.Record(MarkCreative(AuditRecord.Create(AuditActions.BlockBreak).By(byPlayer).At(blockSel.Position)
            .WithTarget(old?.Code?.ToString()).Qty(1).Stack(AuditStackRole.Broken, old != null && old.Id != 0 ? new ItemStack(old) : null), byPlayer));
    }

    /// <summary>
    /// A block broken in creative mode drops nothing: it is gone, not on the ground for someone to pick up. Said in the
    /// record ("creative"), so the browser can say the block was destroyed.
    /// </summary>
    internal static AuditRecord MarkCreative(AuditRecord record, IServerPlayer? byPlayer)
    {
        if (byPlayer?.WorldData?.CurrentGameMode == EnumGameMode.Creative) record.WithData("creative", true);
        return record;
    }

    private void OnDidPlaceBlock(IServerPlayer byPlayer, int oldblockId, BlockSelection blockSel, ItemStack withItemStack)
    {
        if (!config.CaptureBlocks || byPlayer == null || blockSel?.Position == null) return;
        try
        {
            Block placed = sapi.World.BlockAccessor.GetBlock(blockSel.Position);
            // A block the player takes back whole by right-click (bucket, crock, basket...) is set down, not built:
            // "Put on ground", like vanilla's "Took ... from Ground" for taking it back
            bool setDown = IsSetDown(placed);
            var record = AuditRecord.Create(setDown ? AuditActions.GroundPut : AuditActions.BlockPlace).By(byPlayer).At(blockSel.Position)
                .WithTarget(placed.Code?.ToString()).Qty(1);
            // In survival the stack has already been decremented and may be 0: log one of it
            if (withItemStack != null) record.Stack(setDown ? AuditStackRole.Put : AuditStackRole.Placed, withItemStack, 1);
            // In creative mode the held stack isn't used up: the block is a copy (see AuditTrail.Before)
            MarkCreative(record, byPlayer);
            if (oldblockId != 0)
            {
                Block old = sapi.World.GetBlock(oldblockId);
                if (old?.Code != null) record.WithData("replaced", old.Code.ToString());
            }
            log.Record(record);
        }
        catch (Exception e)
        {
            sapi.Logger.Debug("[auditmanager] place capture failed: {0}", e.Message);
        }
    }

    /// <summary>The block has vanilla's right-click pickup behavior (or a mod's behavior built on it).</summary>
    internal static bool IsSetDown(Block? block)
    {
        if (block?.BlockBehaviors == null) return false;
        foreach (var behavior in block.BlockBehaviors)
        {
            for (var t = behavior?.GetType(); t != null && t != typeof(BlockBehavior); t = t.BaseType)
            {
                if (t.Name == "BlockBehaviorRightClickPickup") return true;
            }
        }
        return false;
    }

    private void OnDidUseBlock(IServerPlayer byPlayer, BlockSelection blockSel)
    {
        string? taken = ClickTakenFrom;
        ClickTakenFrom = null;
        if (!config.CaptureBlockUse || byPlayer == null || blockSel?.Position == null || taken == byPlayer.PlayerUID) return;
        Block? was = null;
        BlockPos? pos = null;
        if (UsedBlockBefore is { } before && before.Uid == byPlayer.PlayerUID && before.Pos.Equals(blockSel.Position))
        {
            was = sapi.World.GetBlock(before.BlockId);
            pos = before.MainPos;
        }
        pos ??= LargeBlocks.MainPos(sapi.World, blockSel.Position);
        Block now = sapi.World.BlockAccessor.GetBlock(pos);
        Block block = was ?? now;
        // The server sets HandUse from the block's OnBlockInteractStart just before this event: BlockInteract means
        // the block responded (a chest opened, a door or lever moved...). Clicks on plain blocks are skipped.
        bool handled = byPlayer.Entity?.Controls?.HandUse == EnumHandInteract.BlockInteract;
        if (!handled && now.Id == block.Id && !config.CaptureIgnoredBlockUse) return;

        // A container the click opened
        bool opened = now.Id == block.Id && block.Id != 0 && OpenedContainer(byPlayer, pos);
        var record = AuditRecord.Create(opened ? AuditActions.ContainerOpen : AuditActions.BlockUse).By(byPlayer).At(pos).WithTarget(block.Code?.ToString());
        // The used block as the row's icon
        if (block.Id != 0)
        {
            ItemStack? pick = null;
            if (!CaptureWrittenWord.IsHolder(sapi.World.BlockAccessor.GetBlockEntity(pos)))
            {
                try { pick = block.OnPickBlock(sapi.World, pos); } catch { /* block is gone or needs context */ }
            }
            record.Stack(AuditStackRole.Container, pick ?? new ItemStack(block), 1);
        }
        // The interaction changed the block (picked up, harvested, opened...): say what it became
        if (!opened && now.Id != block.Id) record.WithData("became", now.Code?.ToString());
        record.Stack(AuditStackRole.Other, byPlayer.InventoryManager?.ActiveHotbarSlot?.Itemstack);
        log.Record(record);
    }

    /// <summary>
    /// Whether a right-click on the block there opened it as a container. Chests are open on the server by now;
    /// firepits, querns and barrels are opened by the client, which tells the server just after. Putting something in
    /// instead gives a put row, which replaces this one (<see cref="InteractionFrame"/>).
    /// </summary>
    private bool OpenedContainer(IServerPlayer player, BlockPos pos)
    {
        var be = sapi.World.BlockAccessor.GetBlockEntity(pos);
        return be is BlockEntityOpenableContainer or BlockEntityBarrel
            || be is IBlockEntityContainer container && (container.Inventory as InventoryBase)?.HasOpened(player) == true;
    }

    /// <summary>The block at <paramref name="pos"/> as a stack, to show in a row about it: what picking it gives, else the plain block. Null for air.</summary>
    internal ItemStack? BlockStack(BlockPos pos)
    {
        var ba = sapi.World.BlockAccessor;
        Block block = ba.GetBlock(pos);
        if (block.Id == 0) return null;
        ItemStack? pick = null;
        if (!CaptureWrittenWord.IsHolder(ba.GetBlockEntity(pos)))
        {
            try { pick = block.OnPickBlock(sapi.World, pos); } catch { /* needs context we don't have */ }
        }
        return pick ?? new ItemStack(block);
    }

    public void Forget(string playerUid) => pendingBreaks.Remove(playerUid);

    public void Dispose()
    {
        sapi.Event.BreakBlock -= OnBreakBlock;
        sapi.Event.DidBreakBlock -= OnDidBreakBlock;
        sapi.Event.DidPlaceBlock -= OnDidPlaceBlock;
        sapi.Event.DidUseBlock -= OnDidUseBlock;
    }
}

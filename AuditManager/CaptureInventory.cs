using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;

namespace AuditManager;

/// <summary>
/// Inventory transfers made through the inventory GUI. Every client slot operation (click, drag, shift-click,
/// flip, in any container) goes through <c>InventoryNetworkUtil.HandleClientPacket</c>; we snapshot the acting
/// player's opened inventories before it and diff them after, which catches every slot the operation touched.
/// Only stack references and sizes are kept for the snapshot, so it is cheap.
/// </summary>
internal sealed class CaptureInventory : IDisposable
{
    internal static CaptureInventory? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly Harmony harmony;
    public bool Patched { get; private set; }

    public CaptureInventory(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.harmony = harmony;
        Instance = this;
        Patch();
    }

    private void Patch()
    {
        try
        {
            MethodInfo? target = AccessTools.Method(typeof(InventoryNetworkUtil), nameof(InventoryNetworkUtil.HandleClientPacket),
                new[] { typeof(IPlayer), typeof(int), typeof(Packet_Client) });
            if (target == null)
            {
                sapi.Logger.Warning("[auditmanager] InventoryNetworkUtil.HandleClientPacket not found; inventory transfers won't be audited.");
            }
            else
            {
                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(CaptureInventory), nameof(PacketPrefix)),
                    postfix: new HarmonyMethod(typeof(CaptureInventory), nameof(PacketPostfix)));
                Patched = true;
            }

            // Right-clicking an entity can put items on it or take them off (armor stands, boat accessories...)
            Type? sysEntities = AccessTools.TypeByName("Vintagestory.Server.ServerSystemEntitySimulation");
            MethodInfo? interact = sysEntities == null ? null : AccessTools.Method(sysEntities, "HandleEntityInteraction");
            if (interact == null)
            {
                sapi.Logger.Warning("[auditmanager] ServerSystemEntitySimulation.HandleEntityInteraction not found; items put on or taken from entities by right-clicking won't be audited.");
            }
            else
            {
                harmony.Patch(interact,
                    prefix: new HarmonyMethod(typeof(CaptureInventory), nameof(InteractPrefix)),
                    finalizer: new HarmonyMethod(typeof(CaptureInventory), nameof(EntityInteractFinalizer)));
            }

            // Opening a container attached to an entity (a boat's crate, an elk's saddlebags) comes as an entity packet
            MethodInfo? openAttached = AccessTools.Method(typeof(AttachedContainerWorkspace), nameof(AttachedContainerWorkspace.OnInteract));
            if (openAttached == null)
            {
                sapi.Logger.Warning("[auditmanager] AttachedContainerWorkspace.OnInteract not found; opening containers on mounts will only show as vanilla's line.");
            }
            else
            {
                harmony.Patch(openAttached, postfix: new HarmonyMethod(typeof(CaptureInventory), nameof(OpenAttachedPostfix)));
                CaptureLog.AttachedOpenRecorded = true;
            }

            Type? sysInv = AccessTools.TypeByName("Vintagestory.Server.ServerSystemInventory");
            MethodInfo? create = sysInv == null ? null : AccessTools.Method(sysInv, "HandleCreateItemstack");
            if (create == null)
            {
                sapi.Logger.Warning("[auditmanager] ServerSystemInventory.HandleCreateItemstack not found; creative item creation won't be audited in detail.");
            }
            else
            {
                harmony.Patch(create, postfix: new HarmonyMethod(typeof(CaptureInventory), nameof(CreatePostfix)));
            }

            // Trades go through their own packet, not the inventory packets: record what changed hands
            MethodInfo? trade = AccessTools.Method(typeof(InventoryTrader), "TryBuySell");
            if (trade == null)
            {
                sapi.Logger.Warning("[auditmanager] InventoryTrader.TryBuySell not found; trades will only show as vanilla's text line.");
            }
            else
            {
                harmony.Patch(trade,
                    prefix: new HarmonyMethod(typeof(CaptureInventory), nameof(TradePrefix)),
                    postfix: new HarmonyMethod(typeof(CaptureInventory), nameof(TradePostfix)),
                    finalizer: new HarmonyMethod(typeof(CaptureInventory), nameof(TradeFinalizer)));
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Error("[auditmanager] Failed to patch inventory handling, inventory transfers won't be audited: {0}", e);
        }

        // Items put into or taken out of blocks by right-click, without a GUI (ground storage, shelves, display
        // cases, tool racks, firepits...): snapshot the block containers around block interactions and held item uses.
        // These calls are also the player actions whose rows are merged (InteractionFrame).
        try
        {
            Type? sysBlocks = AccessTools.TypeByName("Vintagestory.Server.ServerSystemBlockSimulation");
            var targets = new (MethodInfo? Method, string Prefix)[]
            {
                (sysBlocks == null ? null : AccessTools.Method(sysBlocks, "HandleBlockInteract"), nameof(BlockInteractPrefix)),
                (sysBlocks == null ? null : AccessTools.Method(sysBlocks, "callOnUsingBlock"), nameof(UsingBlockPrefix)),
                (AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldUseStart)), nameof(HeldUsePrefix)),
                (AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldUseStep)), nameof(HeldUsePrefix)),
                (AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldUseStop)), nameof(HeldUsePrefix)),
            };
            foreach (var (method, prefix) in targets)
            {
                if (method == null)
                {
                    sapi.Logger.Warning("[auditmanager] A block interaction method was not found; some right-click transfers with blocks won't be audited.");
                    continue;
                }
                harmony.Patch(method,
                    prefix: new HarmonyMethod(typeof(CaptureInventory), prefix),
                    finalizer: new HarmonyMethod(typeof(CaptureInventory), nameof(BlockFinalizer)));
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Error("[auditmanager] Failed to patch block interactions, right-click transfers with blocks won't be audited: {0}", e);
        }

        // Armor and clothes put on by right-clicking with them in hand: a swap of the two slots, without an inventory
        // packet, and mostly without a targeted block either
        try
        {
            MethodInfo? use = AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldUseStart));
            if (use == null)
            {
                sapi.Logger.Warning("[auditmanager] CollectibleObject.OnHeldUseStart not found; armor and clothes put on by right-clicking won't be audited.");
            }
            else
            {
                harmony.Patch(use,
                    prefix: new HarmonyMethod(typeof(EquipPatches), nameof(EquipPatches.Prefix)),
                    finalizer: new HarmonyMethod(typeof(EquipPatches), nameof(EquipPatches.Finalizer)));
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Error("[auditmanager] Failed to patch held item use, armor and clothes put on by right-clicking won't be audited: {0}", e);
        }
    }

    // ---- Snapshot / diff ----

    internal sealed class Snapshot
    {
        public IServerPlayer Player = null!;
        public InventoryBase? PacketInventory;
        public readonly List<(IInventory Inv, ItemStack?[] Stacks, int[] Sizes)> Inventories = new();
        /// <summary>Inventories that belong to an entity (and which one), for entity interactions.</summary>
        public readonly Dictionary<IInventory, Entity> Entities = new();
        /// <summary>
        /// A block or entity interaction: only containers are recorded. What arrived in or left the player's own
        /// inventories is handed to the interaction frame, for the rows it builds from vanilla's lines.
        /// </summary>
        public bool Interaction;
        /// <summary>Block positions watched for containers that the interaction creates (new ground storage).</summary>
        public readonly List<BlockPos> Watch = new();
        /// <summary>What each block container was when the snapshot was taken, in case the block is gone after.</summary>
        public readonly Dictionary<IInventory, (BlockPos Pos, string? Code, ItemStack? Stack)> Blocks = new();
        /// <summary>For a held item use: the item in hand when it began, to tell a container it was set down as.</summary>
        public ItemStack? Held;
        /// <summary>Nothing to diff (inventory capture is off): the state only ends the interaction frame.</summary>
        public bool Empty;
        /// <summary>This call opened the interaction frame and its finalizer must end it.</summary>
        public bool OwnsFrame;
    }

    private static bool Skip(IInventory inv) =>
        inv.ClassName == GlobalConstants.creativeInvClassName || inv.ClassName == GlobalConstants.groundInvClassName;

    private Snapshot? TakeSnapshot(IServerPlayer player, InventoryBase? packetInv, Entity? entity = null)
    {
        var opened = player.InventoryManager?.OpenedInventories;
        if (opened == null) return null;
        var snap = new Snapshot { Player = player, PacketInventory = packetInv };
        var all = new List<IInventory>(opened);
        // The entity's own inventories (not opened like a chest, changed directly by the interaction)
        if (entity?.SidedProperties?.Behaviors != null)
        {
            foreach (var behavior in entity.SidedProperties.Behaviors)
            {
                if (behavior is EntityBehaviorContainer container && container.Inventory is IInventory inv && !all.Contains(inv))
                {
                    all.Add(inv);
                    snap.Entities[inv] = entity;
                }
            }
        }
        foreach (var inv in all) AddInventory(snap, inv);
        return snap;
    }

    private static void AddInventory(Snapshot snap, IInventory? inv)
    {
        if (inv == null || Skip(inv) || snap.Inventories.Any(x => ReferenceEquals(x.Inv, inv))) return;
        int n = inv.Count;
        var stacks = new ItemStack?[n];
        var sizes = new int[n];
        for (int i = 0; i < n; i++)
        {
            var stack = inv[i]?.Itemstack;
            stacks[i] = stack;
            sizes[i] = stack?.StackSize ?? 0;
        }
        snap.Inventories.Add((inv, stacks, sizes));
    }

    /// <summary>Tallest column of piles watched above a right-clicked pile.</summary>
    private const int MaxPileColumn = 64;

    /// <summary>
    /// A block's inventory. Item piles (coal, ingots, planks...), tool racks, bloomeries and some mod blocks keep
    /// theirs in a field without being a container.
    /// </summary>
    private IInventory? ContainerAt(BlockPos pos) => sapi.World.BlockAccessor.GetBlockEntity(pos) switch
    {
        IBlockEntityContainer c => c.Inventory,
        BlockEntityItemPile pile => pile.inventory,
        BlockEntity be => FieldInventory(be),
        _ => null,
    };

    /// <summary>How to read the inventory field of each block entity type that has one (null: it has none).</summary>
    private static readonly Dictionary<Type, System.Func<BlockEntity, IInventory?>?> inventoryFields = new();

    private static IInventory? FieldInventory(BlockEntity be)
    {
        Type type = be.GetType();
        if (!inventoryFields.TryGetValue(type, out var read))
        {
            read = FindInventoryField(type);
            inventoryFields[type] = read;
        }
        try { return read?.Invoke(be); }
        catch { return null; }
    }

    private static System.Func<BlockEntity, IInventory?>? FindInventoryField(Type type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (Type? t = type; t != null && t != typeof(BlockEntity); t = t.BaseType)
        {
            foreach (var f in t.GetFields(flags))
            {
                if (typeof(InventoryBase).IsAssignableFrom(f.FieldType)) return be => f.GetValue(be) as IInventory;
            }
            foreach (var p in t.GetProperties(flags))
            {
                if (typeof(InventoryBase).IsAssignableFrom(p.PropertyType) && p.GetIndexParameters().Length == 0 && p.GetMethod != null)
                {
                    return be => p.GetValue(be) as IInventory;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Piles pass a right-click on to the pile on top of them (item piles always, ground storage when it is full) and
    /// start a new pile above the top one.
    /// </summary>
    private static bool IsPile(BlockEntity? be) => be is BlockEntityGroundStorage or BlockEntityItemPile;

    private (string? Code, ItemStack? Stack) BlockAt(BlockPos pos)
    {
        Block block = sapi.World.BlockAccessor.GetBlock(pos);
        if (block.Id == 0) return (null, null);
        ItemStack? stack = null;
        try { stack = block.OnPickBlock(sapi.World, pos); } catch { /* fall back to the plain block */ }
        return (block.Code?.ToString(), stack ?? new ItemStack(block));
    }

    private Snapshot TakeBlockSnapshot(IServerPlayer player, params BlockPos?[] positions)
    {
        var snap = new Snapshot { Player = player, Interaction = true };
        // The player's own side, for the exact stacks of what vanilla's lines say was put or taken
        if (player.InventoryManager?.OpenedInventories is { } opened)
        {
            foreach (var inv in opened)
            {
                if (inv is InventoryBasePlayer) AddInventory(snap, inv);
            }
        }
        var ba = sapi.World.BlockAccessor;
        foreach (var p in positions)
        {
            if (p == null) continue;
            WatchBlock(snap, p);
            if (!IsPile(ba.GetBlockEntity(p))) continue;
            // The whole column, and the spot above it for a new pile
            for (int i = 1; i <= MaxPileColumn && p.Y + i < ba.MapSizeY; i++)
            {
                var up = p.UpCopy(i);
                WatchBlock(snap, up);
                if (!IsPile(ba.GetBlockEntity(up))) break;
            }
        }
        return snap;
    }

    private void WatchBlock(Snapshot snap, BlockPos p)
    {
        if (snap.Watch.Any(w => w.Equals(p))) return;
        BlockPos pos = p.Copy();
        snap.Watch.Add(pos);
        if (ContainerAt(pos) is { } inv && !Skip(inv))
        {
            AddInventory(snap, inv);
            var (code, stack) = BlockAt(pos);
            snap.Blocks[inv] = (pos, code, stack);
        }
    }

    /// <summary>A net change of one kind of stack in one inventory.</summary>
    private sealed class Delta
    {
        public ItemStack Stack = null!;
        public int Quantity;
    }

    /// <summary>One changed slot: a stack that left (negative) or arrived (positive).</summary>
    private sealed class SlotChange
    {
        public IInventory Inv = null!;
        public int Slot;
        public ItemStack Stack = null!;
        public int Quantity;
        public string Where => $"{Inv.ClassName} {Slot + 1}";
    }

    /// <summary>Where the items now on a player's cursor were picked up from, to describe where they end up.</summary>
    private sealed class CursorOrigin
    {
        public string From = "";
    }

    private readonly Dictionary<string, CursorOrigin> cursorOrigins = new();

    /// <returns>True when a container change was recorded.</returns>
    private bool Diff(Snapshot snap, CaptureCrafting.Batch? crafted = null)
    {
        var world = sapi.World;
        var player = snap.Player;
        var own = new List<SlotChange>();
        var cursor = new List<SlotChange>();
        IInventory? cursorInv = null;
        bool externalChanged = false;
        var changed = new List<(IInventory Inv, bool IsCursor, List<SlotChange> Changes)>();
        var rebuilt = new List<BlockPos>();

        foreach (var (inv, oldStacks, oldSizes) in snap.Inventories)
        {
            if (RecordRebuilt(snap, inv, oldStacks, oldSizes, rebuilt, ref externalChanged)) continue;
            bool isCursor = inv.ClassName == GlobalConstants.mousecursorInvClassName;
            if (isCursor) cursorInv = inv;
            var changes = new List<SlotChange>();
            int n = Math.Min(inv.Count, oldStacks.Length);
            for (int i = 0; i < n; i++)
            {
                // A trader's goods, buying cart and wanted items are price tags, not items anyone holds: adding to the
                // cart puts nothing in. The trade itself is recorded on its own (TradePostfix).
                if (inv[i] is ItemSlotTrade) continue;
                // The crafting grid's output is a preview of what the recipe would make, not items anyone holds:
                // it appears and vanishes as ingredients are moved. Taking from it is recorded by CaptureCrafting.
                if (inv[i] is ItemSlotCraftingOutput) continue;
                ItemStack? now = inv[i]?.Itemstack;
                ItemStack? before = oldStacks[i];
                int nowSize = now?.StackSize ?? 0;
                int beforeSize = oldSizes[i];
                if (ReferenceEquals(now, before) && nowSize == beforeSize) continue;

                if (before != null && now != null && (ReferenceEquals(before, now) || now.Equals(world, before, GlobalConstants.IgnoredStackAttributes)))
                {
                    if (nowSize != beforeSize) changes.Add(Change(inv, i, now, nowSize - beforeSize));
                }
                else
                {
                    if (before != null && beforeSize > 0) changes.Add(Change(inv, i, before, -beforeSize));
                    if (now != null && nowSize > 0) changes.Add(Change(inv, i, now, nowSize));
                }
            }
            if (changes.Count > 0) changed.Add((inv, isCursor, changes));
        }

        // A craft is recorded on its own: leave out the grid and the crafted items where they arrived
        if (crafted != null && RemoveCrafted(changed, crafted)) cursorOrigins[player.PlayerUID] = new CursorOrigin { From = "crafted" };

        foreach (var (inv, isCursor, changes) in changed)
        {
            if (inv is InventoryBasePlayer)
            {
                (isCursor ? cursor : own).AddRange(changes);
                continue;
            }

            externalChanged = true;
            var deltas = new List<Delta>();
            foreach (var c in changes) Add(deltas, c.Stack, c.Quantity, world);
            deltas.RemoveAll(d => d.Quantity == 0);
            if (deltas.Count > 0) RecordExternal(player, inv, deltas, snap.Entities.GetValueOrDefault(inv), snap.Blocks.TryGetValue(inv, out var b) ? b : null);
        }

        // Containers the interaction created (a new ground storage pile): everything in them was put there
        foreach (var pos in snap.Watch)
        {
            if (rebuilt.Any(p => p.Equals(pos))) continue;
            if (ContainerAt(pos) is not { } inv || Skip(inv) || snap.Inventories.Any(x => ReferenceEquals(x.Inv, inv))) continue;
            if (RecordSetDown(snap, pos, inv))
            {
                externalChanged = true;
                continue;
            }
            var deltas = new List<Delta>();
            for (int i = 0; i < inv.Count; i++)
            {
                if (inv[i]?.Itemstack is { StackSize: > 0 } s) Add(deltas, s, s.StackSize, world);
            }
            if (deltas.Count == 0) continue;
            var (code, stack) = BlockAt(pos);
            RecordExternal(player, inv, deltas, null, (pos, code, stack));
            externalChanged = true;
        }

        if (snap.Interaction)
        {
            if (RecordTakenWhole(snap, own.Concat(cursor).ToList())) externalChanged = true;
            // Not a move between the player's own slots: hand the stacks to the frame for vanilla's lines
            if (own.Count > 0 || cursor.Count > 0)
            {
                var deltas = new List<Delta>();
                foreach (var c in own.Concat(cursor)) Add(deltas, c.Stack, c.Quantity, world);
                foreach (var d in deltas) InteractionFrame.NoteOwnChange(d.Stack, d.Quantity);
            }
            return externalChanged;
        }
        if (own.Count == 0 && cursor.Count == 0) return externalChanged;

        // A click on the creative inventory: items taken from it appear in the player's inventory, and items put into
        // it are deleted. A swap does both in one row.
        if (snap.PacketInventory?.ClassName == GlobalConstants.creativeInvClassName)
        {
            if (!config.CaptureCreative)
            {
                cursorOrigins[player.PlayerUID] = new CursorOrigin { From = "creative" };
                return externalChanged;
            }
            var deltas = new List<Delta>();
            foreach (var c in own.Concat(cursor)) Add(deltas, c.Stack, c.Quantity, world);
            var rec = AuditRecord.Create(AuditActions.InventoryCreative).By(player).At(player.Entity).WithTarget("creative");
            int made = 0, deleted = 0;
            foreach (var d in deltas)
            {
                if (d.Quantity > 0)
                {
                    rec.Stack(AuditStackRole.Created, d.Stack, d.Quantity);
                    made += d.Quantity;
                }
                else if (d.Quantity < 0)
                {
                    // Gone for good: the end of the item's trail
                    rec.Stack(AuditStackRole.Consumed, d.Stack, -d.Quantity);
                    deleted -= d.Quantity;
                }
            }
            if (made > 0) cursorOrigins[player.PlayerUID] = new CursorOrigin { From = "creative" };
            else cursorOrigins.Remove(player.PlayerUID);
            if (deleted > 0) rec.WithData("deleted", deleted);
            if (made + deleted > 0) log.Record(rec.Qty(made + deleted));
            return externalChanged;
        }

        // Items taken from or put into a container are recorded on the container's side
        if (externalChanged)
        {
            if (cursor.Count > 0) cursorOrigins[player.PlayerUID] = new CursorOrigin { From = "container" };
            return true;
        }

        if (!config.CapturePlayerInventoryShuffles) return false;

        var from = own.Where(c => c.Quantity < 0).ToList();
        var to = own.Where(c => c.Quantity > 0).ToList();

        if (cursor.Count == 0)
        {
            // Moved directly between slots (shift-click, flips). Without a destination it went to the ground,
            // which the drop capture records.
            if (to.Count > 0) RecordMove(player, Describe(from), to, Describe(to));
            return false;
        }

        cursorOrigins.TryGetValue(player.PlayerUID, out var origin);
        // Placed from the cursor into slots (a swap does both: places, then picks up what was there)
        if (to.Count > 0)
        {
            string source = origin?.From ?? "cursor";
            // Items that came out of a container and were then placed are already recorded as taken (crafted ones as crafted)
            if (source != "container" && source != "creative" && source != "crafted") RecordMove(player, source, to, Describe(to));
        }
        if (from.Count > 0)
        {
            cursorOrigins[player.PlayerUID] = new CursorOrigin { From = Describe(from) };
        }
        else if (cursorInv != null && cursorInv[0]?.Itemstack == null)
        {
            cursorOrigins.Remove(player.PlayerUID);
        }
        return false;
    }

    /// <summary>
    /// A block that replaced its inventory object during the action but is still the same block (Immersive Modular
    /// Backpacks, when something is attached to a placed bag): only what differs was put in or taken out, not all the
    /// new one holds.
    /// </summary>
    private bool RecordRebuilt(Snapshot snap, IInventory inv, ItemStack?[] oldStacks, int[] oldSizes, List<BlockPos> rebuilt, ref bool changed)
    {
        if (!snap.Blocks.TryGetValue(inv, out var before)) return false;
        if (ContainerAt(before.Pos) is not { } now || ReferenceEquals(now, inv) || Skip(now)) return false;
        if (sapi.World.BlockAccessor.GetBlock(before.Pos).Code?.ToString() != before.Code) return false;
        rebuilt.Add(before.Pos);
        var deltas = new List<Delta>();
        for (int i = 0; i < oldStacks.Length; i++)
        {
            if (oldStacks[i] is { } s && oldSizes[i] > 0) Add(deltas, s, -oldSizes[i], sapi.World);
        }
        for (int i = 0; i < now.Count; i++)
        {
            if (now[i]?.Itemstack is { StackSize: > 0 } s) Add(deltas, s, s.StackSize, sapi.World);
        }
        deltas.RemoveAll(d => d.Quantity == 0);
        if (deltas.Count > 0)
        {
            RecordExternal(snap.Player, now, deltas, null, before);
            changed = true;
        }
        return true;
    }

    private static bool SameItem(ItemStack? a, ItemStack? b)
        => a?.Collectible?.Code != null && a.Class == b?.Class && a.Collectible.Code.Equals(b.Collectible?.Code);

    /// <summary>
    /// The held item was set down as a container block that gives that item back, without the game's place event (a
    /// backpack with Immersive Modular Backpacks): one "Put on ground" row with the item itself. What is in the
    /// container came along in it and wasn't put in there.
    /// </summary>
    private bool RecordSetDown(Snapshot snap, BlockPos pos, IInventory inv)
    {
        if (snap.Held is not { } held || IsPile(sapi.World.BlockAccessor.GetBlockEntity(pos))) return false;
        // Read now, not when the block was set: the mod fills in the block entity after that
        var (code, pick) = BlockAt(pos);
        if (code == null || AuditActions.IsOnGround(code) || !SameItem(pick, held)) return false;
        // In survival the held stack may be used up by now: one of it
        var record = AuditRecord.Create(AuditActions.GroundPut).By(snap.Player).At(pos).WithTarget(code).Qty(1)
            .Stack(AuditStackRole.Put, held, 1).Contents(inv);
        log.Record(CaptureBlocks.MarkCreative(record, snap.Player));
        return true;
    }

    /// <summary>
    /// A right-clicked container block that is gone, and the item it stood for is now with the player: they took it
    /// back whole, with what is in it. Blocks with vanilla's pickup behavior are left to its "Took ... from Ground" line.
    /// </summary>
    private bool RecordTakenWhole(Snapshot snap, List<SlotChange> own)
    {
        bool any = false;
        foreach (var (inv, stacks, sizes) in snap.Inventories)
        {
            if (!snap.Blocks.TryGetValue(inv, out var before) || before.Code == null || AuditActions.IsOnGround(before.Code)) continue;
            if (sapi.World.BlockAccessor.GetBlock(before.Pos).Id != 0) continue;
            if (CaptureBlocks.IsSetDown(sapi.World.GetBlock(new AssetLocation(before.Code)))) continue;
            var same = own.Where(c => SameItem(c.Stack, before.Stack)).ToList();
            if (same.Sum(c => c.Quantity) <= 0)
            {
                // No room for it: it fell on the ground, as if the block was broken
                if (DroppedAt(before.Pos, before.Stack) is not { } dropped) continue;
                var fell = AuditRecord.Create(AuditActions.BlockBreak).By(snap.Player).At(before.Pos).WithTarget(before.Code).Qty(1)
                    .WithData(InteractionFrame.NoRoomKey, "true").Stack(AuditStackRole.Broken, dropped, 1);
                AddContents(fell, stacks, sizes);
                log.Record(fell);
                continue;
            }
            var record = AuditRecord.Create(AuditActions.GroundTake).By(snap.Player).At(before.Pos).WithTarget(before.Code).Qty(1)
                .WithData("became", "game:air").Stack(AuditStackRole.Taken, same.First(c => c.Quantity > 0).Stack, 1);
            AddContents(record, stacks, sizes);
            log.Record(record);
            any = true;
        }
        return any;
    }

    private static void AddContents(AuditRecord record, ItemStack?[] stacks, int[] sizes)
    {
        for (int i = 0; i < stacks.Length; i++)
        {
            if (sizes[i] > 0) record.Stack(AuditStackRole.Contents, stacks[i], sizes[i]);
        }
    }

    /// <summary>The item's stack when it was dropped at the block just now.</summary>
    private ItemStack? DroppedAt(BlockPos pos, ItemStack? item)
    {
        long now = sapi.World.ElapsedMilliseconds;
        var found = sapi.World.GetNearestEntity(pos.ToVec3d().Add(0.5, 0.5, 0.5), 1, 1,
            e => e is EntityItem i && SameItem(i.Itemstack, item) && now - i.itemSpawnedMilliseconds < 250);
        return (found as EntityItem)?.Itemstack;
    }

    /// <summary>
    /// Leaves the crafting grid out of the changes, and takes the crafted items off the slots they arrived in (the
    /// cursor first, then the player's own slots, then anything else). True when some arrived on the cursor.
    /// </summary>
    private bool RemoveCrafted(List<(IInventory Inv, bool IsCursor, List<SlotChange> Changes)> changed, CaptureCrafting.Batch crafted)
    {
        changed.RemoveAll(c => c.Inv is InventoryCraftingGrid);
        bool toCursor = false;
        var order = changed.OrderBy(c => c.IsCursor ? 0 : c.Inv is InventoryBasePlayer ? 1 : 2).ToList();
        foreach (var made in crafted.Created)
        {
            int left = made.Quantity;
            // Matched exactly first, then by code (merging into a stack can change attributes such as freshness)
            for (int pass = 0; pass < 2 && left > 0; pass++)
            {
                foreach (var (_, isCursor, changes) in order)
                {
                    foreach (var c in changes)
                    {
                        if (left <= 0) break;
                        if (c.Quantity <= 0) continue;
                        bool same = pass == 0
                            ? c.Stack.Equals(sapi.World, made.Stack, GlobalConstants.IgnoredStackAttributes)
                            : c.Stack.Collectible?.Code != null && c.Stack.Collectible.Code.Equals(made.Stack.Collectible?.Code);
                        if (!same) continue;
                        int take = Math.Min(left, c.Quantity);
                        c.Quantity -= take;
                        left -= take;
                        if (isCursor) toCursor = true;
                    }
                }
            }
        }
        foreach (var (_, _, changes) in changed) changes.RemoveAll(c => c.Quantity == 0);
        changed.RemoveAll(c => c.Changes.Count == 0);
        return toCursor;
    }

    private static SlotChange Change(IInventory inv, int slot, ItemStack stack, int qty) =>
        new() { Inv = inv, Slot = slot, Stack = stack, Quantity = qty };

    private static string Describe(List<SlotChange> changes) =>
        changes.Count == 0 ? "?" : string.Join(", ", changes.Select(c => c.Where).Distinct().Take(4)) + (changes.Count > 4 ? ", ..." : "");

    private void RecordMove(IServerPlayer player, string from, List<SlotChange> moved, string to)
    {
        var rec = AuditRecord.Create(AuditActions.InventoryShuffle).By(player).At(player.Entity)
            .WithTarget(from + " -> " + to).WithData("from", from).WithData("to", to);
        var deltas = new List<Delta>();
        foreach (var c in moved) Add(deltas, c.Stack, Math.Abs(c.Quantity), sapi.World);
        int total = 0;
        foreach (var d in deltas)
        {
            rec.Stack(AuditStackRole.Put, d.Stack, d.Quantity);
            total += d.Quantity;
        }
        log.Record(rec.Qty(total));
    }

    public void Forget(string playerUid) => cursorOrigins.Remove(playerUid);

    private void RecordExternal(IServerPlayer player, IInventory inv, List<Delta> deltas, Entity? entity,
        (BlockPos Pos, string? Code, ItemStack? Stack)? blockBefore = null)
    {
        var pos = (inv as InventoryBase)?.Pos ?? blockBefore?.Pos;
        Block? block = pos != null ? sapi.World.BlockAccessor.GetBlock(pos) : null;
        string? targetCode = block?.Id > 0 ? block.Code?.ToString() : null;

        // The container itself, so the browser can show it next to the items
        ItemStack? containerStack = null;
        string? slotCode = null;
        if (block != null && block.Id > 0)
        {
            try { containerStack = block.OnPickBlock(sapi.World, pos); } catch { /* fall back to the plain block */ }
            containerStack ??= new ItemStack(block);
        }
        else if (blockBefore?.Stack != null)
        {
            // Taking the last item removed the block (ground storage): show it as it was
            targetCode = blockBefore.Value.Code;
            containerStack = blockBefore.Value.Stack;
        }
        else
        {
            // Entity inventories (boat storage, armor stands...) end their id with the entity id
            entity ??= EntityOf(inv);
            if (entity != null)
            {
                targetCode = entity.Code?.ToString();
                containerStack = EntityStack(entity);
                // A container attached to it (a crate on a boat, saddlebags on an elk): that container, and its spot
                if (AttachedSlotOf(inv) is int box && AttachedAt(entity, box) is { } attached)
                {
                    containerStack = attached.Bag ?? containerStack;
                    slotCode = attached.Spot;
                }
            }
        }

        // Ground storage is items set down on the ground, as vanilla calls it, not a container: no container icon
        bool ground = AuditActions.IsOnGround(targetCode);
        if (ground) containerStack = null;

        AuditRecord Make(string action)
        {
            var r = AuditRecord.Create(action).By(player).WithTarget(targetCode ?? inv.InventoryID).WithData("inventory", inv.InventoryID)
                .Stack(AuditStackRole.Container, containerStack, 1);
            if (entity != null)
            {
                r.WithData("entityid", entity.EntityId);
                CaptureDead.AddCorpse(r, entity);
            }
            if (slotCode != null) r.WithData("slot", slotCode);
            return pos != null ? r.At(pos) : entity != null ? r.At(entity) : r.At(player.Entity);
        }

        AuditRecord? taken = null, put = null;
        int takenQty = 0, putQty = 0;
        foreach (var d in deltas)
        {
            if (d.Quantity < 0)
            {
                taken ??= Make(ground ? AuditActions.GroundTake : AuditActions.InventoryTake);
                taken.Stack(AuditStackRole.Taken, d.Stack, -d.Quantity);
                takenQty -= d.Quantity;
            }
            else
            {
                put ??= Make(ground ? AuditActions.GroundPut : AuditActions.InventoryPut);
                put.Stack(AuditStackRole.Put, d.Stack, d.Quantity);
                putQty += d.Quantity;
            }
        }
        if (taken != null) log.Record(taken.Qty(takenQty));
        if (put != null) log.Record(put.Qty(putQty));
    }

    private Entity? EntityOf(IInventory inv)
    {
        string id = inv.InventoryID;
        int dash = id.LastIndexOf('-');
        if (dash < 0 || !long.TryParse(id.AsSpan(dash + 1), out long entityId)) return null;
        return sapi.World.GetEntityById(entityId);
    }

    /// <summary>An item that stands for the entity: the item it is placed with (boats, armor stands), else its creature item.</summary>
    internal static ItemStack? EntityStack(Entity entity)
    {
        var world = entity.World;
        var code = entity.Code;
        if (world == null || code == null) return null;
        Item? item = world.GetItem(code);
        if (item == null || item.Id == 0) item = world.GetItem(new AssetLocation(code.Domain, "creature-" + code.Path));
        return item != null && item.Id != 0 ? new ItemStack(item) : null;
    }

    /// <summary>Class of the inventory vanilla opens for a container attached to an entity ("mountedbaginv-{box}-{entity id}").</summary>
    private const string AttachedInvClass = "mountedbaginv";

    /// <summary>For the inventory of a container attached to an entity: the entity's selection box it sits at.</summary>
    private static int? AttachedSlotOf(IInventory inv)
    {
        if (inv.ClassName != AttachedInvClass) return null;
        string id = inv.InventoryID;
        int first = id.IndexOf('-'), last = id.LastIndexOf('-');
        if (first < 0 || last <= first) return null;
        return int.TryParse(id.AsSpan(first + 1, last - first - 1), out int box) ? box : null;
    }

    /// <summary>
    /// What is attached at an entity's selection box (0-based, as vanilla's attachable behavior counts them): the
    /// item there (a crate, basket, saddlebag), without the contents it carries, and the spot's attachment point code,
    /// which the browser names in the player's language ("Port fore cargo storage", "Front left storage").
    /// </summary>
    internal static (ItemStack? Bag, string Spot)? AttachedAt(Entity entity, int box)
    {
        try
        {
            var boxes = entity.GetBehavior<EntityBehaviorSelectionBoxes>()?.selectionBoxes;
            if (boxes == null || box < 0 || box >= boxes.Length) return null;
            string? spot = boxes[box].AttachPoint?.Code;
            if (string.IsNullOrEmpty(spot)) return null;
            ItemStack? bag = entity.GetBehavior<EntityBehaviorAttachable>()?.GetSlotConfigFromAPName(spot)?.Itemstack;
            return (bag == null ? null : WithoutContents(bag), spot);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A bag's stack as a container icon: its contents are the rows' items, not part of the container.</summary>
    internal static ItemStack WithoutContents(ItemStack bag)
    {
        var copy = bag.Clone();
        copy.StackSize = 1;
        copy.Attributes?.RemoveAttribute("backpack");
        return copy;
    }

    /// <summary>A player opened a container attached to an entity: one "Opened container" row, like a chest's.</summary>
    public static void OpenAttachedPostfix(AttachedContainerWorkspace __instance, ItemSlot bagSlot, int slotIndex, Entity onEntity, EntityAgent byEntity)
    {
        var self = Instance;
        if (self == null || !self.config.CaptureInventory || onEntity?.World?.Side != EnumAppSide.Server) return;
        try
        {
            if (byEntity is not EntityPlayer ep || self.sapi.World.PlayerByUid(ep.PlayerUID) is not IServerPlayer player) return;
            var inv = __instance.WrapperInv;
            if (inv == null || !inv.HasOpened(player)) return;
            var attached = AttachedAt(onEntity, slotIndex);
            var bag = attached?.Bag ?? (bagSlot?.Itemstack is { } s ? WithoutContents(s) : null);
            var rec = AuditRecord.Create(AuditActions.ContainerOpen).By(player).At(onEntity)
                .WithTarget(onEntity.Code?.ToString()).WithData("entityid", onEntity.EntityId).WithData("inventory", inv.InventoryID)
                .Stack(AuditStackRole.Container, bag, 1);
            if (attached?.Spot is { } spot) rec.WithData("slot", spot);
            self.log.Record(rec);
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] attached container open capture failed: {0}", e.Message);
        }
    }

    private static void Add(List<Delta> list, ItemStack stack, int qty, IWorldAccessor world)
    {
        foreach (var d in list)
        {
            if (d.Stack.Equals(world, stack, GlobalConstants.IgnoredStackAttributes))
            {
                d.Quantity += qty;
                return;
            }
        }
        // Clone so later in-place changes to the live stack don't alter what we record
        list.Add(new Delta { Stack = stack.Clone(), Quantity = qty });
    }

    // ---- Harmony patches (static, forward to the instance) ----

    public static void PacketPrefix(IPlayer byPlayer, InventoryBase ___inv, out Snapshot? __state)
    {
        __state = null;
        var self = Instance;
        if (self == null || !self.config.CaptureInventory) return;
        // Crafts this packet makes are one row, and the diff leaves out what they explain
        CaptureCrafting.BeginBatch();
        try
        {
            if (byPlayer is IServerPlayer sp) __state = self.TakeSnapshot(sp, ___inv);
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] inventory snapshot failed: {0}", e.Message);
        }
    }

    public static void PacketPostfix(Snapshot? __state)
    {
        var self = Instance;
        if (self == null || !self.config.CaptureInventory) return;
        var crafted = CaptureCrafting.EndBatch();
        if (__state == null) return;
        try
        {
            self.Diff(__state, crafted);
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] inventory diff failed: {0}", e.Message);
        }
    }

    public static void InteractPrefix(Packet_Client packet, object client, out Snapshot? __state)
    {
        __state = null;
        var self = Instance;
        if (self == null || InteractionFrame.IsOpen) return;
        try
        {
            var player = ConnectedClients.PlayerOf(client);
            var p = packet?.EntityInteraction;
            // Attacks don't move items; skip the snapshot for them
            if (player == null || p == null || p.MouseButton == 0) return;
            Entity? entity = self.sapi.World.GetEntityById(p.EntityId);
            if (entity == null) return;
            Snapshot? snap = null;
            try { if (self.config.CaptureInventory) snap = self.TakeSnapshot(player, null, entity); }
            catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] entity interaction snapshot failed: {0}", e.Message); }
            snap ??= new Snapshot { Player = player, Empty = true };
            snap.Interaction = true;
            // Last, so a state is always returned to end the frame
            // The selection box clicked (1-based, 0 is the body) says which attached container the items went into
            snap.OwnsFrame = InteractionFrame.Begin(self.log, self.sapi.World, player.PlayerUID, null, entity, p.SelectionBoxIndex - 1);
            __state = snap;
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] entity interaction snapshot failed: {0}", e.Message);
        }
    }

    public static void EntityInteractFinalizer(Snapshot? __state)
    {
        if (__state == null) return;
        try
        {
            if (!__state.Empty && Instance is { } self && self.config.CaptureInventory) self.Diff(__state);
        }
        catch (Exception e) { Instance?.sapi.Logger.Debug("[auditmanager] entity interaction diff failed: {0}", e.Message); }
        finally
        {
            if (__state.OwnsFrame) InteractionFrame.End();
        }
    }

    /// <summary>
    /// Snapshots the containers at the positions and opens the player's interaction frame. Null inside a frame that
    /// is already open (HandleBlockInteract -> callOnUsingBlock): the outer call covers it.
    /// </summary>
    /// <param name="usedPos">For a block interaction, the block it is about.</param>
    private static Snapshot? BeginBlockSnapshot(IServerPlayer player, BlockPos? usedPos, params BlockPos?[] positions)
    {
        var self = Instance;
        if (self == null || InteractionFrame.IsOpen) return null;
        Snapshot? snap = null;
        try { if (self.config.CaptureInventory) snap = self.TakeBlockSnapshot(player, positions); }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] block interaction snapshot failed: {0}", e.Message); }
        snap ??= new Snapshot { Player = player, Interaction = true, Empty = true };
        // Last, so a state is always returned to end the frame
        snap.OwnsFrame = InteractionFrame.Begin(self.log, self.sapi.World, player.PlayerUID, usedPos);
        return snap;
    }

    public static void BlockInteractPrefix(Packet_Client packet, object client, out Snapshot? __state)
    {
        __state = null;
        try
        {
            var p = packet?.HandInteraction;
            if (p == null || ConnectedClients.PlayerOf(client) is not { } player) return;
            var pos = new BlockPos(p.X, p.Y, p.Z);
            __state = BeginBlockSnapshot(player, pos, pos);
        }
        catch (Exception e) { Instance?.sapi.Logger.Debug("[auditmanager] block interaction snapshot failed: {0}", e.Message); }
    }

    public static void UsingBlockPrefix(object player, BlockSelection blockSel, out Snapshot? __state)
    {
        __state = null;
        try
        {
            if (player is IServerPlayer sp && blockSel?.Position != null) __state = BeginBlockSnapshot(sp, null, blockSel.Position);
        }
        catch (Exception e) { Instance?.sapi.Logger.Debug("[auditmanager] block interaction snapshot failed: {0}", e.Message); }
    }

    public static void HeldUsePrefix(ItemSlot slot, EntityAgent byEntity, BlockSelection blockSel, out Snapshot? __state)
    {
        __state = null;
        try
        {
            if (blockSel?.Position == null || byEntity?.World?.Side != EnumAppSide.Server || Instance is not { } self) return;
            if (byEntity is not EntityPlayer ep || self.sapi.World.PlayerByUid(ep.PlayerUID) is not IServerPlayer player) return;
            // The targeted block, and the one in front of it where a new pile or placed item would go
            __state = BeginBlockSnapshot(player, null, blockSel.Position, blockSel.Face == null ? null : blockSel.Position.AddCopy(blockSel.Face));
            if (__state != null) __state.Held = slot?.Itemstack;
        }
        catch (Exception e) { Instance?.sapi.Logger.Debug("[auditmanager] held use snapshot failed: {0}", e.Message); }
    }

    /// <summary>The held stack and what the player wore when a held item use began.</summary>
    public sealed class EquipState
    {
        public IServerPlayer Player = null!;
        public ItemSlot Hand = null!;
        public ItemStack Held = null!;
        public IInventory Worn = null!;
        public ItemStack?[] Before = null!;
    }

    /// <summary>
    /// In a class of its own: Harmony shares <c>__state</c> between one class's patches on a method, and
    /// <see cref="HeldUsePrefix"/> is on the same one with another type.
    /// </summary>
    private static class EquipPatches
    {
        public static void Prefix(ItemSlot slot, EntityAgent byEntity, EnumHandInteract useType, out EquipState? __state)
        {
            __state = null;
            if (useType != EnumHandInteract.HeldItemInteract || byEntity?.World?.Side != EnumAppSide.Server || slot?.Itemstack is not { } held) return;
            if (Instance is not { } self || !self.config.CaptureInventory || !self.config.CapturePlayerInventoryShuffles) return;
            try
            {
                if (byEntity is not EntityPlayer ep || self.sapi.World.PlayerByUid(ep.PlayerUID) is not IServerPlayer player) return;
                if (player.InventoryManager?.GetOwnInventory(GlobalConstants.characterInvClassName) is not { } worn || ReferenceEquals(slot.Inventory, worn)) return;
                var before = new ItemStack?[worn.Count];
                for (int i = 0; i < before.Length; i++) before[i] = worn[i]?.Itemstack;
                __state = new EquipState { Player = player, Hand = slot, Held = held, Worn = worn, Before = before };
            }
            catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] equip snapshot failed: {0}", e.Message); }
        }

        /// <summary>
        /// The held stack itself is now worn: one move row, like the same swap made in the inventory window. What was worn
        /// in that slot went to the hand and is on the row too.
        /// </summary>
        public static void Finalizer(EquipState? __state)
        {
            if (__state == null || Instance is not { } self) return;
            try
            {
                var (hand, held, worn) = (__state.Hand, __state.Held, __state.Worn);
                if (hand.Inventory == null || ReferenceEquals(hand.Itemstack, held)) return;
                for (int i = 0; i < __state.Before.Length && i < worn.Count; i++)
                {
                    if (!ReferenceEquals(worn[i]?.Itemstack, held) || ReferenceEquals(__state.Before[i], held)) continue;
                    int handSlot = hand.Inventory.GetSlotId(hand);
                    var from = new List<SlotChange> { Change(hand.Inventory, handSlot, held, -held.StackSize) };
                    var to = new List<SlotChange> { Change(worn, i, held, held.StackSize) };
                    if (__state.Before[i] is { } old && ReferenceEquals(hand.Itemstack, old))
                    {
                        from.Add(Change(worn, i, old, -old.StackSize));
                        to.Add(Change(hand.Inventory, handSlot, old, old.StackSize));
                    }
                    self.RecordMove(__state.Player, Describe(from), to, Describe(to));
                    return;
                }
            }
            catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] equip capture failed: {0}", e.Message); }
        }
    }

    public static void BlockFinalizer(Snapshot? __state)
    {
        if (__state == null) return;
        try
        {
            if (!__state.Empty && Instance is { } self && self.config.CaptureInventory) self.Diff(__state);
        }
        catch (Exception e) { Instance?.sapi.Logger.Debug("[auditmanager] block interaction diff failed: {0}", e.Message); }
        finally
        {
            // A block interaction the player is still holding (harvesting a bush) keeps its "Used block" row pending
            if (__state.OwnsFrame) InteractionFrame.End(__state.Player.Entity?.Controls?.HandUse == EnumHandInteract.BlockInteract);
        }
    }

    public static void CreatePostfix(Packet_Client packet, object client)
    {
        var self = Instance;
        if (self == null || !self.config.CaptureCreative) return;
        try
        {
            var player = ConnectedClients.PlayerOf(client);
            var p = packet?.CreateItemstack;
            if (player == null || p == null || player.WorldData.CurrentGameMode != EnumGameMode.Creative) return;
            var inv = player.InventoryManager.GetInventory(p.TargetInventoryId);
            var stack = inv?[p.TargetSlot]?.Itemstack;
            if (stack == null) return;
            self.log.Record(AuditRecord.Create(AuditActions.InventoryCreative).By(player).At(player.Entity)
                .WithTarget("creative").Qty(stack.StackSize).Stack(AuditStackRole.Created, stack));
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] creative capture failed: {0}", e.Message);
        }
    }

    // ---- Trades ----

    public sealed class TradeState
    {
        public IServerPlayer Player = null!;
        public Entity? Trader;
        /// <summary>The buying cart: what the player gets if the trade goes through.</summary>
        public readonly List<ItemStack> Bought = new();
        /// <summary>The selling cart: what the player offered, and how much of it there was.</summary>
        public readonly List<(ItemSlot Slot, ItemStack Stack, int Size)> Selling = new();
        public bool OwnsFrame;
    }

    private static readonly FieldInfo? TraderField = AccessTools.Field(typeof(InventoryTrader), "traderEntity");

    public static void TradePrefix(InventoryTrader __instance, IPlayer buyingPlayer, out TradeState? __state)
    {
        __state = null;
        var self = Instance;
        if (self == null || __instance?.Api?.Side != EnumAppSide.Server || buyingPlayer is not IServerPlayer player) return;
        try
        {
            var state = new TradeState { Player = player, Trader = TraderField?.GetValue(__instance) as Entity };
            if (self.config.CaptureInventory)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (__instance.GetBuyingCartSlot(i)?.Itemstack is { StackSize: > 0 } bought) state.Bought.Add(bought.Clone());
                    if (__instance.GetSellingCartSlot(i) is { Itemstack: { StackSize: > 0 } offered } slot) state.Selling.Add((slot, offered.Clone(), offered.StackSize));
                }
            }
            // The trade's row and vanilla's line for it are merged (InteractionFrame)
            state.OwnsFrame = InteractionFrame.Begin(self.log, self.sapi.World, player.PlayerUID);
            __state = state;
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] trade snapshot failed: {0}", e.Message); }
    }

    public static void TradePostfix(EnumTransactionResult __result, TradeState? __state)
    {
        if (__state == null || __result != EnumTransactionResult.Success || Instance is not { } self || !self.config.CaptureInventory) return;
        try
        {
            var rec = AuditRecord.Create(AuditActions.Trade).By(__state.Player);
            if (__state.Trader is { } trader)
            {
                rec.At(trader).WithTarget(trader.Code?.ToString()).WithData("entityid", trader.EntityId).WithData("trader", trader.GetName());
                rec.Stack(AuditStackRole.Container, EntityStack(trader), 1);
            }
            else
            {
                rec.At(__state.Player.Entity);
            }
            int total = 0;
            foreach (var bought in __state.Bought)
            {
                rec.Stack(AuditStackRole.Bought, bought);
                total += bought.StackSize;
            }
            foreach (var (slot, offered, size) in __state.Selling)
            {
                int sold = size - (slot.Itemstack?.StackSize ?? 0);
                if (sold <= 0) continue;
                rec.Stack(AuditStackRole.Sold, offered, sold);
                total += sold;
            }
            self.log.Record(rec.Qty(total));
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] trade capture failed: {0}", e.Message); }
    }

    public static void TradeFinalizer(TradeState? __state)
    {
        if (__state?.OwnsFrame == true) InteractionFrame.End();
    }

    public void Dispose()
    {
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

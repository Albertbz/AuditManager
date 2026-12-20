using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// What players do with the CarryOn mod (when it is installed). CarryOn changes the world directly, so none of this
/// goes through the block or inventory events; without this capture a chest that is carried away only shows as
/// CarryOn's text line, or not at all.
/// <list type="bullet">
/// <item>Blocks picked up whole and placed down (<see cref="AuditActions.CarryPickup"/>, <see cref="AuditActions.CarryPlace"/>),
/// with their contents and the signs on them, also when CarryOn places them as an entity (racks, boats) or picks one
/// up again.</item>
/// <item>A carried block let go of on death or damage (<see cref="AuditActions.CarryDrop"/>): placed where it fell, put
/// into ground storage, left as an entity, dropped as items, spilled or destroyed.</item>
/// <item>Carried blocks put on or taken off an entity (a chest on a boat) and into or out of a block's slot (a barrel
/// on a rack): put/take rows like vanilla's, with the entity or block as the container.</item>
/// <item>Bags carried off and onto ground storage, and stowed in the backpack.</item>
/// </list>
/// <para>
/// CarryOn's own types are never referenced at compile time: its services are found by name and patched, so this
/// mod loads the same with or without it, and only logs a warning when a newer CarryOn renamed what is patched
/// (its text lines are then recorded as before). Each carry runs in an <see cref="InteractionFrame"/>, so CarryOn's
/// log line for it merges into the structured row (one action, one row).
/// </para>
/// <para>
/// The rows keep the block's identity for follow (see <see cref="AuditTrail"/>): the pickup takes the block
/// (<see cref="AuditStackRole.Carried"/>) and its contents off its spot into the player's hands, and every way it
/// leaves the hands puts them into the next holder.
/// </para>
/// </summary>
internal sealed class CaptureCarryOn : IDisposable
{
    public const string ModId = "carryon";

    private const string PickupService = "CarryOn.Common.Services.CarryPickupService";
    private const string PlacementService = "CarryOn.Common.Services.CarryPlacementService";
    private const string DropService = "CarryOn.Common.Services.CarryDropService";
    private const string AttachBehavior = "CarryOn.Common.Behaviors.EntityBehaviorAttachableCarryable";
    private const string Transfer = "CarryOn.Common.Logic.TransferLogic";
    private const string ServerHandler = "CarryOn.Common.Handlers.CarryHandlers.CarryServerHandler";
    private const string Spawner = "CarryOn.Utility.EntityHandlerSpawner";

    /// <summary>A row's data key saying CarryOn did it (attach, detach, put, take, pickup, place, stow): its line merges into the row.</summary>
    public const string DataKey = ModId;
    /// <summary>A row whose real position is the one in CarryOn's line (where ground storage took the bag).</summary>
    public const string PositionFromLine = "carryonat";

    internal static CaptureCarryOn? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    // CarryOn's models and its carry manager, read by reflection
    private PropertyInfo? carriedStack, carriedData, carriedAttached, attachedStack;
    private PropertyInfo? contextCarried, contextDropped;
    private MethodInfo? getCarried;
    private object? handsSlot;
    private object? manager;

    /// <summary>What a carry patch keeps from its prefix to its postfix and finalizer.</summary>
    public sealed class State
    {
        public bool Framed;
        public AuditRecord? Record;
        /// <summary>A detach: its row was read in the prefix (<see cref="Record"/>, null when the slot was empty).</summary>
        public bool Detach;
        /// <summary>The drop this patch started (<see cref="currentDrop"/>).</summary>
        public bool OwnsDrop;
        public bool OwnsWatch;
        public ItemStack? Stack;
        public string? Code;
        public long EntityId;
        public BlockPos? Pos;
    }

    /// <summary>
    /// The carried block being let go of on this thread: <see cref="DropCarriedBlockPrefix"/> starts it as dropped
    /// where the player was, and what CarryOn then does with it (places it, makes it an entity, puts it into ground
    /// storage, spills it) replaces it. Stored when the drop ends.
    /// </summary>
    [ThreadStatic] private static AuditRecord? currentDrop;
    /// <summary>Entities spawned on this thread while CarryOn turns a carried block into one.</summary>
    [ThreadStatic] private static List<Entity>? spawnWatch;

    public static bool Present(ICoreAPI api) => api.ModLoader.IsModEnabled(ModId);

    public CaptureCarryOn(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        Type? carried = AccessTools.TypeByName("CarryOn.API.Common.Models.CarriedBlock");
        if (carried != null)
        {
            carriedStack = AccessTools.Property(carried, "ItemStack");
            carriedData = AccessTools.Property(carried, "BlockEntityData");
            carriedAttached = AccessTools.Property(carried, "AttachedBlocks");
        }
        Type? attached = AccessTools.TypeByName("CarryOn.API.Common.Models.AttachedCarriedBlock");
        if (attached != null) attachedStack = AccessTools.Property(attached, "ItemStack");
        Type? context = AccessTools.TypeByName("CarryOn.API.Common.Models.EntitySpawnContext");
        if (context != null)
        {
            contextCarried = AccessTools.Property(context, "CarriedBlock");
            contextDropped = AccessTools.Property(context, "Dropped");
        }
        Type? managerType = AccessTools.TypeByName("CarryOn.API.Common.Interfaces.ICarryManager");
        Type? slotType = AccessTools.TypeByName("CarryOn.API.Common.Models.CarrySlot");
        if (managerType != null && slotType != null)
        {
            getCarried = AccessTools.Method(managerType, "GetCarried", new[] { typeof(Entity), slotType });
            handsSlot = Enum.ToObject(slotType, 0);
        }

        // Picking up and placing down blocks
        Type? pickup = AccessTools.TypeByName(PickupService);
        MethodInfo? tryPickUp = pickup == null ? null : AccessTools.GetDeclaredMethods(pickup)
            .Where(m => m.Name == "TryPickUp" && m.ReturnType == typeof(bool) && m.GetParameters().Any(p => p.ParameterType.IsByRef)
                && HasParams(m, ("entity", typeof(Entity)), ("pos", typeof(BlockPos))))
            .OrderByDescending(m => m.GetParameters().Length).FirstOrDefault();
        Patch(harmony, tryPickUp, nameof(PickupPrefix), nameof(PickupPostfix), "picking blocks up");

        Type? placement = AccessTools.TypeByName(PlacementService);
        Patch(harmony, Method(placement, "FinalizePlacedBlock", ("world", typeof(IWorldAccessor)), ("entity", typeof(Entity)),
            ("carriedBlock", null), ("position", typeof(BlockPos)), ("dropped", typeof(bool))), nameof(PlacePrefix), nameof(PlacePostfix), "placing carried blocks");

        // Carried blocks that become entities (racks, boats, a dropped carried block) and are picked up again
        sapi.Event.OnEntitySpawn += OnEntitySpawn;
        Patch(harmony, Method(AccessTools.TypeByName(Spawner), "TrySpawn", ("entity", typeof(Entity)), ("context", null)),
            nameof(SpawnPrefix), nameof(SpawnPostfix), "carried blocks placed as entities", nameof(SpawnFinalizer));
        Patch(harmony, Method(AccessTools.TypeByName(ServerHandler), "TryPickupFromEntityGeneric", ("player", typeof(IServerPlayer)), ("entity", typeof(Entity))),
            nameof(EntityPickupPrefix), nameof(EntityPickupPostfix), "picking up carried entities");

        // Letting go of a carried block: one drop, whatever becomes of it
        Type? drop = AccessTools.TypeByName(DropService);
        Patch(harmony, Method(drop, "DropCarriedBlock", ("entity", typeof(Entity)), ("carriedBlock", null)),
            nameof(DropCarriedBlockPrefix), null, "dropping carried blocks", nameof(DropFinalizer));
        Patch(harmony, Method(drop, "DropBlockAsEntityOrItem", ("carriedBlock", null), ("centerBlock", typeof(BlockPos)), ("entity", typeof(Entity))),
            nameof(DropPrefix), null, "dropping carried blocks as items", nameof(DropFinalizer));
        Patch(harmony, Method(drop, "FinishGroundStorageDrop", ("entity", typeof(Entity)), ("carriedBlock", null), ("pos", typeof(BlockPos))),
            null, nameof(GroundDropPostfix), "dropping carried items into ground storage");
        Patch(harmony, Method(drop, "DropCarriedBagContents", ("entity", typeof(Entity)), ("carriedBlock", null), ("centerBlock", typeof(BlockPos))),
            null, nameof(SpillPostfix), "spilling dropped bags");
        Patch(harmony, Method(drop, "DropAsItemEntity", ("carriedBlock", null), ("entity", typeof(Entity))),
            null, nameof(ItemDropPostfix), "dropping carried items");

        // A carried block put on (or taken off) a boat, cart or animal: CarryOn moves it into the entity's attachable slot
        Type? attach = AccessTools.TypeByName(AttachBehavior);
        (string, Type?)[] attachParams = { ("entity", typeof(Entity)), ("slotIndex", typeof(int)), ("player", typeof(IPlayer)) };
        Patch(harmony, Method(attach, "TryAttach", attachParams), nameof(AttachPrefix), nameof(AttachPostfix), "attaching carried blocks to entities");
        Patch(harmony, Method(attach, "TryDetach", attachParams), nameof(DetachPrefix), nameof(AttachPostfix), "detaching blocks from entities");

        // A carried block put into (taken out of) a block's slot: a barrel on a rack
        Type? transfer = AccessTools.TypeByName(Transfer);
        Patch(harmony, Method(transfer, "TryPutCarryable", ("player", typeof(IPlayer)), ("message", null)),
            nameof(TransferPutPrefix), nameof(TransferPostfix), "putting carried blocks into blocks");
        Patch(harmony, Method(transfer, "TryTakeCarryable", ("player", typeof(IPlayer)), ("message", null)),
            nameof(TransferTakePrefix), nameof(TransferPostfix), "taking carried blocks out of blocks");

        // Bags: carried off and onto ground storage, and stowed in the backpack
        Patch(harmony, Method(pickup, "TryPickUpGroundStorageBag", ("entity", typeof(Entity)), ("selection", typeof(BlockSelection))),
            nameof(BagPickupPrefix), nameof(BagPickupPostfix), "picking bags up from ground storage");
        Patch(harmony, Method(placement, "TryPlaceDownGroundStorableItem", ("playerEntity", typeof(EntityPlayer)), ("carriedBlock", null), ("selection", typeof(BlockSelection))),
            nameof(BagPlacePrefix), nameof(BagPlacePostfix), "placing bags into ground storage");
        Patch(harmony, Method(pickup, "TryStoreBagInBackpack", ("entity", typeof(Entity))),
            nameof(StowPrefix), nameof(StowPostfix), "stowing bags in the backpack");
    }

    #region Setup

    /// <summary>The type's method of that name, if it has these parameters (by name and, when given, type).</summary>
    private static MethodInfo? Method(Type? type, string name, params (string Name, Type? Type)[] wanted)
    {
        if (type == null) return null;
        var m = AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name && HasParams(m, wanted))
            .OrderByDescending(m => m.GetParameters().Length).FirstOrDefault();
        return m;
    }

    /// <summary>The method has these parameters, by name and (when given) type.</summary>
    private static bool HasParams(MethodInfo m, params (string Name, Type? Type)[] wanted)
    {
        var ps = m.GetParameters();
        return wanted.All(w => ps.Any(p => p.Name == w.Name && (w.Type == null || p.ParameterType == w.Type)));
    }

    private void Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string what, string finalizer = nameof(Finalizer))
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] CarryOn is installed but its method for {0} was not found (another CarryOn version?); "
                + "those carries are recorded from CarryOn's log line only.", what);
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureCarryOn), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureCarryOn), postfix),
                finalizer: prefix == null ? null : new HarmonyMethod(typeof(CaptureCarryOn), finalizer));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch CarryOn for {0}: {1}", what, e.Message);
        }
    }

    #endregion

    #region CarryOn's data

    /// <summary>What the entity carries in its hands, as CarryOn's CarriedBlock (null when nothing).</summary>
    private object? CarriedInHands(Entity? entity)
    {
        if (entity == null || getCarried == null) return null;
        try
        {
            if (manager == null)
            {
                var lib = sapi.ModLoader.GetModSystem("CarryOn.CarryOnLib.CarryOnLibSystem");
                manager = lib == null ? null : AccessTools.Property(lib.GetType(), "CarryManager")?.GetValue(lib);
                if (manager == null) return null;
            }
            return getCarried.Invoke(manager, new[] { entity, handsSlot });
        }
        catch
        {
            return null;
        }
    }

    private ItemStack? StackOf(object? carried) => carried == null ? null : carriedStack?.GetValue(carried) as ItemStack;
    private ITreeAttribute? DataOf(object? carried) => carried == null ? null : carriedData?.GetValue(carried) as ITreeAttribute;

    /// <summary>The blocks attached to the carried one (signs), as stacks.</summary>
    private IEnumerable<ItemStack> AttachedOf(object? carried)
    {
        if (carried == null || carriedAttached?.GetValue(carried) is not IEnumerable list || attachedStack == null) yield break;
        foreach (object? a in list)
        {
            if (a != null && attachedStack.GetValue(a) is ItemStack s) yield return s;
        }
    }

    /// <summary>The carried block's stack and the contents in its block entity data, with these roles.</summary>
    private AuditRecord WithCarried(AuditRecord record, object? carried, AuditStackRole role, AuditStackRole contentsRole)
    {
        var stack = StackOf(carried);
        record.Stack(role, stack, 1);
        if (DataOf(carried) is { } data) AddContents(record, data, contentsRole, sapi.World);
        // The signs on it go wherever it goes
        foreach (var s in AttachedOf(carried)) record.Stack(role, s, 1);
        return record;
    }

    #endregion

    /// <summary>The server player doing the carry, when it is one and the capture is on.</summary>
    private IServerPlayer? Actor(Entity? entity)
    {
        if (!config.CaptureCarryOn || entity?.World?.Side != EnumAppSide.Server) return null;
        return (entity as EntityPlayer)?.Player as IServerPlayer;
    }

    private bool Begin(IServerPlayer player) => InteractionFrame.Begin(log, sapi.World, player.PlayerUID);

    private void Fail(string what, Exception e) => sapi.Logger.Debug("[auditmanager] {0} capture failed: {1}", what, e.Message);

    /// <summary>Opens the frame of a carry by <paramref name="entity"/>, or null when it isn't a player's (or the capture is off).</summary>
    private static State? Start(Entity? entity, System.Func<CaptureCarryOn, IServerPlayer, State>? init = null)
    {
        if (Instance is not { } self || self.Actor(entity) is not { } player) return null;
        try
        {
            var state = init?.Invoke(self, player) ?? new State();
            state.Framed = self.Begin(player);
            return state;
        }
        catch (Exception e)
        {
            self.Fail("carry", e);
            return null;
        }
    }

    private static void Guard(string what, Action<CaptureCarryOn> act)
    {
        if (Instance is not { } self) return;
        try { act(self); }
        catch (Exception e) { self.Fail(what, e); }
    }

    public static void Finalizer(State? __state)
    {
        if (__state?.Framed == true) InteractionFrame.End();
    }

    #region Pickup and placement

    public static void PickupPrefix(Entity entity, BlockPos pos, out State? __state)
    {
        // Read before CarryOn takes the block: its stack, contents and block entity data are still there
        __state = pos == null ? null : Start(entity, (self, player) => new State { Record = self.BlockRecord(AuditActions.CarryPickup, AuditStackRole.Carried, player, pos.Copy()) });
    }

    public static void PickupPostfix(bool __result, Entity entity, State? __state)
    {
        if (!__result || __state?.Record is not { } record) return;
        Guard("carry pickup", self =>
        {
            // The signs on it came along
            foreach (var s in self.AttachedOf(self.CarriedInHands(entity))) record.Stack(AuditStackRole.Carried, s, 1);
            self.log.Record(record);
        });
    }

    public static void PlacePrefix(Entity entity, out State? __state) => __state = Start(entity);

    public static void PlacePostfix(Entity entity, object carriedBlock, BlockPos position, bool dropped, State? __state)
    {
        if (__state == null || position == null) return;
        Guard("carry place", self =>
        {
            // The block entity data is restored by now: the contents are the ones it arrived with
            var record = self.BlockRecord(dropped ? AuditActions.CarryDrop : AuditActions.CarryPlace, AuditStackRole.Placed, self.Actor(entity)!, position.Copy());
            foreach (var s in self.AttachedOf(carriedBlock)) record.Stack(AuditStackRole.Placed, s, 1);
            if (dropped) record.WithData("outcome", "placed");
            self.Finish(record, dropped);
        });
    }

    /// <summary>Stores the row, or for a drop in progress makes it what became of the dropped block.</summary>
    private void Finish(AuditRecord record, bool dropped)
    {
        if (dropped && currentDrop != null) currentDrop = record;
        else log.Record(record);
    }

    #endregion

    #region Entities

    private void OnEntitySpawn(Entity entity)
    {
        if (spawnWatch != null && entity is not EntityItem) spawnWatch.Add(entity);
    }

    public static void SpawnPrefix(Entity entity, out State? __state)
    {
        __state = Start(entity);
        if (__state != null && spawnWatch == null)
        {
            spawnWatch = new List<Entity>();
            __state.OwnsWatch = true;
        }
    }

    public static void SpawnPostfix(bool __result, Entity entity, object context, State? __state)
    {
        if (!__result || __state == null || spawnWatch is not { Count: > 0 } spawned) return;
        Guard("carry entity", self =>
        {
            var made = spawned[^1];
            object? carried = self.contextCarried?.GetValue(context);
            bool dropped = self.contextDropped?.GetValue(context) is true;
            // Put into the entity it became, which is followed by its id from here
            var record = AuditRecord.Create(dropped ? AuditActions.CarryDrop : AuditActions.CarryPlace).By(self.Actor(entity)).At(made)
                .WithTarget(made.Code?.ToString()).Qty(1).WithData("entityid", made.EntityId);
            self.WithCarried(record, carried, AuditStackRole.Put, AuditStackRole.Contents);
            if (dropped) record.WithData("outcome", "entity");
            self.Finish(record, dropped);
        });
    }

    public static void SpawnFinalizer(State? __state)
    {
        if (__state?.OwnsWatch == true) spawnWatch = null;
        Finalizer(__state);
    }

    public static void EntityPickupPrefix(IServerPlayer player, Entity entity, out State? __state)
    {
        // Read before the entity is removed
        __state = entity == null ? null : Start(player?.Entity, (_, _) => new State { Code = entity.Code?.ToString(), EntityId = entity.EntityId, Pos = entity.Pos?.AsBlockPos });
    }

    public static void EntityPickupPostfix(bool __result, IServerPlayer player, State? __state)
    {
        if (!__result || __state == null) return;
        Guard("carry entity pickup", self =>
        {
            var record = AuditRecord.Create(AuditActions.CarryPickup).By(player).At(__state.Pos).WithTarget(__state.Code).Qty(1)
                .WithData("entityid", __state.EntityId);
            // Taken out of the entity it was
            self.WithCarried(record, self.CarriedInHands(player.Entity), AuditStackRole.Taken, AuditStackRole.Contents);
            self.log.Record(record);
        });
    }

    #endregion

    #region Drops

    public static void DropCarriedBlockPrefix(Entity entity, object carriedBlock, out State? __state)
    {
        __state = null;
        if (currentDrop != null || carriedBlock == null) return;
        __state = Start(entity, (self, player) =>
        {
            // Until CarryOn says otherwise: dropped where the player was, with its contents
            var stack = self.StackOf(carriedBlock);
            var record = AuditRecord.Create(AuditActions.CarryDrop).By(player).At(entity.Pos.AsBlockPos.UpCopy())
                .WithTarget(stack?.Collectible?.Code?.ToString()).Qty(1);
            self.WithCarried(record, carriedBlock, AuditStackRole.Dropped, AuditStackRole.Dropped);
            currentDrop = record;
            return new State { OwnsDrop = true };
        });
    }

    public static void DropFinalizer(State? __state)
    {
        if (__state?.OwnsDrop == true)
        {
            var record = currentDrop;
            currentDrop = null;
            if (record != null) Instance?.log.Record(record);
        }
        Finalizer(__state);
    }

    /// <summary>CarryOn's API used directly (not inside one of its drops): the block dropped as items or an entity.</summary>
    public static void DropPrefix(object carriedBlock, BlockPos centerBlock, Entity entity, out State? __state)
    {
        __state = null;
        if (currentDrop != null || carriedBlock == null) return;
        __state = Start(entity, (self, player) =>
        {
            var stack = self.StackOf(carriedBlock);
            var record = AuditRecord.Create(AuditActions.CarryDrop).By(player).At(centerBlock ?? entity.Pos.AsBlockPos)
                .WithTarget(stack?.Collectible?.Code?.ToString()).Qty(1);
            self.WithCarried(record, carriedBlock, AuditStackRole.Dropped, AuditStackRole.Dropped);
            currentDrop = record;
            return new State { OwnsDrop = true };
        });
    }

    public static void GroundDropPostfix(Entity entity, object carriedBlock, BlockPos pos)
    {
        if (currentDrop is not { } drop || pos == null) return;
        Guard("carry ground drop", self =>
        {
            Block block = self.sapi.World.BlockAccessor.GetBlock(pos);
            var record = AuditRecord.Create(AuditActions.CarryDrop).By(drop.ActorUid, drop.ActorName).At(pos)
                .WithTarget(block.Code?.ToString()).Qty(1).WithData("outcome", "groundstorage");
            // Put into the ground storage, where a take finds it
            record.Stack(AuditStackRole.Put, self.StackOf(carriedBlock), 1);
            currentDrop = record;
        });
    }

    public static void SpillPostfix(object carriedBlock)
    {
        if (currentDrop is not { } drop) return;
        Guard("carry spill", self =>
        {
            var record = AuditRecord.Create(AuditActions.CarryDrop).By(drop.ActorUid, drop.ActorName).At(drop.X, drop.Y, drop.Z, drop.Dimension)
                .WithTarget(drop.Target).Qty(1).WithData("outcome", "spilled");
            // The bag and everything that was in it, each on the ground
            if (self.StackOf(carriedBlock) is { } bag)
            {
                record.Stack(AuditStackRole.Dropped, CaptureInventory.WithoutContents(bag), 1);
                AddBackpack(record, bag, AuditStackRole.Dropped, self.sapi.World);
            }
            currentDrop = record;
        });
    }

    public static void ItemDropPostfix()
    {
        if (currentDrop is { } drop && drop.Data?.ContainsKey("outcome") != true) drop.WithData("outcome", "item");
    }

    #endregion

    #region Entity slots (boats) and block slots (racks)

    public static void AttachPrefix(Entity entity, IPlayer player, out State? __state)
        => __state = entity == null ? null : Start(player?.Entity);

    public static void DetachPrefix(Entity entity, int slotIndex, IPlayer player, out State? __state)
    {
        // Read before CarryOn empties the slot
        __state = entity == null ? null : Start(player?.Entity, (self, actor)
            => new State { Detach = true, Record = self.AttachRecord(AuditActions.InventoryTake, AuditStackRole.Taken, actor, entity, slotIndex) });
    }

    /// <summary>Both: an attach records what is in the slot now, a detach what was there before (read in its prefix).</summary>
    public static void AttachPostfix(bool __result, Entity entity, int slotIndex, IPlayer player, State? __state)
    {
        if (!__result || __state == null) return;
        Guard("carry attach", self =>
        {
            var record = __state.Detach ? __state.Record : self.AttachRecord(AuditActions.InventoryPut, AuditStackRole.Put, self.Actor(player.Entity)!, entity, slotIndex);
            if (record != null) self.log.Record(record);
        });
    }

    public static void TransferPutPrefix(IPlayer player, object message, out State? __state)
    {
        __state = Start(player?.Entity, (self, actor) =>
        {
            // What is in the hands now goes into the block
            var pos = PosOf(message);
            var record = pos == null ? null : self.SlotRecord(AuditActions.InventoryPut, actor, pos, "put");
            if (record != null) self.WithCarried(record, self.CarriedInHands(actor.Entity), AuditStackRole.Put, AuditStackRole.Contents);
            return new State { Record = record };
        });
    }

    public static void TransferTakePrefix(IPlayer player, object message, out State? __state)
    {
        __state = Start(player?.Entity, (self, actor) =>
        {
            var pos = PosOf(message);
            return new State { Detach = true, Record = pos == null ? null : self.SlotRecord(AuditActions.InventoryTake, actor, pos, "take") };
        });
    }

    public static void TransferPostfix(bool __result, IPlayer player, State? __state)
    {
        if (!__result || __state?.Record is not { } record) return;
        Guard("carry transfer", self =>
        {
            // A take: what arrived in the hands came out of the block
            if (__state.Detach) self.WithCarried(record, self.CarriedInHands(player.Entity), AuditStackRole.Taken, AuditStackRole.Contents);
            self.log.Record(record);
        });
    }

    private static BlockPos? PosOf(object? message)
        => message == null ? null : AccessTools.Property(message.GetType(), "BlockPos")?.GetValue(message) as BlockPos;

    /// <summary>A put into or take out of a block's slot: the block as the container.</summary>
    private AuditRecord SlotRecord(string action, IServerPlayer player, BlockPos pos, string what)
    {
        Block block = sapi.World.BlockAccessor.GetBlock(pos);
        ItemStack? pick = null;
        try { pick = block.OnPickBlock(sapi.World, pos); } catch { /* the plain block */ }
        return AuditRecord.Create(action).By(player).At(pos).WithTarget(block.Code?.ToString()).Qty(1).WithData(DataKey, what)
            .Stack(AuditStackRole.Container, pick ?? new ItemStack(block), 1);
    }

    /// <summary>
    /// A block put on or taken off an entity's attachable slot (a chest on a boat), as the same put/take row vanilla's
    /// attaching gives: the entity as the container, the block, the spot, and the contents it holds.
    /// </summary>
    private AuditRecord? AttachRecord(string action, AuditStackRole role, IServerPlayer player, Entity entity, int slotIndex)
    {
        var attachable = entity.GetBehavior<EntityBehaviorAttachable>();
        var inv = attachable?.Inventory;
        if (inv == null || slotIndex < 0 || slotIndex >= inv.Count || inv[slotIndex]?.Itemstack is not { } stack) return null;
        var record = AuditRecord.Create(action).By(player).At(entity).WithTarget(entity.Code?.ToString()).Qty(1)
            .WithData("entityid", entity.EntityId).WithData("inventory", inv.InventoryID).WithData(DataKey, action == AuditActions.InventoryPut ? "attach" : "detach")
            .Stack(AuditStackRole.Container, CaptureInventory.EntityStack(entity), 1)
            .Stack(role, CaptureInventory.WithoutContents(stack), 1);
        if (SpotOf(entity, attachable!, slotIndex) is { } spot) record.WithData("slot", spot);
        // The contents ride along in the stack, as vanilla keeps a crate's on a boat
        AddBackpack(record, stack, AuditStackRole.Contents, sapi.World);
        return record;
    }

    /// <summary>The attachment point of the entity's attachable slot ("Port fore cargo storage"), through its selection boxes.</summary>
    private static string? SpotOf(Entity entity, EntityBehaviorAttachable attachable, int slotIndex)
    {
        try
        {
            var boxes = entity.GetBehavior<EntityBehaviorSelectionBoxes>()?.selectionBoxes;
            if (boxes == null) return null;
            for (int box = 0; box < boxes.Length; box++)
            {
                if (attachable.GetSlotIndexFromSelectionBoxIndex(box) == slotIndex) return boxes[box].AttachPoint?.Code;
            }
        }
        catch { /* no spot name */ }
        return null;
    }

    #endregion

    #region Bags

    public static void BagPickupPrefix(Entity entity, BlockSelection selection, out State? __state)
    {
        __state = selection?.Position == null ? null : Start(entity, (self, _) =>
            new State { Pos = selection.Position.Copy(), Code = self.sapi.World.BlockAccessor.GetBlock(selection.Position).Code?.ToString() });
    }

    public static void BagPickupPostfix(bool __result, Entity entity, State? __state)
    {
        if (!__result || __state == null) return;
        Guard("carry bag pickup", self =>
        {
            // Taken off the ground, like any take from ground storage
            var record = AuditRecord.Create(AuditActions.GroundTake).By(self.Actor(entity)).At(__state.Pos).WithTarget(__state.Code).Qty(1)
                .WithData(DataKey, "pickup").Stack(AuditStackRole.Taken, self.StackOf(self.CarriedInHands(entity)), 1);
            self.log.Record(record);
        });
    }

    public static void BagPlacePrefix(EntityPlayer playerEntity, object carriedBlock, out State? __state)
        => __state = Start(playerEntity, (self, _) => new State { Stack = self.StackOf(carriedBlock)?.Clone() });

    public static void BagPlacePostfix(bool __result, EntityPlayer playerEntity, BlockSelection selection, State? __state)
    {
        if (!__result || __state == null || selection?.Position == null) return;
        Guard("carry bag place", self =>
        {
            // Ground storage may take it at a cell next to the one clicked: CarryOn's line has the real one
            var record = AuditRecord.Create(AuditActions.GroundPut).By(self.Actor(playerEntity)).At(selection.Position).Qty(1)
                .WithTarget(self.sapi.World.BlockAccessor.GetBlock(selection.Position).Code?.ToString())
                .WithData(DataKey, "place").WithData(PositionFromLine, "true").Stack(AuditStackRole.Put, __state.Stack, 1);
            self.log.Record(record);
        });
    }

    public static void StowPrefix(Entity entity, out State? __state)
        => __state = Start(entity, (self, _) => new State { Stack = self.StackOf(self.CarriedInHands(entity))?.Clone() });

    public static void StowPostfix(bool __result, Entity entity, State? __state)
    {
        if (!__result || __state?.Stack == null) return;
        Guard("carry stow", self =>
        {
            // From the hands into the backpack: it stays with the player
            var record = AuditRecord.Create(AuditActions.InventoryShuffle).By(self.Actor(entity)).At(entity).Qty(1)
                .WithTarget("backpack").WithData(DataKey, "stow").Stack(AuditStackRole.Put, __state.Stack, 1);
            self.log.Record(record);
        });
    }

    #endregion

    /// <summary>The block at <paramref name="pos"/> as a carry row: its stack, a container's contents and its block entity data.</summary>
    private AuditRecord BlockRecord(string action, AuditStackRole role, IServerPlayer player, BlockPos pos)
    {
        var world = sapi.World;
        Block block = world.BlockAccessor.GetBlock(pos);
        var record = AuditRecord.Create(action).By(player).At(pos).WithTarget(block.Code?.ToString()).Qty(1);
        ItemStack? pick = null;
        try { pick = block.OnPickBlock(world, pos); } catch { /* some blocks need context we don't have */ }
        record.Stack(role, pick ?? new ItemStack(block), 1);

        BlockEntity? be = world.BlockAccessor.GetBlockEntity(pos);
        if (be != null)
        {
            record.WithData("blockentity", be.GetType().Name);
            if (be is IBlockEntityContainer container) record.Contents(container.Inventory);
            if (config.CaptureBlockEntityData)
            {
                var tree = new TreeAttribute();
                be.ToTreeAttributes(tree);
                record.WithExtra(tree.ToBytes());
            }
        }
        return record;
    }

    /// <summary>The stacks of the inventory saved in block entity data ("inventory" → "slots"), with the given role.</summary>
    internal static void AddContents(AuditRecord record, ITreeAttribute blockEntityData, AuditStackRole role, IWorldAccessor world)
    {
        if (blockEntityData["inventory"] is not ITreeAttribute inv || inv["slots"] is not ITreeAttribute slots) return;
        AddSlots(record, slots, role, world);
    }

    /// <summary>The stacks a bag or attached container keeps in its own stack ("backpack" → "slots"), with the given role.</summary>
    internal static void AddBackpack(AuditRecord record, ItemStack bag, AuditStackRole role, IWorldAccessor world)
    {
        if (bag.Attributes?["backpack"] is ITreeAttribute backpack && backpack["slots"] is ITreeAttribute slots) AddSlots(record, slots, role, world);
    }

    private static void AddSlots(AuditRecord record, ITreeAttribute slots, AuditStackRole role, IWorldAccessor world)
    {
        foreach (var kv in slots)
        {
            if (kv.Value is not ItemstackAttribute { value: { } stack }) continue;
            if (stack.Collectible == null && !stack.ResolveBlockOrItem(world)) continue;
            record.Stack(role, stack);
        }
    }

    public void Dispose()
    {
        sapi.Event.OnEntitySpawn -= OnEntitySpawn;
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

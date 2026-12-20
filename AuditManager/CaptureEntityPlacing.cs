using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Players placing an item that becomes an entity: launching a raft or boat, setting up an armor stand or straw dummy,
/// letting a creature item loose. Vanilla writes no line for it. An entity that spawns while a player uses a held item,
/// and that the held item stands for, is what the item became; its id ties the row to the one for picking it up again.
/// </summary>
internal sealed class CaptureEntityPlacing : IDisposable
{
    internal sealed class Use
    {
        public IServerPlayer Player = null!;
        /// <summary>The held stack itself: its size may have gone down by the time the entity spawns.</summary>
        public ItemStack Held = null!;
        public Use? Outer;
    }

    /// <summary>The held item use running on this thread.</summary>
    [ThreadStatic] private static Use? current;
    private static CaptureEntityPlacing? instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    public CaptureEntityPlacing(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        instance = this;

        MethodInfo? use = AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldUseStart));
        if (use == null)
        {
            sapi.Logger.Warning("[auditmanager] CollectibleObject.OnHeldUseStart not found; placing boats, armor stands and other entities won't be audited.");
            return;
        }
        harmony.Patch(use,
            prefix: new HarmonyMethod(typeof(CaptureEntityPlacing), nameof(UsePrefix)),
            finalizer: new HarmonyMethod(typeof(CaptureEntityPlacing), nameof(UseFinalizer)));
        sapi.Event.OnEntitySpawn += OnEntitySpawn;
    }

    public static void UsePrefix(ItemSlot slot, EntityAgent byEntity, out Use? __state)
    {
        __state = null;
        if (instance is not { } self || !self.config.CaptureEntityPlacing) return;
        if (byEntity?.World?.Side != EnumAppSide.Server || byEntity is not EntityPlayer { Player: IServerPlayer player }) return;
        if (slot?.Itemstack is not { } held) return;
        current = __state = new Use { Player = player, Held = held, Outer = current };
    }

    public static void UseFinalizer(Use? __state)
    {
        if (__state != null) current = __state.Outer;
    }

    private void OnEntitySpawn(Entity entity)
    {
        if (current is not { } use || entity is EntityItem) return;
        try
        {
            // Only what the item stands for, not what using it throws or scares up
            if (CaptureInventory.EntityStack(entity)?.Collectible is not { } item || item != use.Held.Collectible) return;
            // Put into the entity it became, which is followed by its id from here (as for a block CarryOn places as one)
            var record = AuditRecord.Create(AuditActions.EntityPlace).By(use.Player).At(entity)
                .WithTarget(entity.Code?.ToString()).WithData("entityid", entity.EntityId).Qty(1);
            record.Stack(AuditStackData.From(use.Held, AuditStackRole.Put, 1));
            if (use.Player.WorldData?.CurrentGameMode == EnumGameMode.Creative) record.WithData("creative", true);
            log.Record(record);
        }
        catch (Exception e)
        {
            sapi.Logger.Debug("[auditmanager] entity placing capture failed: {0}", e.Message);
        }
    }

    public void Dispose()
    {
        sapi.Event.OnEntitySpawn -= OnEntitySpawn;
        if (ReferenceEquals(instance, this)) instance = null;
    }
}

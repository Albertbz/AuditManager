using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Players mounting and dismounting: boats, rafts, sleds, carts, rideable animals, beds, chairs, elevators.
/// Every seat goes through <see cref="EntityAgent.TryMount"/> and <see cref="EntityAgent.TryUnmount"/>
/// (vanilla's EntityMounted event is only raised by some seat types), so both are patched on the server.
/// </summary>
internal sealed class CaptureMounts : IDisposable
{
    internal static CaptureMounts? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    public CaptureMounts(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        MethodInfo? mount = AccessTools.Method(typeof(EntityAgent), nameof(EntityAgent.TryMount), new[] { typeof(IMountableSeat) });
        MethodInfo? unmount = AccessTools.Method(typeof(EntityAgent), nameof(EntityAgent.TryUnmount), Type.EmptyTypes);
        if (mount == null || unmount == null)
        {
            sapi.Logger.Warning("[auditmanager] EntityAgent.TryMount/TryUnmount not found; mounting and dismounting won't be audited.");
            return;
        }
        harmony.Patch(mount, postfix: new HarmonyMethod(typeof(CaptureMounts), nameof(MountPostfix)));
        harmony.Patch(unmount,
            prefix: new HarmonyMethod(typeof(CaptureMounts), nameof(UnmountPrefix)),
            postfix: new HarmonyMethod(typeof(CaptureMounts), nameof(UnmountPostfix)));
    }

    public static void MountPostfix(EntityAgent __instance, IMountableSeat onmount, bool __result)
    {
        if (!__result) return;
        Instance?.Record(AuditActions.EntityMount, __instance, onmount);
    }

    public static void UnmountPrefix(EntityAgent __instance, out IMountableSeat? __state)
    {
        __state = __instance.MountedOn;
    }

    public static void UnmountPostfix(EntityAgent __instance, IMountableSeat? __state, bool __result)
    {
        // Only a real dismount: was seated before, isn't now
        if (!__result || __state == null || __instance.MountedOn != null) return;
        Instance?.Record(AuditActions.EntityDismount, __instance, __state);
    }

    private void Record(string action, EntityAgent agent, IMountableSeat? seat)
    {
        if (seat == null) return;
        if (agent.World?.Side != EnumAppSide.Server || agent is not EntityPlayer { Player: IServerPlayer player } ep) return;
        try
        {
            // Dragged, stowed or downed with the Downed mod: rows of their own, also with this capture off
            if (action == AuditActions.EntityMount ? CaptureDowned.OnMounted(ep, seat) : CaptureDowned.OnUnmounted(ep, seat)) return;
            if (!config.CaptureMounts) return;
            // A loading bed puts whoever left the game in it back in, also while they are offline: nobody did that
            if (player.ConnectionState == EnumClientState.Offline) return;
            var record = AuditRecord.Create(action).By(player);
            Entity? mountEntity = seat.MountSupplier?.OnEntity ?? seat.Entity;
            if (mountEntity != null)
            {
                record.At(mountEntity).WithTarget(mountEntity.Code?.ToString()).WithData("entityid", mountEntity.EntityId);
                record.Stack(AuditStackRole.Other, CaptureInventory.EntityStack(mountEntity));
            }
            else
            {
                // A block seat (bed...): the block at the seat's position
                EntityPos? pos = seat.MountSupplier?.Position ?? seat.SeatPosition;
                if (pos != null)
                {
                    BlockPos bp = pos.AsBlockPos;
                    record.At(bp);
                    Block block = sapi.World.BlockAccessor.GetBlock(bp);
                    if (block != null && block.Id != 0)
                    {
                        record.WithTarget(block.Code?.ToString()).Stack(AuditStackRole.Other, new ItemStack(block));
                    }
                }
                else
                {
                    record.At(player.Entity);
                }
            }
            if (!string.IsNullOrEmpty(seat.SeatId)) record.WithData("seat", seat.SeatId);
            log.Record(record);
        }
        catch (Exception e)
        {
            sapi.Logger.Debug("[auditmanager] mount capture failed: {0}", e.Message);
        }
    }

    public void Dispose()
    {
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

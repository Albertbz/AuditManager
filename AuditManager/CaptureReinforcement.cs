using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Block reinforcement and padlocks: putting them on, taking them off with plumb and square, and breaking a reinforced
/// block, which only wears the reinforcement down (the game raises its "block broken" event for that too, see
/// <see cref="CaptureBlocks"/>). The material or padlock used is added by the interaction's frame
/// (<see cref="InteractionFrame"/>), which knows what left the player's inventory.
/// </summary>
internal sealed class CaptureReinforcement : IDisposable
{
    internal static CaptureReinforcement? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;

    /// <summary>A block's reinforcement at some moment (the game changes the object it hands out).</summary>
    public sealed record Strength(int Value, bool Locked, string? OwnerUid, string? Owner, int GroupUid, string? Group);

    public CaptureReinforcement(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;
        var mod = typeof(ModSystemBlockReinforcement);
        Patch(harmony, AccessTools.Method(mod, nameof(ModSystemBlockReinforcement.StrengthenBlock)), null, nameof(StrengthenPostfix), "reinforcing blocks");
        Patch(harmony, AccessTools.Method(mod, nameof(ModSystemBlockReinforcement.TryRemoveReinforcement)), nameof(RemovePrefix), nameof(RemovePostfix), "removing reinforcement");
        Patch(harmony, AccessTools.Method(mod, nameof(ModSystemBlockReinforcement.TryLock)), null, nameof(LockPostfix), "locking blocks");
    }

    private void Patch(Harmony harmony, MethodInfo? target, string? prefix, string postfix, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target, prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureReinforcement), prefix),
                postfix: new HarmonyMethod(typeof(CaptureReinforcement), postfix));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch for {0}; it won't be audited: {1}", what, e.Message);
        }
    }

    private void Fail(Exception e) => sapi.Logger.Debug("[auditmanager] reinforcement capture failed: {0}", e.Message);

    /// <summary>The reinforcement that keeps the block at <paramref name="pos"/> from being broken, or null when there is none.</summary>
    internal static Strength? StrengthAt(ICoreServerAPI sapi, BlockPos pos)
    {
        if (!sapi.World.BlockAccessor.GetBlock(pos).HasBehavior<BlockBehaviorReinforcable>()) return null;
        return Read(sapi.ModLoader.GetModSystem<ModSystemBlockReinforcement>(), pos) is { Value: > 0 } r ? r : null;
    }

    internal static Strength? Read(ModSystemBlockReinforcement? mod, BlockPos pos)
        => mod?.GetReinforcment(pos) is { } r ? new Strength(r.Strength, r.Locked, r.PlayerUID, r.LastPlayername, r.GroupUid, r.LastGroupname) : null;

    private AuditRecord Row(string action, IPlayer player, BlockPos pos)
        => AuditRecord.Create(action).By(player).At(pos).WithTarget(sapi.World.BlockAccessor.GetBlock(pos).Code?.ToString())
            .Stack(AuditStackRole.Container, blocks.BlockStack(pos), 1);

    /// <summary>Says whose the reinforcement is: the group's, or the player's when that isn't the one acting.</summary>
    internal static void AddOwner(AuditRecord row, string? actorUid, Strength r)
    {
        if (r.GroupUid != 0) row.WithData("group", r.Group ?? r.GroupUid.ToString());
        else if (r.OwnerUid != actorUid) row.WithData("owner", r.Owner ?? r.OwnerUid ?? "?");
    }

    /// <summary>A player broke a reinforced block: it stays, with less reinforcement.</summary>
    internal void RecordWeakened(IServerPlayer player, BlockPos pos, Strength before)
    {
        if (!config.CaptureReinforcement) return;
        try
        {
            var left = Read(sapi.ModLoader.GetModSystem<ModSystemBlockReinforcement>(), pos);
            var row = Row(AuditActions.BlockWeaken, player, pos).WithData("strength", left?.Value ?? 0);
            AddOwner(row, player.PlayerUID, before);
            log.Record(row);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void StrengthenPostfix(ModSystemBlockReinforcement __instance, BlockPos pos, IPlayer byPlayer, bool __result)
    {
        if (!__result || byPlayer is not IServerPlayer player || Instance is not { } self || !self.config.CaptureReinforcement) return;
        try
        {
            var row = self.Row(AuditActions.BlockReinforce, player, pos);
            if (Read(__instance, pos) is { } r)
            {
                row.WithData("strength", r.Value);
                AddOwner(row, player.PlayerUID, r);
            }
            self.log.Record(row);
        }
        catch (Exception e) { self.Fail(e); }
    }

    public static void RemovePrefix(ModSystemBlockReinforcement __instance, BlockPos pos, IPlayer forPlayer, out Strength? __state)
    {
        __state = null;
        if (forPlayer is not IServerPlayer || Instance is not { } self || !self.config.CaptureReinforcement) return;
        try { __state = Read(__instance, pos); }
        catch (Exception e) { self.Fail(e); }
    }

    public static void RemovePostfix(BlockPos pos, IPlayer forPlayer, bool __result, Strength? __state)
    {
        if (!__result || __state == null || forPlayer is not IServerPlayer player || Instance is not { } self) return;
        try
        {
            var row = self.Row(AuditActions.BlockUnreinforce, player, pos).WithData("strength", __state.Value);
            AddOwner(row, player.PlayerUID, __state);
            if (__state.Locked) row.WithData("locked", true);
            self.log.Record(row);
        }
        catch (Exception e) { self.Fail(e); }
    }

    public static void LockPostfix(ModSystemBlockReinforcement __instance, BlockPos pos, IPlayer byPlayer, bool __result)
    {
        if (!__result || byPlayer is not IServerPlayer player || Instance is not { } self || !self.config.CaptureReinforcement) return;
        try
        {
            var row = self.Row(AuditActions.BlockLock, player, pos);
            if (Read(__instance, pos) is { } r) AddOwner(row, player.PlayerUID, r);
            self.log.Record(row);
        }
        catch (Exception e) { self.Fail(e); }
    }

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

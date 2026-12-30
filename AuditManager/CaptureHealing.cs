using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Players healing themselves, another player or an animal with a healing item (bandages, poultices, and mods' items made
/// the same way). Applying one takes a few seconds, so there are two rows:
/// <list type="bullet">
/// <item><see cref="AuditActions.PlayerHealStart"/> when they begin. One that is broken off (let go, in the air, another
/// slot) leaves only this row.</item>
/// <item><see cref="AuditActions.PlayerHeal"/> when it is applied, with the item used up and the health it gives.</item>
/// </list>
/// Who is healed is only settled at the end: it is who the game heals then (<see cref="NoteHeal"/>). The start says who the
/// player was aiming at. Reviving with the Downed mod has a row of its own instead of the second (<see cref="CoverHeal"/>).
/// Healing from food and drink, or over time, is not recorded.
/// </summary>
internal sealed class CaptureHealing : IDisposable
{
    internal static CaptureHealing? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    /// <summary>A healing item being applied on this thread, and what the game healed with it.</summary>
    public sealed class Use
    {
        internal IServerPlayer Player = null!;
        internal ItemStack Item = null!;
        internal Entity? Healed;
        internal float Amount;
        internal bool Revived;
        /// <summary>Another row already has it.</summary>
        internal bool Covered;
    }

    [ThreadStatic] private static Use? current;
    /// <summary>In the start of a healing item on this thread: an override calling its base is one start.</summary>
    [ThreadStatic] private static bool starting;

    /// <summary>Who the game's healing item is aimed at. Mods can override it.</summary>
    private static readonly MethodInfo? TargetMethod = AccessTools.Method(typeof(CollectibleBehaviorHealingItem), "GetTargetEntity");

    public CaptureHealing(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        foreach (var start in StartMethods())
        {
            bool behavior = typeof(CollectibleBehavior).IsAssignableFrom(start.DeclaringType);
            Patch(harmony, start, nameof(StartPrefix), behavior ? nameof(BehaviorStartFinalizer) : nameof(ItemStartFinalizer));
        }
        Patch(harmony, AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.OnHeldUseStop)), nameof(StopPrefix), nameof(StopFinalizer));
    }

    /// <summary>The start of every healing item, with mods' overrides. Not the start of any held item use: the same item can also be put on the ground, for one.</summary>
    private static IEnumerable<MethodInfo> StartMethods()
    {
        foreach (var type in AccessTools.AllTypes())
        {
            if (type.ContainsGenericParameters || !typeof(CollectibleBehaviorHealingItem).IsAssignableFrom(type) && !typeof(ItemPoultice).IsAssignableFrom(type)) continue;
            var start = AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == nameof(CollectibleObject.OnHeldInteractStart) && !m.IsAbstract);
            if (start != null) yield return start;
        }
    }

    private void Patch(Harmony harmony, MethodInfo? target, string prefix, string finalizer)
    {
        try
        {
            if (target == null) throw new MissingMethodException("method not found");
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CaptureHealing), prefix), finalizer: new HarmonyMethod(typeof(CaptureHealing), finalizer));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch {0}.{1}, healing may not be audited: {2}", target?.DeclaringType?.FullName, target?.Name, e.Message);
        }
    }

    private static bool On => Instance is { } self && self.config.CaptureHealing;

    private static IServerPlayer? PlayerOf(EntityAgent? entity)
        => entity is EntityPlayer ep && ep.World?.Side == EnumAppSide.Server ? ep.Player as IServerPlayer : null;

    #region Start

    // __0, __1...: overrides may name the parameters differently
    public static void StartPrefix(out bool __state)
    {
        __state = !starting;
        starting = true;
    }

    public static void BehaviorStartFinalizer(object __instance, ItemSlot __0, EntityAgent __1, EntitySelection __3, EnumHandHandling __5, EnumHandling __6, bool __state, Exception? __exception)
        => Started(__instance, __0, __1, __3, __exception == null && __5 != EnumHandHandling.NotHandled && __6 != EnumHandling.PassThrough, __state);

    public static void ItemStartFinalizer(object __instance, ItemSlot __0, EntityAgent __1, EntitySelection __3, EnumHandHandling __5, bool __state, Exception? __exception)
        => Started(__instance, __0, __1, __3, __exception == null && __5 != EnumHandHandling.NotHandled, __state);

    /// <param name="accepted">The item is being applied: it refuses to while its user is in the air, for one.</param>
    private static void Started(object item, ItemSlot? slot, EntityAgent? byEntity, EntitySelection? aimedAt, bool accepted, bool outermost)
    {
        if (!outermost) return;
        starting = false;
        if (!accepted || !On || Instance is not { } self) return;
        try
        {
            if (PlayerOf(byEntity) is not { } player || slot?.Itemstack is not { } stack) return;
            var target = AimedAt(item, slot, byEntity!, aimedAt);
            self.log.Record(Row(AuditActions.PlayerHealStart, player, target).Stack(AuditStackRole.Other, stack, 1));
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] healing start capture failed: {0}", e.Message); }
    }

    /// <summary>Who would be healed if it was applied now: another one with ctrl held, or else the player.</summary>
    private static Entity AimedAt(object item, ItemSlot slot, EntityAgent byEntity, EntitySelection? aimedAt)
    {
        if (item is CollectibleBehaviorHealingItem && TargetMethod != null)
        {
            return TargetMethod.Invoke(item, new object?[] { slot, byEntity, aimedAt }) as Entity ?? byEntity;
        }
        var c = byEntity.Controls;
        return c.CtrlKey && !c.Forward && !c.Backward && !c.Left && !c.Right
            && aimedAt?.Entity?.GetBehavior<EntityBehaviorHealth>()?.IsHealable(byEntity) == true ? aimedAt.Entity : byEntity;
    }

    #endregion

    #region Applied

    public static void StopPrefix(ItemSlot slot, EntityAgent byEntity, EnumHandInteract useType, out Use? __state)
    {
        __state = null;
        if (useType != EnumHandInteract.HeldItemInteract || !On) return;
        try
        {
            if (slot?.Itemstack is not { } stack || PlayerOf(byEntity) is not { } player) return;
            if (stack.Collectible?.GetCollectibleInterface<ICanHealCreature>() == null) return;
            // (the last one of a stack is gone from the slot afterwards)
            current = __state = new Use { Player = player, Item = stack.Clone() };
        }
        catch (Exception e) { Instance?.sapi.Logger.Debug("[auditmanager] healing capture failed: {0}", e.Message); }
    }

    /// <summary>Called for every healing the game does: who the item being applied healed.</summary>
    internal static void NoteHeal(Entity entity, DamageSource source, float amount)
    {
        // (an override calling its base: the outer call came first)
        if (current is not { Healed: null } use) return;
        use.Healed = entity;
        use.Amount = amount;
        use.Revived = source.Source == EnumDamageSource.Revive;
    }

    /// <summary>What the item being applied did has a row of its own (a downed player revived).</summary>
    internal static void CoverHeal()
    {
        if (current is { } use) use.Covered = true;
    }

    public static void StopFinalizer(Use? __state)
    {
        if (__state == null) return;
        current = null;
        if (__state.Healed is not { } healed || __state.Covered || Instance is not { } self) return;
        try
        {
            var rec = Row(AuditActions.PlayerHeal, __state.Player, healed).Stack(AuditStackRole.Consumed, __state.Item, 1);
            // Reviving asks for far more health than anyone has
            if (__state.Revived) rec.WithData("revived", "true");
            else rec.WithData("health", "+" + __state.Amount.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture));
            self.log.Record(rec);
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] healing capture failed: {0}", e.Message); }
    }

    #endregion

    /// <summary>A row about who is healed, where they are. A player healing themself is named too, so it says so.</summary>
    private static AuditRecord Row(string action, IServerPlayer by, Entity healed)
    {
        var rec = AuditRecord.Create(action).By(by).At(healed);
        return healed is EntityPlayer { Player: { } player }
            ? PlayerEntity.About(rec.WithTarget(player.PlayerName), player.PlayerUID, healed.Code?.ToString())
            : rec.WithTarget(healed.Code?.ToString()).WithData("entityid", healed.EntityId);
    }

    public void Dispose()
    {
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

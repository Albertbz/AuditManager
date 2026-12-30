using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Downed players of the Downed mod (when it is installed), recorded as structured rows instead of its log lines:
/// <list type="bullet">
/// <item>A player downed: "Was downed" on their row, and "Downed player" on the row of a player who did it. Like a kill,
/// both take in the fight (<see cref="CaptureDamage"/>).</item>
/// <item>Revived (with the healing item used up), executed, dragged, put on an animal's back and taken off it: one row,
/// on the player who did it. An execution takes the place of the "Killed player" row (<see cref="CaptureEntities"/>).</item>
/// <item>How a downed player died is on their "Died" row: executed, bled out or gave up (<see cref="Ending"/>).</item>
/// <item>Passing out instead of dying, and coming round from it.</item>
/// </list>
/// <para>
/// Downed's types are never referenced at compile time: its methods are found by name and patched. Its lines are written
/// by one method each, which is told who did what to whom, so the rows are made there, and a line is only left out once its
/// row is recorded. A method that is not found (another Downed version) keeps its line.
/// </para>
/// </summary>
internal sealed class CaptureDowned : IDisposable
{
    public const string ModId = "downed";

    /// <summary>The seats Downed puts a player on: dragged by a player, and on an animal's back.</summary>
    public const string DragSeat = "downeddrag", StowSeat = "downedstow";

    public const string Executed = "executed", BledOut = "bled out", GaveUp = "gave up";

    /// <summary>The actor label of a player who comes round by themself after passing out.</summary>
    private const string SelfRecovery = "self-recovery";

    private static readonly Regex LineRegex = new(
        @" was (?:downed|revived|executed) by | bled out and (?:chose|did not choose) | bled out from PvP damage | death decision resolved to (?:death|survival) via ",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static CaptureDowned? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly PropertyInfo? configProperty;
    private readonly bool recordsDowned;
    private int patched, missing;

    /// <summary>Players being dragged, by the dragging player's entity id.</summary>
    private readonly Dictionary<long, Drag> drags = new();
    /// <summary>What was decided about a player who bled out, by uid, until their row is written: the choice and who made the decision.</summary>
    private readonly Dictionary<string, (string? Choice, string? Decided)> decisions = new();

    internal sealed record Drag(EntityPlayer Victim, BlockPos From, string? Uid, string? Name);

    /// <summary>What is going on in the patched Downed methods running on this thread. Each method has its own, starting as its caller's.</summary>
    internal sealed class Scope
    {
        /// <summary>The row of the line Downed is about to write is recorded: the line is left out.</summary>
        public bool Covered;
        /// <summary>The player being downed, and what they were knocked off.</summary>
        public Entity? Entering;
        public string? Mount;
        /// <summary>The player dying of being downed, how, and whether an "Executed player" row has it.</summary>
        public Entity? Dying;
        public string? Ended;
        public bool ExecutionRecorded;
        /// <summary>The player putting a dragged one on an animal: the drag ends in that row.</summary>
        public EntityPlayer? Stower;
        public Drag? Dragged;
        public bool Stowed;
        public IPlayer? Unloader;

        public Scope Nested() => (Scope)MemberwiseClone();
    }

    public sealed class State
    {
        internal bool Began;
        internal Scope? Outer;
    }

    [ThreadStatic] internal static Scope? scope;
    /// <summary>The healing item a player is using, as it was before it was used up.</summary>
    [ThreadStatic] private static ItemStack? healingItem;

    /// <summary>One of Downed's lines, written while the method that recorded its row runs on this thread.</summary>
    internal static bool Suppresses(string line) => scope is { Covered: true } && LineRegex.IsMatch(line);

    public static bool Present(ICoreAPI api) => api.ModLoader.IsModEnabled(ModId);

    public CaptureDowned(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        Type? audit = AccessTools.TypeByName("Downed.DownedAudit");
        Type? behavior = AccessTools.TypeByName("Downed.EntityBehaviorDowned");
        Type? system = AccessTools.TypeByName("Downed.DownedModSystem");
        configProperty = system == null ? null : AccessTools.Property(system, "Config");

        // Downed's lines, each with what it is about
        recordsDowned = Patch(harmony, Method(audit, "Downed", ("victim", typeof(Entity)), ("attacker", typeof(Entity)), ("damageType", typeof(EnumDamageType?)), ("actorLabel", typeof(string))),
            nameof(DownedPrefix), null, "players being downed");
        Patch(harmony, Method(audit, "Revived", ("victim", typeof(Entity)), ("reviver", typeof(Entity)), ("actorLabel", typeof(string))),
            nameof(RevivedPrefix), null, "reviving players");
        Patch(harmony, Method(audit, "Executed", ("victim", typeof(Entity)), ("executor", typeof(Entity)), ("actorLabel", typeof(string))),
            nameof(ExecutedPrefix), null, "executing players");
        Patch(harmony, Method(audit, "BleedOutChoice", ("victim", typeof(Entity)), ("chosePvp", typeof(bool)), ("timedOut", typeof(bool))),
            nameof(ChoicePrefix), null, "the choice after bleeding out");
        Patch(harmony, Method(audit, "BleedOutPvp", ("victim", typeof(Entity))), nameof(NoChoicePrefix), null, "bleeding out from PvP damage");
        Patch(harmony, Method(audit, "DeathDecision", ("victim", typeof(Entity)), ("source", typeof(string))), nameof(DecisionPrefix), null, "death decisions");

        // What goes on around them
        Patch(harmony, Method(behavior, "EnterDowned"), nameof(EnterPrefix), null, "what a downed player was riding");
        Patch(harmony, Method(behavior, "DieFromExecution"), nameof(DieExecutedPrefix), null, "deaths by execution");
        Patch(harmony, Method(behavior, "OnBleedOutExpired"), nameof(DieBledOutPrefix), null, "deaths by bleeding out");
        Patch(harmony, Method(behavior, "ApplyDeathDecision"), nameof(DieBledOutPrefix), null, "deaths decided after bleeding out");
        Patch(harmony, Method(behavior, "GiveUp"), nameof(DieGaveUpPrefix), null, "giving up");
        Patch(harmony, Method(behavior, "EnterPassedOut"), null, nameof(PassedOutPostfix), "passing out");

        // Dragging and stowing: the player is mounted on a seat of the dragger or the animal (see OnMounted, OnUnmounted)
        Patch(harmony, Method(behavior, "CleanupDrag"), nameof(EndDragPrefix), null, "letting go of players", finalizer: null);
        Patch(harmony, Method(behavior, "CompleteStow"), nameof(StowPrefix), nameof(StowPostfix), "stowing players");
        Patch(harmony, Method(behavior, "OnInteract", ("byEntity", typeof(EntityAgent))), nameof(UnloadByHandPrefix), null, "unloading players");
        Patch(harmony, Method(system, "OnUnstowPacket", ("fromPlayer", typeof(IServerPlayer))), nameof(UnloadByPacketPrefix), null, "unloading players by key");

        // The item is used up before Downed revives with it
        try
        {
            harmony.Patch(AccessTools.Method(typeof(CollectibleBehaviorHealingItem), nameof(CollectibleBehaviorHealingItem.OnHeldInteractStop)),
                prefix: new HarmonyMethod(typeof(CaptureDowned), nameof(HealingPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(CaptureDowned), nameof(HealingFinalizer)));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch healing items, so rows of revived players won't show the item used: {0}", e.Message);
        }

        sapi.Logger.Debug("[auditmanager] Recording Downed natively: {0} of {1} methods patched.", patched, patched + missing);
    }

    #region Setup

    private static MethodInfo? Method(Type? type, string name, params (string Name, Type Type)[] wanted)
    {
        if (type == null) return null;
        return AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == name
            && wanted.All(w => m.GetParameters().Any(p => p.Name == w.Name && p.ParameterType == w.Type)));
    }

    private bool Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string what, string? finalizer = nameof(Finalizer))
    {
        if (target == null)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Downed is installed but its method for {0} was not found (another Downed version?); "
                + "that is recorded from Downed's log line only, if it has one.", what);
            return false;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureDowned), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureDowned), postfix),
                finalizer: prefix == null || finalizer == null ? null : new HarmonyMethod(typeof(CaptureDowned), finalizer));
            patched++;
            return true;
        }
        catch (Exception e)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Could not patch Downed for {0}: {1}", what, e.Message);
            return false;
        }
    }

    #endregion

    #region Scopes

    private static bool On => Instance is { } self && self.config.CaptureDowned;

    private static bool ServerSide(Entity? entity) => entity?.World?.Side == EnumAppSide.Server;

    /// <summary>Opens a scope for a patched method. Only on the server: in singleplayer the client runs the same code.</summary>
    private static State Begin(bool server)
    {
        var state = new State { Outer = scope };
        if (!server || !On) return state;
        scope = scope?.Nested() ?? new Scope();
        scope.Covered = false;
        state.Began = true;
        return state;
    }

    public static void Finalizer(State __state)
    {
        if (__state?.Began == true) scope = __state.Outer;
    }

    /// <summary>Runs a recording when its scope was opened. One that fails is logged, and Downed goes on as if it weren't recorded.</summary>
    private static void Guard(State state, Action<CaptureDowned> record)
    {
        if (state?.Began != true || Instance is not { } self) return;
        try { record(self); }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] Downed capture failed: {0}", e.Message); }
    }

    #endregion

    #region Rows

    /// <summary>A row about a downed player, where they are, to be given who did it.</summary>
    private static AuditRecord Row(string action, EntityPlayer victim)
        => PlayerEntity.About(AuditRecord.Create(action).At(victim).WithTarget(victim.Player?.PlayerName), victim.PlayerUID, victim.Code?.ToString());

    /// <summary>A row of what happened to the downed player, on their own row: the target is left for who did it.</summary>
    private static AuditRecord OwnRow(string action, EntityPlayer victim) => Row(action, victim).By(victim.Player).WithTarget(null);

    /// <summary>The row's player, or the console when a command was run from there.</summary>
    private static AuditRecord By(AuditRecord rec, Entity? actor, string? actorLabel)
    {
        if (actor is EntityPlayer { Player: { } player }) return rec.By(player);
        if (actorLabel != null) rec.WithData("by", actorLabel);
        else if (actor?.Code != null) rec.WithData("by", actor.Code);
        return rec;
    }

    private static string Key(BlockPos pos) => $"{pos.X},{pos.Y},{pos.Z},{pos.dimension}";

    /// <summary>The health Downed leaves a player at when it downs them: the last hit took no more than down to it.</summary>
    private float? FloorHealth()
    {
        try
        {
            object? system = sapi.ModLoader.GetModSystem("Downed.DownedModSystem");
            object? cfg = system == null ? null : configProperty?.GetValue(system);
            return cfg == null ? null : Traverse.Create(cfg).Property("DownedFloorHealth").GetValue<float>();
        }
        catch (Exception) { return null; }
    }

    private static void AddFight(AuditRecord rec, DamageTally.Fight? fight, EnumDamageType? type)
    {
        if (fight == null)
        {
            if (type != null) rec.WithData("type", type.Value.ToString().ToLowerInvariant());
            return;
        }
        CaptureDamage.AddTotals(rec, fight);
        foreach (var s in fight.Stacks)
        {
            if (!rec.Stacks.Any(k => k.Code == s.Collectible?.Code?.ToString())) rec.Stack(AuditStackRole.Other, s);
        }
    }

    private void AddDecision(AuditRecord rec, string uid)
    {
        if (decisions.Remove(uid, out var d)) WithDecision(rec, d.Choice, d.Decided);
    }

    internal static void WithDecision(AuditRecord rec, string? choice, string? decided)
    {
        if (choice != null) rec.WithData("choice", choice);
        if (decided != null) rec.WithData("decided by", decided);
    }

    /// <summary>
    /// Called for a player's death: puts on it what was decided after they bled out, and returns how being downed ended
    /// in it (null when they died another way).
    /// </summary>
    internal static string? Ending(EntityPlayer victim, AuditRecord? death)
    {
        if (!On || Instance is not { } self) return null;
        string? ended = scope is { } s && s.Dying == victim ? s.Ended : null;
        if (death != null)
        {
            if (ended != null) death.WithData("ended", ended);
            self.AddDecision(death, victim.PlayerUID);
        }
        return ended;
    }

    /// <summary>The death is an execution that has its own row: no "Killed player" row.</summary>
    internal static bool IsRecordedExecution(Entity victim) => scope is { ExecutionRecorded: true } s && s.Dying == victim;

    #endregion

    #region Downed, revived, executed

    public static void DownedPrefix(Entity victim, Entity? attacker, EnumDamageType? damageType, string? actorLabel, out State __state)
    {
        var state = __state = Begin(ServerSide(victim));
        Guard(state, self =>
        {
            if (victim is not EntityPlayer { Player: { } player } ep) return;
            string? mount = scope!.Entering == victim ? scope.Mount : null;
            self.decisions.Remove(ep.PlayerUID);
            if (actorLabel != null)
            {
                // /downed make: what the admin did, one row
                var made = By(Row(AuditActions.DownedKnock, ep), attacker, actorLabel);
                if (mount != null) made.WithData("mount", mount);
                self.log.Record(made);
                scope.Covered = true;
                return;
            }
            var own = OwnRow(AuditActions.DownedDown, ep);
            // Downed by an explosion: by whoever lit the bomb
            bool bombed = attacker == null && CaptureExplosions.IgniterOf(ep) != null;
            if (bombed) attacker = CaptureExplosions.IgniterOf(ep);
            if (attacker is EntityPlayer { Player: { } by } && by.PlayerUID != player.PlayerUID)
            {
                var fight = CaptureDamage.Instance?.TakeForKill(ep, by.PlayerUID, self.FloorHealth());
                var knock = Row(AuditActions.DownedKnock, ep).By(by).Stack(AuditStackRole.Other, bombed ? CaptureExplosions.Bomb : attacker is EntityPlayer a ? a.RightHandItemSlot?.Itemstack : null);
                AddFight(knock, fight, damageType);
                if (mount != null) knock.WithData("mount", mount);
                self.log.Record(knock);
                own.WithTarget(by.PlayerName);
                foreach (var s in knock.Stacks) own.Stack(s);
                AddFight(own, fight, damageType);
            }
            else if (attacker is null or EntityPlayer)
            {
                AddFight(own, null, damageType);
            }
            else
            {
                own.WithTarget(attacker.Code?.ToString());
                AddFight(own, CaptureDamage.Instance?.TakeForDeath(ep, attacker, self.FloorHealth()), damageType);
            }
            if (mount != null) own.WithData("mount", mount);
            self.log.Record(own);
            scope.Covered = true;
        });
    }

    public static void RevivedPrefix(Entity victim, Entity? reviver, string? actorLabel, out State __state)
    {
        var state = __state = Begin(ServerSide(victim));
        Guard(state, self =>
        {
            if (victim is not EntityPlayer ep) return;
            self.decisions.Remove(ep.PlayerUID);
            var rec = actorLabel == SelfRecovery ? OwnRow(AuditActions.DownedWake, ep) : By(Row(AuditActions.DownedRevive, ep), reviver, actorLabel);
            if (actorLabel == null && reviver != null) rec.Stack(AuditStackRole.Consumed, healingItem, 1);
            self.log.Record(rec);
            CaptureHealing.CoverHeal();
            scope!.Covered = true;
        });
    }

    public static void ExecutedPrefix(Entity victim, Entity? executor, string? actorLabel, out State __state)
    {
        var state = __state = Begin(ServerSide(victim));
        Guard(state, self =>
        {
            if (victim is not EntityPlayer ep) return;
            var rec = By(Row(AuditActions.DownedExecute, ep), executor, actorLabel);
            if (actorLabel == null) rec.Stack(AuditStackRole.Other, (executor as EntityPlayer)?.RightHandItemSlot?.Itemstack);
            self.log.Record(rec);
            scope!.Covered = true;
            if (state.Outer is { } dying && dying.Dying == victim) dying.ExecutionRecorded = true;
        });
    }

    public static void EnterPrefix(EntityBehavior __instance, out State __state)
    {
        __state = Begin(ServerSide(__instance.entity));
        if (!__state.Began) return;
        scope!.Entering = __instance.entity;
        // Only an entity: getting up from a bed keeps its own row
        scope.Mount = (__instance.entity as EntityAgent)?.MountedOn is { } seat && seat.SeatId is not (DragSeat or StowSeat)
            ? (seat.MountSupplier?.OnEntity ?? seat.Entity)?.Code?.ToString() : null;
    }

    #endregion

    #region Dying and passing out

    private static State BeginDying(EntityBehavior behavior, string ended)
    {
        var state = Begin(ServerSide(behavior.entity));
        if (!state.Began) return state;
        scope!.Dying = behavior.entity;
        scope.Ended = ended;
        scope.ExecutionRecorded = false;
        return state;
    }

    public static void DieExecutedPrefix(EntityBehavior __instance, out State __state) => __state = BeginDying(__instance, Executed);
    public static void DieBledOutPrefix(EntityBehavior __instance, out State __state) => __state = BeginDying(__instance, BledOut);
    public static void DieGaveUpPrefix(EntityBehavior __instance, out State __state) => __state = BeginDying(__instance, GaveUp);

    /// <summary>Notes part of a decision for the row it ends in (the death or passing out), which leaves its line out.</summary>
    private static State Decide(Entity? victim, System.Func<(string? Choice, string? Decided), (string?, string?)> change)
    {
        var state = Begin(ServerSide(victim));
        Guard(state, self =>
        {
            if (victim is not EntityPlayer ep) return;
            self.decisions[ep.PlayerUID] = change(self.decisions.GetValueOrDefault(ep.PlayerUID));
            scope!.Covered = true;
        });
        return state;
    }

    public static void ChoicePrefix(Entity victim, bool chosePvp, bool timedOut, out State __state)
        => __state = Decide(victim, _ => ((chosePvp ? "PvP" : "PvE") + (timedOut ? " (no answer)" : ""), null));

    public static void NoChoicePrefix(Entity victim, out State __state) => __state = Decide(victim, _ => ("none (PvP damage)", null));

    public static void DecisionPrefix(Entity? victim, string source, out State __state) => __state = Decide(victim, d => (d.Choice, source));

    public static void PassedOutPostfix(EntityBehavior __instance)
    {
        if (!On || Instance is not { } self || !ServerSide(__instance.entity) || __instance.entity is not EntityPlayer ep) return;
        try
        {
            var rec = OwnRow(AuditActions.DownedPassOut, ep);
            self.AddDecision(rec, ep.PlayerUID);
            self.log.Record(rec);
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] Downed capture failed: {0}", e.Message); }
    }

    #endregion

    #region Dragging and stowing

    private static AuditRecord Moved(string how, EntityPlayer victim) => Row(AuditActions.DownedMove, victim).WithData(AuditActions.HowKey, how);

    /// <summary>
    /// Called for every player mounting something: true when it is one of Downed's seats, which is no mount of theirs but
    /// being dragged or stowed.
    /// </summary>
    internal static bool OnMounted(EntityPlayer victim, IMountableSeat seat)
    {
        if (!On || Instance is not { } self || seat.SeatId is not (DragSeat or StowSeat)) return false;
        if (seat.SeatId == DragSeat)
        {
            if (seat.Entity is EntityPlayer by) self.drags[by.EntityId] = new Drag(victim, victim.Pos.AsBlockPos, by.PlayerUID, by.Player?.PlayerName);
            return true;
        }
        // Put back on the animal after being loaded: not stowed again
        if (scope is not { Stower: { } stower } s) return true;
        var rec = Moved(AuditActions.Stowed, victim).By(stower.Player);
        if (seat.Entity != null) rec.At(seat.Entity).WithData("mount", seat.Entity.Code);
        if (s.Dragged is { } drag) rec.WithData("from", Key(drag.From));
        self.log.Record(rec);
        s.Stowed = true;
        return true;
    }

    /// <summary>Called for every player dismounting: true when it needs no "Dismounted" row (see <see cref="OnMounted"/>), also when being downed knocked them off.</summary>
    internal static bool OnUnmounted(EntityPlayer victim, IMountableSeat seat)
    {
        if (!On || Instance is not { } self) return false;
        if (seat.SeatId == DragSeat)
        {
            if (seat.Entity != null) self.EndDrag(seat.Entity.EntityId);
            return true;
        }
        if (seat.SeatId == StowSeat)
        {
            // Revived, or died: that row says it. Without a player to name, the animal died or lost them.
            if (!victim.WatchedAttributes.GetBool("downed")) return true;
            var rec = Moved(AuditActions.Unloaded, victim).By(scope?.Unloader);
            if (seat.Entity != null) rec.WithData("mount", seat.Entity.Code);
            self.log.Record(rec);
            return true;
        }
        return self.recordsDowned && scope is { Mount: not null } s && s.Entering == victim;
    }

    /// <summary>Every way a drag ends: let go, stowed, revived, died, either of them downed or gone. A row when the player was moved.</summary>
    private void EndDrag(long dragger)
    {
        if (!drags.Remove(dragger, out var drag)) return;
        if (scope is { Stower: { } stower } s && stower.EntityId == dragger)
        {
            s.Dragged = drag;
            return;
        }
        RecordDrag(drag);
    }

    private void RecordDrag(Drag drag)
    {
        if (drag.Victim.Pos.AsBlockPos.Equals(drag.From)) return;
        log.Record(Moved(AuditActions.Dragged, drag.Victim).By(drag.Uid, drag.Name).WithData("from", Key(drag.From)));
    }

    public static void EndDragPrefix(EntityBehavior __instance)
    {
        if (!On || Instance is not { } self || !ServerSide(__instance.entity)) return;
        try { self.EndDrag(__instance.entity.EntityId); }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] Downed capture failed: {0}", e.Message); }
    }

    public static void StowPrefix(EntityBehavior __instance, out State __state)
    {
        __state = Begin(ServerSide(__instance.entity));
        if (!__state.Began) return;
        scope!.Stower = __instance.entity as EntityPlayer;
        scope.Dragged = null;
        scope.Stowed = false;
    }

    public static void StowPostfix(State __state) => Guard(__state, self =>
    {
        // Let go of, but the animal didn't take them: only a drag
        if (scope is { Stowed: false, Dragged: { } drag }) self.RecordDrag(drag);
    });

    public static void UnloadByHandPrefix(EntityBehavior __instance, EntityAgent byEntity, out State __state)
    {
        __state = Begin(ServerSide(__instance.entity));
        if (__state.Began) scope!.Unloader = (byEntity as EntityPlayer)?.Player;
    }

    public static void UnloadByPacketPrefix(IServerPlayer fromPlayer, out State __state)
    {
        __state = Begin(true);
        if (__state.Began) scope!.Unloader = fromPlayer;
    }

    #endregion

    #region Healing item

    public static void HealingPrefix(ItemSlot slot, EntityAgent byEntity, out ItemStack? __state)
    {
        __state = healingItem;
        if (On && ServerSide(byEntity)) healingItem = slot?.Itemstack?.Clone();
    }

    public static void HealingFinalizer(ItemStack? __state) => healingItem = __state;

    #endregion

    public void Dispose()
    {
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

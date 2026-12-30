using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Damage a player deals to an entity or another player, by melee or by a projectile they fired
/// (<see cref="AuditActions.EntityDamage"/>), and damage an entity deals to a player (<see cref="AuditActions.PlayerHurt"/>:
/// mobs and animals, and what they throw or shoot). One fight is one row: hits between the same two are added up
/// (<see cref="DamageTally"/>) until no hit has landed for <see cref="AuditConfig.DamageMergeSeconds"/>. A fight that
/// ends in a kill or a death has no row of its own: its hits and total go on the "Killed entity" or "Killed player" row
/// (<see cref="TakeForKill"/>) or the "Died" row (<see cref="TakeForDeath"/>). Player on player damage is only the
/// attacker's row. Damage from no entity (falls, drowning, fire, hunger, blocks) is not recorded,
/// except an explosion's, which is the hit of the player who lit the bomb.
/// <para>
/// Every <c>ReceiveDamage</c> in the loaded assemblies is patched, since some entities (armor stands, Erel, mod
/// entities) override it without calling base. A call nested in the same entity's own call (an override calling
/// base) belongs to the outer one. The damage is the health actually lost, so after armor and other reductions;
/// for an entity without health it is the damage the hit asked for.
/// </para>
/// </summary>
internal sealed class CaptureDamage : IDisposable
{
    private const int FlushIntervalMs = 1000;
    internal static CaptureDamage? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly long tickListener;
    private readonly object sync = new();
    /// <summary>Damage dealt, per (attacker uid, entity id).</summary>
    internal readonly DamageTally Dealt = new();
    /// <summary>Damage taken, per (player uid, attacking entity id): kept apart, as a player and a wolf can hurt each other.</summary>
    internal readonly DamageTally Taken = new();

    /// <summary>A hit being applied: pushed by the prefix, read by a kill or death during it, popped by the finalizer.</summary>
    internal sealed class Hit
    {
        public Entity Target = null!;
        /// <summary>The attacker for damage dealt, the hurt player for damage taken.</summary>
        public IPlayer Player = null!;
        /// <summary>The entity behind the hit: the attacker, also when it hit through a projectile.</summary>
        public Entity Cause = null!;
        public bool IsTaken;
        public DamageSource Source = null!;
        public float Requested;
        public float? HealthBefore;
        /// <summary>Taken by the kill or death row: the finalizer adds nothing.</summary>
        public bool Consumed;
    }

    /// <summary>Per thread: a hit runs on the thread that applies it, and so does a kill inside it.</summary>
    [ThreadStatic] private static List<Hit>? inFlightList;
    private static List<Hit> inFlight => inFlightList ??= new List<Hit>();

    public CaptureDamage(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        var prefix = new HarmonyMethod(typeof(CaptureDamage), nameof(DamagePrefix));
        var finalizer = new HarmonyMethod(typeof(CaptureDamage), nameof(DamageFinalizer));
        int patched = 0;
        foreach (var method in ReceiveDamageMethods())
        {
            try
            {
                harmony.Patch(method, prefix: prefix, finalizer: finalizer);
                patched++;
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[auditmanager] Could not patch {0}.ReceiveDamage: {1}", method.DeclaringType?.FullName, e.Message);
            }
        }
        if (patched == 0) sapi.Logger.Warning("[auditmanager] Entity.ReceiveDamage not found; entity damage won't be audited.");
        tickListener = sapi.Event.RegisterGameTickListener(_ => Flush(false), FlushIntervalMs);
    }

    private static IEnumerable<MethodInfo> ReceiveDamageMethods()
    {
        var args = new[] { typeof(DamageSource), typeof(float) };
        foreach (var type in AccessTools.AllTypes())
        {
            if (!typeof(Entity).IsAssignableFrom(type) || type.ContainsGenericParameters) continue;
            MethodInfo? m;
            try { m = AccessTools.DeclaredMethod(type, nameof(Entity.ReceiveDamage), args); }
            catch { continue; }
            if (m != null && !m.IsAbstract && m.ReturnType == typeof(bool)) yield return m;
        }
    }

    private static float? HealthOf(Entity entity)
    {
        var tree = entity.WatchedAttributes?.GetTreeAttribute("health");
        return tree != null && tree.HasAttribute("currenthealth") ? tree.GetFloat("currenthealth") : null;
    }

    // __0 / __1: overrides may name the parameters differently
    public static void DamagePrefix(Entity __instance, DamageSource __0, float __1, out Hit? __state)
    {
        __state = null;
        if (__0?.Type == EnumDamageType.Heal)
        {
            CaptureHealing.NoteHeal(__instance, __0, __1);
            return;
        }
        if (Instance is not { } self || !self.config.CaptureEntityDamage && !self.config.CapturePlayerDamageTaken) return;
        try
        {
            if (__instance.World?.Side != EnumAppSide.Server || __0 == null || !__instance.Alive) return;
            if (__instance is EntityItem) return;
            // An override calling base: the outer call records it
            foreach (var h in inFlight) if (h.Target == __instance) return;
            Entity? cause = CaptureExplosions.CauseOf(__0, __instance);
            if (cause == null || cause == __instance) return;
            Hit hit;
            if (cause is EntityPlayer ep)
            {
                // Dealt by a player (to an entity or a player: player on player is only the attacker's row)
                if (!self.config.CaptureEntityDamage || ep.Player == null) return;
                hit = new Hit { Player = ep.Player, Cause = ep };
            }
            else
            {
                // Taken by a player from an entity
                if (!self.config.CapturePlayerDamageTaken || __instance is not EntityPlayer victim || victim.Player == null) return;
                hit = new Hit { Player = victim.Player, Cause = cause, IsTaken = true };
            }
            hit.Target = __instance;
            hit.Source = __0;
            hit.Requested = __1;
            hit.HealthBefore = HealthOf(__instance);
            inFlight.Add(hit);
            __state = hit;
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] damage capture failed: {0}", e.Message);
        }
    }

    public static void DamageFinalizer(bool __result, Hit? __state, Exception? __exception)
    {
        if (__state == null) return;
        inFlight.Remove(__state);
        if (__exception != null || __state.Consumed || Instance is not { } self) return;
        try
        {
            float dealt = Lost(__state, __result, HealthOf(__state.Target));
            if (dealt > 0) self.Add(__state, dealt);
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] damage capture failed: {0}", e.Message);
        }
    }

    /// <summary>The health lost, or the asked damage when the entity has no health (or a mod changed it elsewhere).</summary>
    private static float Lost(Hit hit, bool landed, float? healthAfter)
    {
        if (hit.HealthBefore is { } before && healthAfter is { } after) return Math.Max(0, before - after);
        return landed ? hit.Requested : 0;
    }

    private void Add(Hit hit, float dealt)
    {
        lock (sync)
        {
            if (hit.IsTaken) AddTaken(hit, dealt);
            else AddDealt(hit, dealt);
        }
    }

    private void AddDealt(Hit hit, float dealt)
    {
        var target = hit.Target;
        var fight = Dealt.Add(hit.Player.PlayerUID, target.EntityId, dealt, TypeOf(hit), Now());
        fight.Action = target is EntityPlayer ? AuditActions.PlayerDamage : AuditActions.EntityDamage;
        fight.Player = hit.Player;
        fight.TargetName = target is EntityPlayer tp && tp.Player != null ? tp.Player.PlayerName : target.Code?.ToString();
        fight.EntityCode = target.Code?.ToString();
        fight.TargetUid = (target as EntityPlayer)?.PlayerUID;
        fight.Pos = target.Pos.Copy();
        // What the hit was dealt with: the held item for melee, else the weapon and projectile (bow and arrow)
        var source = hit.Source.SourceEntity;
        if (CaptureExplosions.Behind(hit.Source) is { } blast)
        {
            // Their bomb, whatever they hold by now
            fight.AddStack(blast.Bomb);
            fight.Via.Add("explosion");
            return;
        }
        if (source is IProjectile projectile)
        {
            fight.AddStack(projectile.WeaponStack);
            fight.AddStack(projectile.ProjectileStack);
        }
        else if (source == hit.Player.Entity || source == null)
        {
            fight.AddStack(hit.Player.InventoryManager?.ActiveHotbarSlot?.Itemstack);
        }
        if (source != null && source != hit.Player.Entity && source.Code != null) fight.Via.Add(source.Code.ToString());
    }

    private void AddTaken(Hit hit, float dealt)
    {
        var cause = hit.Cause;
        var fight = Taken.Add(hit.Player.PlayerUID, cause.EntityId, dealt, TypeOf(hit), Now());
        fight.Action = AuditActions.PlayerHurt;
        fight.Player = hit.Player;
        fight.TargetName = cause.Code?.ToString();
        fight.EntityCode = cause.Code?.ToString();
        fight.Pos = hit.Target.Pos.Copy();
        // A thrown stone or a shot arrow: the projectile
        var source = hit.Source.SourceEntity;
        if (source is IProjectile projectile) fight.AddStack(projectile.ProjectileStack);
        if (source != null && source != cause && source.Code != null) fight.Via.Add(source.Code.ToString());
    }

    private static string TypeOf(Hit hit) => hit.Source.Type.ToString().ToLowerInvariant();

    /// <summary>
    /// Called from the death event, inside the killing hit: takes the attacker's fight with the entity, with that
    /// last hit added, so the kill row carries it and no damage row is written. Null when there was no fight.
    /// </summary>
    /// <param name="healthAfter">The health that hit leaves, when it hasn't been taken yet (a player being downed).</param>
    internal DamageTally.Fight? TakeForKill(Entity entity, string attackerUid, float? healthAfter = null)
    {
        if (!config.CaptureEntityDamage) return null;
        ConsumeInFlight(h => !h.IsTaken && h.Target == entity && h.Player.PlayerUID == attackerUid, healthAfter);
        lock (sync) return Dealt.Take(attackerUid, entity.EntityId);
    }

    /// <summary>
    /// Called from a player's death event: takes the fight with the entity that killed them, with the killing hit
    /// added, for the "Died" row. Null when no entity killed them or there was no fight.
    /// </summary>
    internal DamageTally.Fight? TakeForDeath(EntityPlayer player, Entity? cause, float? healthAfter = null)
    {
        if (!config.CapturePlayerDamageTaken || cause == null || player.Player == null) return null;
        ConsumeInFlight(h => h.IsTaken && h.Target == player && h.Cause == cause, healthAfter);
        lock (sync) return Taken.Take(player.Player.PlayerUID, cause.EntityId);
    }

    private void ConsumeInFlight(System.Func<Hit, bool> match, float? healthAfter)
    {
        foreach (var hit in inFlight)
        {
            if (hit.Consumed || !match(hit)) continue;
            // Dying sets health to 0 before the event, so the health lost is known here
            float dealt = Lost(hit, true, healthAfter ?? HealthOf(hit.Target));
            if (dealt > 0) Add(hit, dealt);
            hit.Consumed = true;
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void Flush(bool all)
    {
        var done = new List<DamageTally.Fight>();
        long gap = config.DamageMergeSeconds * 1000L;
        lock (sync)
        {
            done.AddRange(Dealt.TakeEnded(Now(), gap, all));
            done.AddRange(Taken.TakeEnded(Now(), gap, all));
        }
        done.Sort((a, b) => a.FirstMs.CompareTo(b.FirstMs));
        foreach (var fight in done)
        {
            try { Record(fight); }
            catch (Exception e) { sapi.Logger.Debug("[auditmanager] damage record failed: {0}", e.Message); }
        }
    }

    private void Record(DamageTally.Fight fight)
    {
        if (fight.Player == null) return;
        var rec = AuditRecord.Create(fight.Action).By(fight.Player).At(fight.Pos).WithTarget(fight.TargetName);
        // The fight is dated by its first hit
        rec.TimestampMs = fight.FirstMs;
        if (fight.TargetUid != null) PlayerEntity.About(rec, fight.TargetUid, fight.EntityCode);
        else
        {
            if (fight.EntityCode != null && fight.EntityCode != fight.TargetName) rec.WithData("entity", fight.EntityCode);
            rec.WithData("entityid", fight.EntityId);
        }
        AddTotals(rec, fight);
        foreach (var s in fight.Stacks) rec.Stack(AuditStackRole.Other, s);
        log.Record(rec);
    }

    /// <summary>
    /// The hits, total damage, damage types and projectiles of a fight, on its own row or a kill or death row. A death
    /// row already has the killing hit's "type", so the fight's go under "types".
    /// </summary>
    internal static void AddTotals(AuditRecord rec, DamageTally.Fight fight)
    {
        rec.WithData("hits", fight.Hits).WithData("damage", FormatDamage(fight.Total));
        if (fight.Types.Count > 0) rec.WithData(rec.Data?.ContainsKey("type") == true ? "types" : "type", string.Join(", ", fight.Types));
        if (fight.Via.Count > 0) rec.WithData("via", string.Join(", ", fight.Via));
    }

    internal static string FormatDamage(float damage) => Math.Round(damage, 1).ToString("0.#", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        Flush(true);
        sapi.Event.UnregisterGameTickListener(tickListener);
        inFlight.Clear();
        if (Instance == this) Instance = null;
    }
}

/// <summary>Hits added up per (player, entity) into fights. Kept apart from the game so it can be tested.</summary>
internal sealed class DamageTally
{
    /// <summary>A fight is written once it lasted this long, so a long one (a training dummy) still gets rows.</summary>
    public const long MaxFightMs = 120_000;
    private const int MaxStacks = 4;

    internal sealed class Fight
    {
        public string AttackerUid = "";
        public string Action = AuditActions.EntityDamage;
        public long EntityId;
        public int Hits;
        public float Total;
        public long FirstMs;
        public long LastMs;
        public readonly SortedSet<string> Types = new(StringComparer.Ordinal);
        public readonly SortedSet<string> Via = new(StringComparer.Ordinal);
        public IPlayer? Player;
        public string? TargetName;
        public string? EntityCode;
        /// <summary>The uid of a player who was hit.</summary>
        public string? TargetUid;
        public EntityPos? Pos;
        public readonly List<ItemStack> Stacks = new();

        /// <summary>A copy of each weapon or projectile used, once per item code.</summary>
        public void AddStack(ItemStack? stack)
        {
            if (stack?.Collectible == null || Stacks.Count >= MaxStacks) return;
            if (Stacks.Any(s => s.Collectible.Code.Equals(stack.Collectible.Code))) return;
            var copy = stack.Clone();
            copy.StackSize = 1;
            Stacks.Add(copy);
        }
    }

    private readonly Dictionary<(string Uid, long EntityId), Fight> fights = new();

    public int Count => fights.Count;

    public Fight Add(string attackerUid, long entityId, float damage, string? type, long nowMs)
    {
        var key = (attackerUid, entityId);
        if (!fights.TryGetValue(key, out var fight))
        {
            fight = new Fight { AttackerUid = attackerUid, EntityId = entityId, FirstMs = nowMs };
            fights[key] = fight;
        }
        fight.Hits++;
        fight.Total += damage;
        fight.LastMs = nowMs;
        if (!string.IsNullOrEmpty(type)) fight.Types.Add(type!);
        return fight;
    }

    public Fight? Take(string attackerUid, long entityId)
    {
        var key = (attackerUid, entityId);
        if (!fights.TryGetValue(key, out var fight)) return null;
        fights.Remove(key);
        return fight;
    }

    /// <summary>Removes and returns the fights with no hit for <paramref name="gapMs"/>, or that lasted too long (or all).</summary>
    public List<Fight> TakeEnded(long nowMs, long gapMs, bool all = false)
    {
        var done = new List<Fight>();
        foreach (var fight in fights.Values)
        {
            if (all || nowMs - fight.LastMs >= gapMs || nowMs - fight.FirstMs >= MaxFightMs) done.Add(fight);
        }
        foreach (var fight in done) fights.Remove((fight.AttackerUid, fight.EntityId));
        done.Sort((a, b) => a.FirstMs.CompareTo(b.FirstMs));
        return done;
    }
}

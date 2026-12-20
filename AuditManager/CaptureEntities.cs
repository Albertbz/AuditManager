using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Drops, pickups, deaths, kills and sessions. A kill row takes in the killer's damage to the entity (<see cref="CaptureDamage"/>). Drops and pickups come in small pieces (vanilla splits a dropped
/// stack into entities of up to 4), so they are collected per player and written as one record shortly after.
/// Items a block interaction gives (onitemcollected inside an interaction frame) are recorded at once instead, so
/// they merge into that interaction's row. A disconnect runs in an interaction frame, so vanilla's line for it (with the kick reason) becomes part of the
/// "Left" row.
/// </summary>
internal sealed class CaptureEntities : IDisposable
{
    private const int FlushIntervalMs = 500;
    internal static CaptureEntities? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly Action<IServerPlayer> learnPlayer;
    private readonly long tickListener;

    private sealed class Pending
    {
        public string Action = "";
        public IPlayer Player = null!;
        public BlockPos? Pos;
        public bool WhileDead;
        public readonly List<ItemStack> Stacks = new();
    }

    private readonly Dictionary<(string Uid, string Action), Pending> pending = new();

    /// <summary>
    /// A death's row, held until what it dropped is known: one action, one row. The drops are the snapshot's
    /// stacks that fell (<see cref="AuditStackRole.Contents"/>, on the ground); what the player kept (worn clothes, a
    /// keep-inventory world) stays listed as <see cref="AuditStackRole.Other"/>, still theirs.
    /// </summary>
    private readonly Dictionary<string, (AuditRecord Rec, long At)> deaths = new();
    /// <summary>A death whose drops haven't come by then dropped nothing.</summary>
    private const long DeathDropsMs = 3000;

    public CaptureEntities(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony, Action<IServerPlayer> learnPlayer)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.learnPlayer = learnPlayer;
        Instance = this;
        try
        {
            var disconnect = DisconnectMethod(AccessTools.TypeByName("Vintagestory.Server.ServerMain"), AccessTools.TypeByName("Vintagestory.Server.ConnectedClient"));
            if (disconnect == null) sapi.Logger.Warning("[auditmanager] ServerMain.DisconnectPlayer not found; disconnects will also show as a vanilla line.");
            else harmony.Patch(disconnect,
                prefix: new HarmonyMethod(typeof(CaptureEntities), nameof(DisconnectPrefix)),
                finalizer: new HarmonyMethod(typeof(CaptureEntities), nameof(DisconnectFinalizer)));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch disconnects: {0}", e.Message);
        }
        sapi.Event.OnEntitySpawn += OnEntitySpawn;
        sapi.Event.OnEntityDeath += OnEntityDeath;
        sapi.Event.PlayerJoin += OnPlayerJoin;
        sapi.Event.PlayerDisconnect += OnPlayerDisconnect;
        sapi.Event.RegisterEventBusListener(OnItemCollected, 0.5, "onitemcollected");
        tickListener = sapi.Event.RegisterGameTickListener(_ => Flush(), FlushIntervalMs);
    }

    private void OnEntitySpawn(Entity entity)
    {
        if (!config.CaptureDrops || entity is not EntityItem) return;
        // byPlayerUid is set right after the spawn call returns, so look at it a moment later
        sapi.Event.EnqueueMainThreadTask(() =>
        {
            if (entity is not EntityItem item || item.Itemstack == null) return;
            string? uid = item.ByPlayerUid;
            if (uid == null) return;
            IPlayer? player = sapi.World.PlayerByUid(uid);
            if (player == null) return;
            Collect(AuditActions.ItemDrop, player, item.Itemstack, item.Pos.AsBlockPos, player.Entity is { Alive: false });
        }, "auditmanager-drop");
    }

    private void OnItemCollected(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (!config.CapturePickups || data is not ITreeAttribute tree) return;
        try
        {
            ItemStack? stack = tree.GetItemstack("itemstack");
            long entityId = tree.GetLong("byentityid");
            if (stack == null || sapi.World.GetEntityById(entityId) is not EntityPlayer ep || ep.Player == null) return;
            stack.ResolveBlockOrItem(sapi.World);
            if (InteractionFrame.IsOpen)
            {
                // Given by a block interaction (a loose stick picked up, a bush harvested): recorded now, so the frame
                // merges it into the "Used block" row instead of it showing as a row of its own
                log.Record(AuditRecord.Create(AuditActions.ItemPickup).By(ep.Player).At(ep.Pos.AsBlockPos)
                    .WithTarget(stack.Collectible?.Code?.ToString()).Stack(AuditStackRole.PickedUp, stack).Qty(stack.StackSize));
                return;
            }
            Collect(AuditActions.ItemPickup, ep.Player, stack, ep.Pos.AsBlockPos, false);
        }
        catch (Exception e)
        {
            sapi.Logger.Debug("[auditmanager] pickup capture failed: {0}", e.Message);
        }
    }

    private void Collect(string action, IPlayer player, ItemStack stack, BlockPos pos, bool whileDead)
    {
        var key = (player.PlayerUID, action);
        if (!pending.TryGetValue(key, out var p))
        {
            p = new Pending { Action = action, Player = player, Pos = pos, WhileDead = whileDead };
            pending[key] = p;
        }
        foreach (var s in p.Stacks)
        {
            if (s.Equals(sapi.World, stack, GlobalConstants.IgnoredStackAttributes))
            {
                s.StackSize += stack.StackSize;
                return;
            }
        }
        p.Stacks.Add(stack.Clone());
    }

    private void Flush()
    {
        if (pending.Count == 0 && deaths.Count == 0) return;
        foreach (var p in pending.Values)
        {
            // Dropped because the player died: part of the death's row
            if (p.WhileDead && p.Action == AuditActions.ItemDrop && deaths.Remove(p.Player.PlayerUID, out var death))
            {
                log.Record(WithDrops(death.Rec, p.Stacks));
                continue;
            }
            var role = p.Action == AuditActions.ItemDrop ? AuditStackRole.Dropped : AuditStackRole.PickedUp;
            var rec = AuditRecord.Create(p.Action).By(p.Player).At(p.Pos);
            int total = 0;
            foreach (var s in p.Stacks)
            {
                rec.Stack(role, s);
                total += s.StackSize;
            }
            if (p.WhileDead) rec.WithData("cause", "death");
            if (p.Stacks.Count == 1) rec.WithTarget(p.Stacks[0].Collectible?.Code?.ToString());
            log.Record(rec.Qty(total));
        }
        pending.Clear();
        long now = Environment.TickCount64;
        foreach (var (uid, death) in deaths.ToList())
        {
            if (now - death.At < DeathDropsMs) continue;
            deaths.Remove(uid);
            // Dead waits with the corpse while the player can be revived: what they carried is neither dropped nor kept yet
            if (sapi.World.PlayerByUid(uid)?.Entity is { } ep && CaptureDead.IsPending(ep))
            {
                log.Record(CorpseLater(death.Rec));
                continue;
            }
            log.Record(WithDrops(death.Rec, new List<ItemStack>()));
        }
    }

    /// <summary>The death row of a player whose corpse comes later, on a row of its own: what they carried is only listed.</summary>
    internal static AuditRecord CorpseLater(AuditRecord death)
    {
        foreach (var s in death.Stacks.Where(s => s.Role == AuditStackRole.Contents)) s.Role = AuditStackRole.Other;
        return death.WithData("corpse", "pending");
    }

    /// <summary>The player's death row, if it is still held: the caller records it, with what went into their corpse.</summary>
    internal AuditRecord? TakeDeath(string uid) => deaths.Remove(uid, out var death) ? death.Rec : null;

    /// <summary>The death row with what dropped as its contents and what didn't as kept (see <see cref="deaths"/>).</summary>
    internal static AuditRecord WithDrops(AuditRecord death, List<ItemStack> dropped)
    {
        var left = dropped.Select(s => (Fp: StackFingerprint.Of((int)s.Class, s.Collectible?.Code?.ToString() ?? "", s.Attributes), Qty: s.StackSize)).ToList();
        int kept = 0;
        foreach (var data in death.Stacks)
        {
            if (data.Role != AuditStackRole.Contents) continue;
            long? fp = StackFingerprint.FromBytes(data.Bytes, (int)data.Class, data.Code);
            int i = left.FindIndex(l => l.Fp == fp && l.Qty > 0);
            if (i >= 0)
            {
                left[i] = (left[i].Fp, left[i].Qty - data.Quantity);
                continue;
            }
            data.Role = AuditStackRole.Other;
            kept++;
        }
        if (kept > 0) death.WithData("kept", kept);
        return death;
    }

    private void OnEntityDeath(Entity entity, DamageSource damageSource)
    {
        try
        {
            // For an explosion, the player who lit the bomb, with the bomb as the weapon
            var blast = CaptureExplosions.Behind(damageSource);
            Entity? cause = CaptureExplosions.CauseOf(damageSource, entity);
            if (entity is EntityPlayer ep && ep.Player != null)
            {
                // Died of being downed (the Downed mod): an execution has its own row, and who downed a player that bled
                // out or gave up may hold anything by now
                string? ended = CaptureDowned.Ending(ep, null);
                bool unarmed = ended is CaptureDowned.BledOut or CaptureDowned.GaveUp;
                // A player killed by a player: also the killer's own "Killed player" row, so the kill shows in their
                // history and under that action
                if (config.CaptureEntityKills && cause is EntityPlayer pvp && pvp.Player != null && pvp.Player.PlayerUID != ep.Player.PlayerUID
                    && !CaptureDowned.IsRecordedExecution(ep))
                {
                    var kill = PlayerEntity.About(AuditRecord.Create(AuditActions.PlayerKill).By(pvp.Player).At(ep.Pos)
                        .WithTarget(ep.Player.PlayerName), ep.PlayerUID, ep.Code?.ToString());
                    if (!unarmed) kill.Stack(AuditStackRole.Other, blast != null ? blast.Bomb : pvp.RightHandItemSlot?.Itemstack);
                    if (ended != null) kill.WithData("ended", ended);
                    AddFight(kill, ep, pvp.Player);
                    log.Record(kill);
                }
                if (!config.CaptureDeaths) return;
                var rec = AuditRecord.Create(AuditActions.PlayerDeath).By(ep.Player).At(ep.Pos);
                CaptureDowned.Ending(ep, rec);
                if (damageSource != null)
                {
                    rec.WithData("source", damageSource.Source).WithData("type", damageSource.Type);
                    if (cause != null) rec.WithTarget(cause is EntityPlayer killer ? killer.Player?.PlayerName : cause.Code?.ToString());
                    // (they may have left since, or it was the dead player's own bomb)
                    else if (blast != null) rec.WithTarget(blast.Name);
                    // What a killing player held (vanilla's "killed ..., with item" line is skipped for this row)
                    if (blast != null) rec.Stack(AuditStackRole.Other, blast.Bomb);
                    else if (cause is EntityPlayer pk && !unarmed) rec.Stack(AuditStackRole.Other, pk.RightHandItemSlot?.Itemstack);
                    if (damageSource.SourceBlock != null) rec.WithData("block", damageSource.SourceBlock.Code);
                    // An entity's hits before the killing one: on this row, instead of a "Took damage" row
                    if (cause is not EntityPlayer && CaptureDamage.Instance?.TakeForDeath(ep, cause) is { } fight)
                    {
                        CaptureDamage.AddTotals(rec, fight);
                        foreach (var s in fight.Stacks) rec.Stack(AuditStackRole.Other, s);
                    }
                }
                // Everything the player carried, before it drops (the drop runs as a later main thread task)
                foreach (var inv in ep.Player.InventoryManager.InventoriesOrdered)
                {
                    if (inv == null || inv.ClassName == GlobalConstants.creativeInvClassName || inv.ClassName == GlobalConstants.groundInvClassName) continue;
                    rec.Contents(inv);
                }
                // Held until its drops are known (see deaths); a second death before then flushes the first
                if (deaths.Remove(ep.Player.PlayerUID, out var earlier)) log.Record(WithDrops(earlier.Rec, new List<ItemStack>()));
                deaths[ep.Player.PlayerUID] = (rec, Environment.TickCount64);
                return;
            }

            if (config.CaptureEntityKills && cause is EntityPlayer byPlayer && byPlayer.Player != null && entity is not EntityItem)
            {
                var rec = AuditRecord.Create(AuditActions.EntityKill).By(byPlayer.Player).At(entity.Pos)
                    .WithTarget(entity.Code?.ToString()).WithData("entityid", entity.EntityId);
                rec.Stack(AuditStackRole.Other, blast != null ? blast.Bomb : byPlayer.Player.InventoryManager?.ActiveHotbarSlot?.Itemstack);
                AddFight(rec, entity, byPlayer.Player);
                log.Record(rec);
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Debug("[auditmanager] death capture failed: {0}", e.Message);
        }
    }

    /// <summary>The killer's hits on the entity go on the kill row, instead of a "Damaged entity" row of their own.</summary>
    private static void AddFight(AuditRecord kill, Entity entity, IPlayer killer)
    {
        if (CaptureDamage.Instance?.TakeForKill(entity, killer.PlayerUID) is not { } fight) return;
        CaptureDamage.AddTotals(kill, fight);
        // A bow and arrow: the held item is the bow, the arrow is only in the fight
        foreach (var s in fight.Stacks)
        {
            if (!kill.Stacks.Any(k => k.Code == s.Collectible?.Code?.ToString())) kill.Stack(AuditStackRole.Other, s);
        }
    }

    private void OnPlayerJoin(IServerPlayer player)
    {
        if (!config.CaptureSessions) return;
        log.Record(AuditRecord.Create(AuditActions.PlayerJoin).By(player).At(player.Entity)
            .WithData("ip", player.IpAddress).WithData("gamemode", player.WorldData?.CurrentGameMode));
    }

    private void OnPlayerDisconnect(IServerPlayer player)
    {
        if (!config.CaptureSessions) return;
        log.Record(AuditRecord.Create(AuditActions.PlayerLeave).By(player).At(player.Entity));
    }

    /// <summary>
    /// The method every disconnect goes through. Stratum (a server fork) overloads DisconnectPlayer, and each overload
    /// there ends up in a private one with an extra bool; vanilla has only the one with the two messages.
    /// </summary>
    internal static MethodInfo? DisconnectMethod(Type? server, Type? client)
    {
        if (server == null || client == null) return null;
        return AccessTools.DeclaredMethod(server, "DisconnectPlayer", new[] { client, typeof(string), typeof(string), typeof(bool) })
            ?? AccessTools.DeclaredMethod(server, "DisconnectPlayer", new[] { client, typeof(string), typeof(string) });
    }

    public static void DisconnectPrefix(object client, out bool __state)
    {
        __state = false;
        if (Instance is not { } self) return;
        try
        {
            if (ConnectedClients.PlayerOf(client) is not { } player) return;
            // Someone who leaves while still loading never joined, so the line about it would be nobody's and stay a row of its own
            self.learnPlayer(player);
            if (self.config.CaptureSessions) __state = InteractionFrame.Begin(self.log, self.sapi.World, player.PlayerUID);
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] disconnect capture failed: {0}", e.Message); }
    }

    public static void DisconnectFinalizer(bool __state)
    {
        if (__state) InteractionFrame.End();
    }

    public void Dispose()
    {
        if (Instance == this) Instance = null;
        Flush();
        foreach (var death in deaths.Values) log.Record(WithDrops(death.Rec, new List<ItemStack>()));
        deaths.Clear();
        sapi.Event.UnregisterGameTickListener(tickListener);
        sapi.Event.OnEntitySpawn -= OnEntitySpawn;
        sapi.Event.OnEntityDeath -= OnEntityDeath;
        sapi.Event.PlayerJoin -= OnPlayerJoin;
        sapi.Event.PlayerDisconnect -= OnPlayerDisconnect;
    }
}

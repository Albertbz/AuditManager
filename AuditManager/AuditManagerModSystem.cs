using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Structured audit log with an in-game browser for admins (privilege controlserver).
/// Server: captures events, writes them to SQLite off the main thread, answers browser queries off the main thread.
/// Client: the browser dialog.
/// Other mods: see <see cref="IAuditLog"/> (available as <see cref="Log"/> on the server).
/// </summary>
public sealed class AuditManagerModSystem : ModSystem, IAuditLog
{
    public const string ChannelName = "auditmanager";
    /// <summary>Event bus name for recording without a compile-time dependency. See <see cref="IAuditLog"/>.</summary>
    public const string EventBusRecord = "auditmanager:record";
    public const string ConfigFile = "auditmanager.json";
    public const string HotkeyCode = "auditmanager-browser";
    public const string InspectHotkeyCode = "auditmanager-inspect";

    private ICoreServerAPI? sapi;
    private AuditConfig config = new();
    private AuditWriter? writer;
    private AuditDatabase? db;
    private AuditQueryService? queries;
    private Import.EventLogsImporter? importer;
    // 1 while /audit compact runs on the writer thread
    private int compacting;
    private Harmony? harmony;
    private IServerNetworkChannel? serverChannel;
    private readonly List<IDisposable> captures = new();
    private readonly ConcurrentDictionary<string, AuditActionInfo> actions = new();
    private readonly ConcurrentDictionary<string, string> knownPlayers = new();

    private ICoreClientAPI? capi;
    private IClientNetworkChannel? clientChannel;
    private GuiDialogAuditBrowser? dialog;
    // Every block and item, indexed for the item picker. Built once per game session, the first time the picker opens
    private AuditItemCatalog? itemCatalog;
    // Block to inspect once the browser has been created
    private BlockPos? pendingInspect;

    /// <summary>The server-side API for other mods. Null on the client.</summary>
    public IAuditLog? Log => sapi != null ? this : null;

    public IReadOnlyCollection<AuditActionInfo> Actions => actions.Values.ToList();

    public override void Start(ICoreAPI api)
    {
        // Same order on both sides: message ids come from registration order
        api.Network.RegisterChannel(ChannelName)
            .RegisterMessageType<OpenBrowserRequest>()
            .RegisterMessageType<OpenBrowserPacket>()
            .RegisterMessageType<AuditQueryRequest>()
            .RegisterMessageType<AuditQueryResponse>()
            .RegisterMessageType<GiveStackRequest>()
            .RegisterMessageType<GiveStackResult>()
            .RegisterMessageType<TeleportRequest>()
            .RegisterMessageType<LoggedItemCodesRequest>()
            .RegisterMessageType<LoggedItemCodesPacket>();
    }

    #region IAuditLog

    public void Record(AuditRecord record)
    {
        if (record == null || string.IsNullOrEmpty(record.Action)) return;
        // Rows of one player action are merged before they are stored
        if (InteractionFrame.TryHold(record)) return;
        writer?.Enqueue(record);
    }

    public void RegisterAction(string code, AuditCategory category, string? langKey = null)
    {
        if (string.IsNullOrEmpty(code)) return;
        actions[code] = new AuditActionInfo(code, category, langKey);
    }

    /// <summary>Registers an action of a supported mod, which gets a section of its own in the browser, named like the mod.</summary>
    private void RegisterModAction(string modId, string code, AuditCategory category, string langKey)
    {
        actions[code] = new AuditActionInfo(code, category, langKey, sapi!.ModLoader.GetMod(modId)?.Info?.Name ?? modId);
    }

    private void RegisterBuiltinActions()
    {
        RegisterAction(AuditActions.BlockBreak, AuditCategory.Block, "auditmanager:action-block.break");
        RegisterAction(AuditActions.BlockPlace, AuditCategory.Block, "auditmanager:action-block.place");
        RegisterAction(AuditActions.BlockUse, AuditCategory.Block, "auditmanager:action-block.use");
        RegisterAction(AuditActions.BlockChange, AuditCategory.Block, "auditmanager:action-block.change");
        RegisterAction(AuditActions.BlockFall, AuditCategory.Block, "auditmanager:action-block.fall");
        RegisterAction(AuditActions.FireSpread, AuditCategory.Block, "auditmanager:action-fire.spread");
        RegisterAction(AuditActions.FireBurn, AuditCategory.Block, "auditmanager:action-fire.burn");
        RegisterAction(AuditActions.Explosion, AuditCategory.Block, "auditmanager:action-explosion");
        RegisterAction(AuditActions.ExplosionBlock, AuditCategory.Block, "auditmanager:action-explosion.block");
        RegisterAction(AuditActions.BlockIgnite, AuditCategory.Block, "auditmanager:action-block.ignite");
        RegisterAction(AuditActions.BlockReinforce, AuditCategory.Block, "auditmanager:action-block.reinforce");
        RegisterAction(AuditActions.BlockUnreinforce, AuditCategory.Block, "auditmanager:action-block.unreinforce");
        RegisterAction(AuditActions.BlockWeaken, AuditCategory.Block, "auditmanager:action-block.weaken");
        RegisterAction(AuditActions.BlockLock, AuditCategory.Block, "auditmanager:action-block.lock");
        RegisterAction(AuditActions.TextWrite, AuditCategory.Block, "auditmanager:action-text.write");
        RegisterAction(AuditActions.BookWrite, AuditCategory.Item, "auditmanager:action-book.write");
        RegisterAction(AuditActions.BookTranscribe, AuditCategory.Item, "auditmanager:action-book.transcribe");
        RegisterAction(AuditActions.ClaimAdd, AuditCategory.Player, "auditmanager:action-claim.add");
        RegisterAction(AuditActions.ClaimChange, AuditCategory.Player, "auditmanager:action-claim.change");
        RegisterAction(AuditActions.ClaimRemove, AuditCategory.Player, "auditmanager:action-claim.remove");
        RegisterAction(AuditActions.ContainerOpen, AuditCategory.Inventory, "auditmanager:action-container.open");
        RegisterAction(AuditActions.InventoryTake, AuditCategory.Inventory, "auditmanager:action-inv.take");
        RegisterAction(AuditActions.InventoryPut, AuditCategory.Inventory, "auditmanager:action-inv.put");
        RegisterAction(AuditActions.InventoryShuffle, AuditCategory.Inventory, "auditmanager:action-inv.shuffle");
        RegisterAction(AuditActions.Craft, AuditCategory.Inventory, "auditmanager:action-inv.craft");
        RegisterAction(AuditActions.Trade, AuditCategory.Inventory, "auditmanager:action-inv.trade");
        RegisterAction(AuditActions.Auction, AuditCategory.Inventory, "auditmanager:action-inv.auction");
        // Creating items from nothing sits with the other admin powers
        RegisterAction(AuditActions.InventoryCreative, AuditCategory.Admin, "auditmanager:action-inv.creative");
        RegisterAction(AuditActions.InventoryClear, AuditCategory.Admin, "auditmanager:action-inv.clear");
        RegisterAction(AuditActions.PlayerOutfit, AuditCategory.Player, "auditmanager:action-player.outfit");
        RegisterAction(AuditActions.PlayerEquip, AuditCategory.Player, "auditmanager:action-player.equip");
        RegisterAction(AuditActions.ItemDrop, AuditCategory.Item, "auditmanager:action-item.drop");
        RegisterAction(AuditActions.ItemPickup, AuditCategory.Item, "auditmanager:action-item.pickup");
        RegisterAction(AuditActions.GroundPut, AuditCategory.Item, "auditmanager:action-ground.put");
        RegisterAction(AuditActions.GroundTake, AuditCategory.Item, "auditmanager:action-ground.take");
        RegisterAction(AuditActions.PlayerDeath, AuditCategory.Player, "auditmanager:action-player.death");
        RegisterAction(AuditActions.PlayerHurt, AuditCategory.Player, "auditmanager:action-player.hurt");
        RegisterAction(AuditActions.PlayerHealStart, AuditCategory.Player, "auditmanager:action-player.healstart");
        RegisterAction(AuditActions.PlayerHeal, AuditCategory.Player, "auditmanager:action-player.heal");
        RegisterAction(AuditActions.EntityKill, AuditCategory.Entity, "auditmanager:action-entity.kill");
        RegisterAction(AuditActions.EntityDamage, AuditCategory.Entity, "auditmanager:action-entity.damage");
        RegisterAction(AuditActions.EntityPlace, AuditCategory.Entity, "auditmanager:action-entity.place");
        RegisterAction(AuditActions.EntityMount, AuditCategory.Entity, "auditmanager:action-entity.mount");
        RegisterAction(AuditActions.EntityDismount, AuditCategory.Entity, "auditmanager:action-entity.dismount");
        RegisterAction(AuditActions.PlayerKill, AuditCategory.Player, "auditmanager:action-player.kill");
        RegisterAction(AuditActions.PlayerDamage, AuditCategory.Player, "auditmanager:action-player.damage");
        RegisterAction(AuditActions.PlayerJoin, AuditCategory.Player, "auditmanager:action-player.join");
        RegisterAction(AuditActions.PlayerLeave, AuditCategory.Player, "auditmanager:action-player.leave");
        RegisterAction(AuditActions.Chat, AuditCategory.Chat, "auditmanager:action-chat");
        // Both are things a player typed: one group
        RegisterAction(AuditActions.Command, AuditCategory.Chat, "auditmanager:action-command");
        RegisterAction(AuditActions.VanillaAudit, AuditCategory.Vanilla, "auditmanager:action-vanilla.audit");
        // A plain text line from the log like the vanilla ones; "Mods" is for the actions mods register
        RegisterAction(AuditActions.ModAudit, AuditCategory.Vanilla, "auditmanager:action-mod.audit");
        RegisterAction(AuditActions.AdminGive, AuditCategory.Admin, "auditmanager:action-admin.give");
        RegisterAction(AuditActions.AdminTeleport, AuditCategory.Admin, "auditmanager:action-admin.teleport");
        // Read from vanilla's audit lines
        RegisterAction(AuditActions.AdminKick, AuditCategory.Admin, "auditmanager:action-admin.kick");
        RegisterAction(AuditActions.AdminBan, AuditCategory.Admin, "auditmanager:action-admin.ban");
        RegisterAction(AuditActions.AdminUnban, AuditCategory.Admin, "auditmanager:action-admin.unban");
        RegisterAction(AuditActions.AdminGameMode, AuditCategory.Admin, "auditmanager:action-admin.gamemode");
        RegisterAction(AuditActions.AdminPrivilege, AuditCategory.Admin, "auditmanager:action-admin.privilege");
        RegisterAction(AuditActions.AdminConfig, AuditCategory.Admin, "auditmanager:action-admin.config");
    }

    #endregion

    #region Server

    public override bool ShouldLoad(EnumAppSide forSide) => true;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        try
        {
            config = api.LoadModConfig<AuditConfig>(ConfigFile) ?? new AuditConfig();
        }
        catch (Exception e)
        {
            Mod.Logger.Error("Failed to load {0}, using defaults: {1}", ConfigFile, e);
            config = new AuditConfig();
        }
        config.Migrate();
        api.StoreModConfig(config, ConfigFile);
        StackFingerprint.SetExtraIgnoredKeys(config.TrailIgnoredAttributes);
        AuditTrail.SetExtraMachines(config.TrailMachines);

        RegisterBuiltinActions();
        foreach (var p in api.World.AllPlayers) knownPlayers[p.PlayerName] = p.PlayerUID;

        // Records queue up from now on; the writer starts once the savegame (and so the db name) is known
        writer = new AuditWriter(config, Mod.Logger);

        ConnectedClients.Check(api.Logger);
        harmony = new Harmony(Mod.Info.ModID);
        var captureLog = new CaptureLog(api.Logger, this, config, Mod.Info.ModID, knownPlayers) { World = api.World };
        captureLog.PatchCommands(harmony);
        captureLog.PatchChat(harmony);
        captures.Add(captureLog);
        var captureBlocks = new CaptureBlocks(api, this, config);
        captures.Add(captureBlocks);
        captures.Add(new CaptureEntities(api, this, config, harmony, LearnPlayer));
        captures.Add(new CaptureDamage(api, this, config, harmony));
        captures.Add(new CaptureHealing(api, this, config, harmony));
        captures.Add(new CaptureWorldEdits(api, this, config, captureBlocks, harmony));
        captures.Add(new CaptureDirectEdits(api, this, config, captureBlocks, harmony));
        captures.Add(new CaptureFalling(api, this, config, captureBlocks, harmony));
        captures.Add(new CaptureInventory(api, this, config, harmony));
        captures.Add(new CaptureEquip(api, this, config, harmony));
        captures.Add(new CaptureCrafting(api, this, config, harmony));
        captures.Add(new CaptureWorkplaces(api, this, config, harmony));
        captures.Add(new CaptureInventoryOrigins(api, this, config, harmony));
        captures.Add(new CaptureEntityPlacing(api, this, config, harmony));
        captures.Add(new CaptureMounts(api, this, config, harmony));
        captures.Add(new CaptureFarming(api, this, config, harmony));
        captures.Add(new CaptureExplosions(api, this, config, captureBlocks, harmony));
        captures.Add(new CaptureIgniting(api, this, config, captureBlocks, harmony));
        captures.Add(new CaptureReinforcement(api, this, config, captureBlocks, harmony));
        captures.Add(new CaptureWriting(api, this, config, captureBlocks, harmony));
        captures.Add(new CaptureClaims(api, this, config, harmony));
        // Other mods' actions, recorded natively when the mod is there
        if (CaptureCarryOn.Present(api))
        {
            RegisterModAction(CaptureCarryOn.ModId, AuditActions.CarryPickup, AuditCategory.Block, "auditmanager:action-carryon.pickup");
            RegisterModAction(CaptureCarryOn.ModId, AuditActions.CarryPlace, AuditCategory.Block, "auditmanager:action-carryon.place");
            RegisterModAction(CaptureCarryOn.ModId, AuditActions.CarryDrop, AuditCategory.Block, "auditmanager:action-carryon.drop");
            captures.Add(new CaptureCarryOn(api, this, config, harmony));
        }
        if (CaptureWrittenWord.Present(api))
        {
            RegisterModAction(CaptureWrittenWord.ModId, AuditActions.WrittenWordWallPut, AuditCategory.Item, "auditmanager:action-writtenword.wallput");
            RegisterModAction(CaptureWrittenWord.ModId, AuditActions.WrittenWordWallTake, AuditCategory.Item, "auditmanager:action-writtenword.walltake");
            RegisterModAction(CaptureWrittenWord.ModId, AuditActions.WrittenWordDrop, AuditCategory.Item, "auditmanager:action-writtenword.drop");
            RegisterModAction(CaptureWrittenWord.ModId, AuditActions.WrittenWordWear, AuditCategory.Item, "auditmanager:action-writtenword.wear");
            RegisterModAction(CaptureWrittenWord.ModId, AuditActions.WrittenWordWrite, AuditCategory.Item, "auditmanager:action-writtenword.write");
            RegisterModAction(CaptureWrittenWord.ModId, AuditActions.WrittenWordTranscribe, AuditCategory.Item, "auditmanager:action-writtenword.transcribe");
            captures.Add(new CaptureWrittenWord(api, this, config, harmony));
        }
        if (CaptureDead.Present(api))
        {
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadCorpse, AuditCategory.Entity, "auditmanager:action-dead.corpse");
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadLootAll, AuditCategory.Entity, "auditmanager:action-dead.lootall");
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadMove, AuditCategory.Entity, "auditmanager:action-dead.move");
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadButcher, AuditCategory.Entity, "auditmanager:action-dead.butcher");
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadCarve, AuditCategory.Entity, "auditmanager:action-dead.carve");
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadExpire, AuditCategory.Entity, "auditmanager:action-dead.expire");
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadCreate, AuditCategory.Admin, "auditmanager:action-dead.create");
            RegisterModAction(CaptureDead.ModId, AuditActions.DeadReturn, AuditCategory.Admin, "auditmanager:action-dead.return");
            captures.Add(new CaptureDead(api, this, config, harmony));
        }
        if (CaptureDowned.Present(api))
        {
            RegisterModAction(CaptureDowned.ModId, AuditActions.DownedDown, AuditCategory.Player, "auditmanager:action-downed.down");
            RegisterModAction(CaptureDowned.ModId, AuditActions.DownedPassOut, AuditCategory.Player, "auditmanager:action-downed.passout");
            RegisterModAction(CaptureDowned.ModId, AuditActions.DownedWake, AuditCategory.Player, "auditmanager:action-downed.wake");
            RegisterModAction(CaptureDowned.ModId, AuditActions.DownedKnock, AuditCategory.Entity, "auditmanager:action-downed.knock");
            RegisterModAction(CaptureDowned.ModId, AuditActions.DownedRevive, AuditCategory.Entity, "auditmanager:action-downed.revive");
            RegisterModAction(CaptureDowned.ModId, AuditActions.DownedExecute, AuditCategory.Entity, "auditmanager:action-downed.execute");
            RegisterModAction(CaptureDowned.ModId, AuditActions.DownedMove, AuditCategory.Entity, "auditmanager:action-downed.move");
            captures.Add(new CaptureDowned(api, this, config, harmony));
        }
        if (CaptureThievery.Present(api))
        {
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryPick, AuditCategory.Block, "auditmanager:action-thievery.pick");
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryPickFail, AuditCategory.Block, "auditmanager:action-thievery.pickfail");
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryKeyUse, AuditCategory.Block, "auditmanager:action-thievery.keyuse");
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryLockTool, AuditCategory.Block, "auditmanager:action-thievery.locktool");
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryBlast, AuditCategory.Block, "auditmanager:action-thievery.blast");
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryKey, AuditCategory.Item, "auditmanager:action-thievery.key");
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryPickpocket, AuditCategory.Player, "auditmanager:action-thievery.pickpocket");
            RegisterModAction(CaptureThievery.ModId, AuditActions.ThieveryPickpocketFail, AuditCategory.Player, "auditmanager:action-thievery.pickpocketfail");
            captures.Add(new CaptureThievery(api, this, config, captureBlocks, harmony));
        }
        if (CaptureInventoryManager.Present(api))
        {
            RegisterModAction(CaptureInventoryManager.ModId, AuditActions.InventoryManagerOpen, AuditCategory.Admin, "auditmanager:action-inventorymanager.open");
            RegisterModAction(CaptureInventoryManager.ModId, AuditActions.InventoryManagerTake, AuditCategory.Admin, "auditmanager:action-inventorymanager.take");
            RegisterModAction(CaptureInventoryManager.ModId, AuditActions.InventoryManagerPut, AuditCategory.Admin, "auditmanager:action-inventorymanager.put");
            captures.Add(new CaptureInventoryManager(api, this, config, harmony));
        }
        // Its purchases are trades like any other
        if (CaptureVinconomy.Present(api)) captures.Add(new CaptureVinconomy(api, this, config, captureBlocks, harmony));

        api.Event.RegisterEventBusListener(OnEventBusRecord, 0.5, EventBusRecord);
        api.Event.SaveGameLoaded += OnSaveGameLoaded;
        api.Event.PlayerJoin += OnPlayerJoin;
        api.Event.PlayerDisconnect += OnPlayerDisconnect;

        serverChannel = api.Network.GetChannel(ChannelName)
            .SetMessageHandler<OpenBrowserRequest>(OnOpenBrowserRequest)
            .SetMessageHandler<AuditQueryRequest>(OnQueryRequest)
            .SetMessageHandler<GiveStackRequest>(OnGiveRequest)
            .SetMessageHandler<TeleportRequest>(OnTeleportRequest)
            .SetMessageHandler<LoggedItemCodesRequest>(OnLoggedItemCodesRequest);

        RegisterCommands(api);
    }

    private void OnSaveGameLoaded()
    {
        try
        {
            string id = sapi!.WorldManager.SaveGame.SavegameIdentifier;
            string dir = WorldDataPath();
            string file = Path.Combine(dir, "audit.db");
            MoveLegacyDatabase(Path.Combine(GamePaths.DataPath, "AuditManager", $"audit-{id}.db"), file);
            db = new AuditDatabase(file);
            db.Initialize();
            queries = new AuditQueryService(db, config, Mod.Logger);
            var names = LastKnownNames();
            writer!.EnqueueMaintenance(w =>
            {
                int named = w.NameUnnamedPlayers(names);
                if (named > 0) Mod.Logger.Notification("Restored the names of {0} players stored with only their uid.", named);
            });
            writer.Start(db);
            Mod.Logger.Notification("Audit database: {0}", db.FilePath);
        }
        catch (Exception e)
        {
            Mod.Logger.Error("Failed to open the audit database, nothing will be recorded: {0}", e);
            db = null;
        }
    }

    /// <summary>The server's last known name of every player who has been on it, by uid.</summary>
    private Dictionary<string, string> LastKnownNames()
    {
        var names = new Dictionary<string, string>();
        foreach (var kv in sapi!.PlayerData.PlayerDataByUid)
        {
            if (!string.IsNullOrEmpty(kv.Value?.LastKnownPlayername)) names[kv.Key] = kv.Value.LastKnownPlayername;
        }
        return names;
    }

    /// <summary>ModData/AuditManager/&lt;savegame id&gt;, created if missing.</summary>
    private string WorldDataPath() =>
        sapi!.GetOrCreateDataPath(Path.Combine("ModData", "AuditManager", sapi.WorldManager.SaveGame.SavegameIdentifier));

    /// <summary>Moves a database from the old location (AuditManager/audit-&lt;id&gt;.db) with its WAL files, unless one already exists at the new place.</summary>
    private void MoveLegacyDatabase(string oldFile, string newFile)
    {
        if (!File.Exists(oldFile) || File.Exists(newFile)) return;
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(oldFile + suffix)) File.Move(oldFile + suffix, newFile + suffix);
        }
        Mod.Logger.Notification("Moved audit database from {0} to {1}", oldFile, newFile);
    }

    private void OnPlayerJoin(IServerPlayer player) => LearnPlayer(player);

    /// <summary>Remembers the player's name, so log lines naming them are theirs (<see cref="CaptureLog"/>).</summary>
    private void LearnPlayer(IServerPlayer player)
    {
        if (!string.IsNullOrEmpty(player.PlayerName)) knownPlayers[player.PlayerName] = player.PlayerUID;
    }

    private void OnPlayerDisconnect(IServerPlayer player)
    {
        queries?.Forget(player.PlayerUID);
        InteractionFrame.FlushPending(player.PlayerUID);
        foreach (var c in captures.OfType<CaptureBlocks>()) c.Forget(player.PlayerUID);
        foreach (var c in captures.OfType<CaptureInventory>()) c.Forget(player.PlayerUID);
        foreach (var c in captures.OfType<CaptureEquip>()) c.Forget(player.PlayerUID);
    }

    /// <summary>Mods without a compile-time reference record through the event bus. See <see cref="IAuditLog"/>.</summary>
    private void OnEventBusRecord(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (data is not ITreeAttribute tree) return;
        try
        {
            string? action = tree.GetString("action");
            if (string.IsNullOrEmpty(action)) return;
            if (!actions.ContainsKey(action) && Enum.TryParse(tree.GetString("category"), true, out AuditCategory cat))
            {
                RegisterAction(action, cat);
            }

            var rec = AuditRecord.Create(action);
            string? uid = tree.GetString("playeruid");
            string? name = tree.GetString("playername");
            if (uid != null && name == null) name = sapi!.World.PlayerByUid(uid)?.PlayerName;
            rec.By(uid, name);
            if (tree.HasAttribute("x") && tree.HasAttribute("y") && tree.HasAttribute("z"))
            {
                rec.At(tree.GetInt("x"), tree.GetInt("y"), tree.GetInt("z"), tree.GetInt("dim"));
            }
            rec.WithTarget(tree.GetString("target")).Qty(tree.GetInt("qty")).WithText(tree.GetString("text"));

            if (tree["stacks"] is ITreeAttribute stacks)
            {
                foreach (var kv in stacks)
                {
                    if (kv.Value is not ItemstackAttribute isa || isa.value == null) continue;
                    var stack = isa.value;
                    if (stack.Collectible == null) stack.ResolveBlockOrItem(sapi!.World);
                    Enum.TryParse(stacks.GetString(kv.Key + "-role"), true, out AuditStackRole role);
                    rec.Stack(role, stack);
                }
            }
            if (tree["data"] is ITreeAttribute extra)
            {
                foreach (var kv in extra) rec.WithData(kv.Key, kv.Value?.GetValue());
            }
            Record(rec);
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("Ignored malformed {0} event: {1}", EventBusRecord, e.Message);
        }
    }

    private static bool IsAdmin(IServerPlayer? player) => player != null && player.HasPrivilege(Privilege.controlserver);

    private void RegisterCommands(ICoreServerAPI api)
    {
        var parsers = api.ChatCommands.Parsers;
        api.ChatCommands.Create("audit")
            .WithDescription(Lang.Get("auditmanager:command-desc"))
            .RequiresPrivilege(Privilege.controlserver)
            .HandleWith(args =>
            {
                if (args.Caller.Player is not IServerPlayer player) return TextCommandResult.Error(Lang.Get("auditmanager:error-playeronly"));
                SendOpen(player);
                return TextCommandResult.Success();
            })
            .BeginSubCommand("stats")
                .WithDescription(Lang.Get("auditmanager:command-stats-desc"))
                .RequiresPrivilege(Privilege.controlserver)
                .HandleWith(_ => TextCommandResult.Success(StatsText()))
            .EndSubCommand()
            .BeginSubCommand("purge")
                .WithDescription(Lang.Get("auditmanager:command-purge-desc"))
                .RequiresPrivilege(Privilege.controlserver)
                .WithArgs(parsers.Int("days"))
                .HandleWith(args =>
                {
                    int days = (int)args[0];
                    if (days < 0) return TextCommandResult.Error(Lang.Get("auditmanager:error-days"));
                    if (writer == null || db == null) return TextCommandResult.Error(Lang.Get("auditmanager:error-nodb"));
                    string caller = args.Caller.Player?.PlayerName ?? "console";
                    long cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
                    writer.EnqueueMaintenance(w =>
                    {
                        int n = w.DeleteOlderThan(cutoff);
                        Mod.Logger.Audit("{0} purged {1} audit entries older than {2} days", caller, n, days);
                    });
                    return TextCommandResult.Success(Lang.Get("auditmanager:purge-started", days));
                })
            .EndSubCommand()
            .BeginSubCommand("compact")
                .WithDescription(Lang.Get("auditmanager:command-compact-desc"))
                .RequiresPrivilege(Privilege.controlserver)
                .HandleWith(args => StartCompact(args.Caller))
            .EndSubCommand()
            .BeginSubCommand("import")
                .WithDescription(Lang.Get("auditmanager:command-import-desc"))
                .RequiresPrivilege(Privilege.controlserver)
                .BeginSubCommand("eventlogs")
                    .WithDescription(Lang.Get("auditmanager:command-import-eventlogs-desc"))
                    .RequiresPrivilege(Privilege.controlserver)
                    .WithArgs(parsers.All("file"))
                    .HandleWith(args => StartImport(args.Caller, (string)args[0]))
                .EndSubCommand()
                .BeginSubCommand("status")
                    .WithDescription(Lang.Get("auditmanager:command-import-status-desc"))
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(_ => TextCommandResult.Success(importer == null ? Lang.Get("auditmanager:import-none")
                        : (importer.Running ? "" : Lang.Get("auditmanager:import-finished") + " ") + importer.Progress()))
                .EndSubCommand()
                .BeginSubCommand("cancel")
                    .WithDescription(Lang.Get("auditmanager:command-import-cancel-desc"))
                    .RequiresPrivilege(Privilege.controlserver)
                    .HandleWith(_ =>
                    {
                        if (importer?.Running != true) return TextCommandResult.Error(Lang.Get("auditmanager:import-none"));
                        importer.Cancel();
                        return TextCommandResult.Success(Lang.Get("auditmanager:import-cancelling"));
                    })
                .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("testrecord")
                .WithDescription(Lang.Get("auditmanager:command-testrecord-desc"))
                .RequiresPrivilege(Privilege.controlserver)
                .RequiresPlayer()
                .HandleWith(args =>
                {
                    // Exercises the no-dependency event bus route exactly like another mod would
                    var player = (IServerPlayer)args.Caller.Player;
                    var tree = new TreeAttribute();
                    tree.SetString("action", "auditmanager:test");
                    tree.SetString("category", nameof(AuditCategory.Mod));
                    tree.SetString("playeruid", player.PlayerUID);
                    BlockPos pos = player.Entity.Pos.AsBlockPos;
                    tree.SetInt("x", pos.X); tree.SetInt("y", pos.Y); tree.SetInt("z", pos.Z); tree.SetInt("dim", pos.dimension);
                    tree.SetString("text", "Test record through the event bus");
                    var held = player.InventoryManager.ActiveHotbarSlot?.Itemstack;
                    if (held != null)
                    {
                        var stacks = new TreeAttribute();
                        stacks.SetItemstack("0", held.Clone());
                        stacks.SetString("0-role", nameof(AuditStackRole.Other));
                        tree["stacks"] = stacks;
                    }
                    api.Event.PushEvent(EventBusRecord, tree);
                    return TextCommandResult.Success(Lang.Get("auditmanager:testrecord-done"));
                })
            .EndSubCommand();
    }

    /// <summary>
    /// /audit compact: shrinks the database file to the space its entries use, on the writer thread (records queue up
    /// meanwhile). Refused while an import or the startup backfills run, since they free more space afterwards.
    /// </summary>
    private TextCommandResult StartCompact(Caller caller)
    {
        if (db == null || writer == null) return TextCommandResult.Error(Lang.Get("auditmanager:error-nodb"));
        if (importer?.Running == true) return TextCommandResult.Error(Lang.Get("auditmanager:import-running", importer.Progress()));
        if (writer.BackfillsPending) return TextCommandResult.Error(Lang.Get("auditmanager:compact-backfilling", BackfillText(writer)));
        if (Interlocked.CompareExchange(ref compacting, 1, 0) != 0) return TextCommandResult.Error(Lang.Get("auditmanager:compact-running"));

        long before, used;
        try
        {
            before = FileSize(db.FilePath) + FileSize(db.FilePath + "-wal");
            // Pages only partly used count whole, so this errs high: the file usually ends up smaller
            used = db.UsedBytes();
            if (DiskSpace.Shortage(db.FilePath, used) is { } shortage)
            {
                Interlocked.Exchange(ref compacting, 0);
                return TextCommandResult.Error(Lang.Get("auditmanager:compact-nospace", Mb(shortage.Needed), Mb(shortage.Free)));
            }
        }
        catch (Exception e)
        {
            Interlocked.Exchange(ref compacting, 0);
            return TextCommandResult.Error(Lang.Get("auditmanager:compact-failed", e.Message));
        }

        string callerName = caller.Player?.PlayerName ?? "console";
        string callerUid = caller.Player?.PlayerUID ?? "";
        void Report(string message) => sapi!.Event.EnqueueMainThreadTask(() =>
        {
            Mod.Logger.Notification("[compact] {0}", message);
            if (callerUid.Length > 0 && sapi.World.PlayerByUid(callerUid) is IServerPlayer p && p.ConnectionState == EnumClientState.Playing)
            {
                p.SendMessage(GlobalConstants.GeneralChatGroup, message, EnumChatType.Notification);
            }
        }, "auditmanager-compact");

        var database = db;
        writer.EnqueueMaintenance(w =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                w.Compact();
                long after = FileSize(database.FilePath) + FileSize(database.FilePath + "-wal");
                Mod.Logger.Audit("{0} compacted the audit database from {1} to {2} MB", callerName, Mb(before), Mb(after));
                Report(Lang.Get("auditmanager:compact-done", Mb(before), Mb(after), (int)sw.Elapsed.TotalSeconds));
            }
            catch (Exception e)
            {
                Report(Lang.Get("auditmanager:compact-failed", e.Message));
            }
            finally
            {
                Interlocked.Exchange(ref compacting, 0);
            }
        });
        Mod.Logger.Audit("{0} started compacting the audit database", callerName);
        return TextCommandResult.Success(Lang.Get("auditmanager:compact-started", Mb(before)));
    }

    private static long FileSize(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static string Mb(long bytes) => (bytes / (1024.0 * 1024.0)).ToString("0");

    private TextCommandResult StartImport(Caller caller, string file)
    {
        if (db == null) return TextCommandResult.Error(Lang.Get("auditmanager:error-nodb"));
        if (importer?.Running == true) return TextCommandResult.Error(Lang.Get("auditmanager:import-running", importer.Progress()));

        file = file.Trim().Trim('"');
        // Relative names are looked up in this world's data folder (next to the audit database)
        string path = Path.IsPathRooted(file) ? file : Path.Combine(WorldDataPath(), file);
        if (!File.Exists(path)) return TextCommandResult.Error(Lang.Get("auditmanager:import-nofile", path));

        // Snapshots for the worker thread: code lookups and player names
        var world = sapi!.World;
        var blocks = new Dictionary<string, Block>();
        foreach (var b in world.Blocks) if (b?.Code != null && b.Id != 0) blocks[b.Code.ToString()] = b;
        var items = new Dictionary<string, Item>();
        foreach (var i in world.Items) if (i?.Code != null && i.Id != 0) items[i.Code.ToString()] = i;
        var names = LastKnownNames();

        string callerUid = caller.Player?.PlayerUID ?? "";
        void Report(string message) => sapi.Event.EnqueueMainThreadTask(() =>
        {
            Mod.Logger.Notification("[import] {0}", message);
            if (callerUid.Length > 0 && sapi.World.PlayerByUid(callerUid) is IServerPlayer p && p.ConnectionState == EnumClientState.Playing)
            {
                p.SendMessage(GlobalConstants.GeneralChatGroup, message, EnumChatType.Notification);
            }
        }, "auditmanager-import");

        long cutoff = config.RetentionDays > 0 ? DateTimeOffset.UtcNow.AddDays(-config.RetentionDays).ToUnixTimeMilliseconds() : long.MinValue;
        var mapper = new Import.EventLogsMapper(blocks, items, world, names);
        importer = new Import.EventLogsImporter(db, mapper, path, cutoff, config.ImportUtcOffsetHours, Mod.Logger, Report);
        importer.Start();
        Mod.Logger.Audit("{0} started importing {1} into the audit log", caller.Player?.PlayerName ?? "console", path);
        return TextCommandResult.Success(Lang.Get("auditmanager:import-started", path));
    }

    private string StatsText()
    {
        long size = 0;
        try
        {
            if (db != null)
            {
                foreach (var f in new[] { db.FilePath, db.FilePath + "-wal" })
                {
                    if (File.Exists(f)) size += new FileInfo(f).Length;
                }
            }
        }
        catch { /* stats only */ }
        string stats = Lang.Get("auditmanager:stats", writer?.Queued ?? 0, writer?.Written ?? 0, writer?.Dropped ?? 0, (size / (1024.0 * 1024.0)).ToString("0.0"));
        if (writer?.BackfillsPending == true) stats += "\n" + Lang.Get("auditmanager:stats-backfilling", BackfillText(writer));
        return stats;
    }

    private static string BackfillText(AuditWriter writer) => writer.BackfillStatus ?? Lang.Get("auditmanager:backfill-starting");

    private void SendOpen(IServerPlayer player)
    {
        var packet = new OpenBrowserPacket
        {
            PageSize = config.PageSize,
            Actions = actions.Values.OrderBy(a => a.Category).ThenBy(a => a.Code)
                .Select(a => new ActionInfoDto { Code = a.Code, Category = (int)a.Category, LangKey = a.LangKey, ModName = a.ModName, DisabledBy = DisabledBy(a.Code) }).ToList(),
        };
        serverChannel!.SendPacket(packet, player);
    }

    /// <summary>The config setting that stops this action from being recorded, or null when it is recorded.</summary>
    private string? DisabledBy(string code)
    {
        string? Off(params (bool On, string Name)[] settings) => settings.FirstOrDefault(s => !s.On).Name;
        return code switch
        {
            AuditActions.BlockBreak or AuditActions.BlockPlace or AuditActions.BlockChange or AuditActions.BlockFall
                or AuditActions.FireSpread or AuditActions.FireBurn or AuditActions.BlockIgnite
                => Off((config.CaptureBlocks, nameof(AuditConfig.CaptureBlocks))),
            AuditActions.Explosion or AuditActions.ExplosionBlock => Off((config.CaptureExplosions, nameof(AuditConfig.CaptureExplosions))),
            // A reinforced block being broken is noticed by the block capture
            AuditActions.BlockWeaken => Off((config.CaptureBlocks, nameof(AuditConfig.CaptureBlocks)), (config.CaptureReinforcement, nameof(AuditConfig.CaptureReinforcement))),
            AuditActions.BlockReinforce or AuditActions.BlockUnreinforce or AuditActions.BlockLock => Off((config.CaptureReinforcement, nameof(AuditConfig.CaptureReinforcement))),
            AuditActions.TextWrite or AuditActions.BookWrite or AuditActions.BookTranscribe => Off((config.CaptureWriting, nameof(AuditConfig.CaptureWriting))),
            AuditActions.ClaimAdd or AuditActions.ClaimChange or AuditActions.ClaimRemove => Off((config.CaptureLandClaims, nameof(AuditConfig.CaptureLandClaims))),
            // Containers on entities are recorded with the inventory capture, blocks with the block uses
            AuditActions.ContainerOpen => config.CaptureInventory || config.CaptureBlockUse ? null : nameof(AuditConfig.CaptureBlockUse),
            AuditActions.BlockUse => Off((config.CaptureBlockUse, nameof(AuditConfig.CaptureBlockUse))),
            AuditActions.InventoryTake or AuditActions.InventoryPut or AuditActions.GroundTake or AuditActions.GroundPut => Off((config.CaptureInventory, nameof(AuditConfig.CaptureInventory))),
            AuditActions.InventoryShuffle => Off((config.CaptureInventory, nameof(AuditConfig.CaptureInventory)),
                (config.CapturePlayerInventoryShuffles, nameof(AuditConfig.CapturePlayerInventoryShuffles))),
            AuditActions.InventoryCreative => Off((config.CaptureCreative, nameof(AuditConfig.CaptureCreative))),
            AuditActions.InventoryClear or AuditActions.PlayerOutfit or AuditActions.PlayerEquip => Off((config.CaptureInventory, nameof(AuditConfig.CaptureInventory))),
            AuditActions.Craft => Off((config.CaptureCrafting, nameof(AuditConfig.CaptureCrafting))),
            AuditActions.ItemDrop => Off((config.CaptureDrops, nameof(AuditConfig.CaptureDrops))),
            AuditActions.ItemPickup => Off((config.CapturePickups, nameof(AuditConfig.CapturePickups))),
            AuditActions.PlayerDeath => Off((config.CaptureDeaths, nameof(AuditConfig.CaptureDeaths))),
            AuditActions.EntityKill or AuditActions.PlayerKill => Off((config.CaptureEntityKills, nameof(AuditConfig.CaptureEntityKills))),
            AuditActions.EntityDamage or AuditActions.PlayerDamage => Off((config.CaptureEntityDamage, nameof(AuditConfig.CaptureEntityDamage))),
            AuditActions.PlayerHurt => Off((config.CapturePlayerDamageTaken, nameof(AuditConfig.CapturePlayerDamageTaken))),
            AuditActions.PlayerHealStart or AuditActions.PlayerHeal => Off((config.CaptureHealing, nameof(AuditConfig.CaptureHealing))),
            AuditActions.EntityPlace => Off((config.CaptureEntityPlacing, nameof(AuditConfig.CaptureEntityPlacing))),
            AuditActions.EntityMount or AuditActions.EntityDismount => Off((config.CaptureMounts, nameof(AuditConfig.CaptureMounts))),
            AuditActions.CarryPickup or AuditActions.CarryPlace or AuditActions.CarryDrop => Off((config.CaptureCarryOn, nameof(AuditConfig.CaptureCarryOn))),
            _ when AuditActions.IsWrittenWord(code) => Off((config.CaptureWrittenWord, nameof(AuditConfig.CaptureWrittenWord))),
            _ when AuditActions.IsDead(code) => Off((config.CaptureDead, nameof(AuditConfig.CaptureDead))),
            _ when AuditActions.IsDowned(code) => Off((config.CaptureDowned, nameof(AuditConfig.CaptureDowned))),
            AuditActions.ThieveryBlast => Off((config.CaptureThievery, nameof(AuditConfig.CaptureThievery)), (config.CaptureExplosions, nameof(AuditConfig.CaptureExplosions))),
            _ when AuditActions.IsThievery(code) => Off((config.CaptureThievery, nameof(AuditConfig.CaptureThievery))),
            _ when AuditActions.IsInventoryManager(code) => Off((config.CaptureInventoryManager, nameof(AuditConfig.CaptureInventoryManager))),
            AuditActions.PlayerJoin or AuditActions.PlayerLeave => Off((config.CaptureSessions, nameof(AuditConfig.CaptureSessions))),
            AuditActions.Chat => Off((config.CaptureChat, nameof(AuditConfig.CaptureChat))),
            // Commands, admin actions, auctions and other mods' audit lines are read from the server's audit log
            AuditActions.Command or AuditActions.ModAudit or AuditActions.Auction
                or AuditActions.AdminKick or AuditActions.AdminBan or AuditActions.AdminUnban or AuditActions.AdminGameMode
                or AuditActions.AdminPrivilege or AuditActions.AdminConfig
                => Off((config.CaptureVanillaAudit, nameof(AuditConfig.CaptureVanillaAudit))),
            // Trades are captured in full, or else read from vanilla's line; purchases at stalls have their own setting
            AuditActions.Trade => config.CaptureInventory || config.CaptureVanillaAudit || config.CaptureVinconomy && CaptureVinconomy.Present(sapi!) ? null : nameof(AuditConfig.CaptureInventory),
            AuditActions.VanillaAudit => config.CaptureVanillaAudit || config.CaptureVanillaBuildLog ? null : nameof(AuditConfig.CaptureVanillaAudit),
            _ => null,
        };
    }

    private void OnOpenBrowserRequest(IServerPlayer player, OpenBrowserRequest _)
    {
        if (!IsAdmin(player)) return;
        SendOpen(player);
    }

    private void OnQueryRequest(IServerPlayer player, AuditQueryRequest request)
    {
        if (!IsAdmin(player)) return;
        if (queries == null)
        {
            serverChannel!.SendPacket(new AuditQueryResponse { Serial = request.Serial, Error = "nodb" }, player);
            return;
        }
        queries.Submit(player.PlayerUID, request, response =>
        {
            // Network sends happen on the main thread, after checking the admin still is one
            sapi!.Event.EnqueueMainThreadTask(() =>
            {
                if (player.ConnectionState != EnumClientState.Playing || !IsAdmin(player)) return;
                serverChannel!.SendPacket(response, player);
            }, "auditmanager-query");
        });
    }

    /// <summary>
    /// The item picker asks which codes are in the log. They come from the database's in-memory set of stack codes
    /// (only its first use reads the database), and only the ones the client doesn't have yet are sent.
    /// </summary>
    private void OnLoggedItemCodesRequest(IServerPlayer player, LoggedItemCodesRequest request)
    {
        if (!IsAdmin(player) || queries == null) return;
        queries.Run(d => d.LoggedStackCodes(request.Known), result => sapi!.Event.EnqueueMainThreadTask(() =>
        {
            if (player.ConnectionState != EnumClientState.Playing || !IsAdmin(player)) return;
            serverChannel!.SendPacket(new LoggedItemCodesPacket { From = result.From, Codes = result.Codes ?? new List<string>() }, player);
        }, "auditmanager-itemcodes"));
    }

    private void OnGiveRequest(IServerPlayer player, GiveStackRequest request)
    {
        if (!IsAdmin(player)) return;
        if (queries == null)
        {
            serverChannel!.SendPacket(new GiveStackResult { Message = Lang.Get("auditmanager:error-nodb") }, player);
            return;
        }

        // Never trust stack data from the client: load it from our own database
        queries.LoadStack(request.EntryId, request.StackIndex, data => sapi!.Event.EnqueueMainThreadTask(() =>
        {
            if (player.ConnectionState != EnumClientState.Playing || !IsAdmin(player)) return;
            serverChannel!.SendPacket(Give(player, request, data), player);
        }, "auditmanager-give"));
    }

    private GiveStackResult Give(IServerPlayer player, GiveStackRequest request, AuditStackData? data)
    {
        if (data == null) return new GiveStackResult { Message = Lang.Get("auditmanager:give-notfound") };
        ItemStack? stack = data.Restore(sapi!.World);
        if (stack == null) return new GiveStackResult { Message = Lang.Get("auditmanager:give-unknown", data.Code) };
        int logged = data.Quantity;
        if (!string.IsNullOrEmpty(request.ContentPath))
        {
            // An item stored inside the logged one (backpack contents...)
            var nested = StackAttributes.AtPath(stack, request.ContentPath);
            if (nested?.Collectible == null) return new GiveStackResult { Message = Lang.Get("auditmanager:give-notfound") };
            stack = nested.Clone();
            logged = nested.StackSize;
        }

        int max = Math.Max(1, stack.Collectible.MaxStackSize);
        int qty = request.Quantity > 0 ? request.Quantity : logged;
        stack.StackSize = Math.Clamp(qty, 1, Math.Max(max, logged));
        int given = stack.StackSize;

        var record = AuditRecord.Create(AuditActions.AdminGive).By(player).At(player.Entity)
            .WithTarget(stack.Collectible.Code?.ToString() ?? data.Code).Qty(given).Stack(AuditStackRole.Given, stack)
            .WithData("entry", request.EntryId).WithData("stack", request.StackIndex);
        if (!string.IsNullOrEmpty(request.ContentPath)) record.WithData("path", request.ContentPath);

        var toGive = stack.Clone();
        if (!player.InventoryManager.TryGiveItemstack(toGive, true) || toGive.StackSize > 0)
        {
            // Inventory full: drop the rest at the admin's feet
            if (toGive.StackSize > 0) sapi.World.SpawnItemEntity(toGive, player.Entity.Pos.XYZ);
            record.WithData("dropped", toGive.StackSize);
        }
        Record(record);
        Mod.Logger.Audit("{0} took a copy of {1}x{2} from audit entry {3}", player.PlayerName, given, stack.Collectible.Code, request.EntryId);
        return new GiveStackResult { Success = true, Message = Lang.Get("auditmanager:give-done", given, stack.GetName()) };
    }

    private void OnTeleportRequest(IServerPlayer player, TeleportRequest request)
    {
        if (!IsAdmin(player) || player.Entity == null) return;
        if (request.Dimension != 0)
        {
            serverChannel!.SendPacket(new GiveStackResult { Message = Lang.Get("auditmanager:tp-dimension") }, player);
            return;
        }

        var from = player.Entity.Pos.AsBlockPos;
        Record(AuditRecord.Create(AuditActions.AdminTeleport).By(player).At(request.X, request.Y, request.Z)
            .WithData("from", $"{from.X}, {from.Y}, {from.Z}"));
        // On top of the block the entry happened at, centred
        player.Entity.TeleportToDouble(request.X + 0.5, request.Y + 1, request.Z + 0.5);
    }

    #endregion

    #region Client

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        clientChannel = api.Network.GetChannel(ChannelName)
            .SetMessageHandler<OpenBrowserPacket>(OnOpenBrowser)
            .SetMessageHandler<AuditQueryResponse>(r => dialog?.ApplyResponse(r))
            .SetMessageHandler<GiveStackResult>(OnGiveResult)
            .SetMessageHandler<LoggedItemCodesPacket>(p => itemCatalog?.AddLoggedCodes(p.From, p.Codes));

        // Look at a block and press this to see its history (like an inspector tool)
        api.Input.RegisterHotKey(InspectHotkeyCode, Lang.Get("auditmanager:hotkey-inspect"), GlKeys.K, HotkeyType.GUIOrOtherControls, false, true, true);
        api.Input.SetHotKeyHandler(InspectHotkeyCode, _ =>
        {
            if (api.World.Player?.HasPrivilege(Privilege.controlserver) != true)
            {
                api.TriggerIngameError(this, "noprivilege", Lang.Get("auditmanager:error-noprivilege"));
                return true;
            }
            var sel = api.World.Player.CurrentBlockSelection;
            if (sel?.Position == null)
            {
                api.TriggerIngameError(this, "noblock", Lang.Get("auditmanager:error-noblock"));
                return true;
            }
            // Any part of a large block (the top of a cupboard) shows the block's history
            var at = LargeBlocks.MainPos(api.World, sel.Position);
            if (dialog != null)
            {
                dialog.InspectBlock(at);
                if (!dialog.IsOpened()) clientChannel.SendPacket(new OpenBrowserRequest());
            }
            else
            {
                pendingInspect = at.Copy();
                clientChannel.SendPacket(new OpenBrowserRequest());
            }
            return true;
        });

        api.Input.RegisterHotKey(HotkeyCode, Lang.Get("auditmanager:hotkey"), GlKeys.L, HotkeyType.GUIOrOtherControls, false, true, true);
        api.Input.SetHotKeyHandler(HotkeyCode, _ =>
        {
            if (dialog?.IsOpened() == true)
            {
                dialog.TryClose();
                return true;
            }
            if (api.World.Player?.HasPrivilege(Privilege.controlserver) != true)
            {
                api.TriggerIngameError(this, "noprivilege", Lang.Get("auditmanager:error-noprivilege"));
                return true;
            }
            clientChannel.SendPacket(new OpenBrowserRequest());
            return true;
        });

        // Lets the browser fade as a whole (its text, buttons and icons too), not only its background
        AuditOpacity.Patch(Mod.Info.ModID + ".client", Mod.Logger);

        // Held, not pressed: the browser reads its state each frame (see AuditPeek), so it needs no handler
        api.Input.RegisterHotKey(AuditPeek.HotkeyCode, Lang.Get("auditmanager:hotkey-peek"), GlKeys.AltLeft, HotkeyType.GUIOrOtherControls);
    }

    private void OnOpenBrowser(OpenBrowserPacket packet)
    {
        itemCatalog ??= new AuditItemCatalog(capi!, known => clientChannel!.SendPacket(new LoggedItemCodesRequest { Known = known }));
        dialog ??= new GuiDialogAuditBrowser(capi!, q => clientChannel!.SendPacket(q), g => clientChannel!.SendPacket(g), t => clientChannel!.SendPacket(t), itemCatalog);
        dialog.SetActions(packet.Actions, packet.PageSize);
        if (pendingInspect != null)
        {
            dialog.InspectBlock(pendingInspect);
            pendingInspect = null;
        }
        if (!dialog.IsOpened()) dialog.TryOpen();
    }

    private void OnGiveResult(GiveStackResult result)
    {
        if (result.Success) capi!.ShowChatMessage(result.Message);
        else capi!.TriggerIngameError(this, "givefailed", result.Message);
    }

    #endregion

    public override void Dispose()
    {
        importer?.Cancel();
        foreach (var c in captures) c.Dispose();
        captures.Clear();
        harmony?.UnpatchAll(harmony.Id);
        if (capi != null) AuditOpacity.Unpatch();
        InteractionFrame.FlushAllPending();
        queries?.Dispose();
        writer?.Dispose();
        dialog?.Dispose();
        itemCatalog?.Dispose();
        base.Dispose();
    }
}

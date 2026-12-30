namespace AuditManager;

/// <summary>
/// Broad grouping of an action, used for colouring and filtering in the browser.
/// Values are stored in the database, so never renumber them.
/// </summary>
public enum AuditCategory
{
    Other = 0,
    Block = 1,
    Inventory = 2,
    Item = 3,
    Entity = 4,
    Player = 5,
    Chat = 6,
    Command = 7,
    Admin = 8,
    Vanilla = 9,
    Mod = 10,
}

/// <summary>
/// What a stack attached to a record means. Values are stored in the database, so never renumber them.
/// </summary>
public enum AuditStackRole
{
    Other = 0,
    /// <summary>Slot content before the action.</summary>
    Before = 1,
    /// <summary>Slot content after the action.</summary>
    After = 2,
    /// <summary>Taken out of a container/inventory by the actor.</summary>
    Taken = 3,
    /// <summary>Put into a container/inventory by the actor.</summary>
    Put = 4,
    Dropped = 5,
    PickedUp = 6,
    /// <summary>The stack used to place a block.</summary>
    Placed = 7,
    /// <summary>A block (as stack) that was broken.</summary>
    Broken = 8,
    /// <summary>Snapshot of an inventory (e.g. on death, or a broken container's contents).</summary>
    Contents = 9,
    Created = 10,
    Given = 11,
    Sold = 12,
    Bought = 13,
    /// <summary>The container (block, as stack) that items were taken from or put into.</summary>
    Container = 14,
    /// <summary>Used up by the action, such as the ingredients of a craft, or deleted (creative inventory, /clearinv).</summary>
    Consumed = 15,
    /// <summary>Made by the action and left on the ground where it was made, as a dropped item (a full inventory).</summary>
    MadeOnGround = 16,
    /// <summary>Made by the action straight into the block or container at the row's position (clay formed into ground storage).</summary>
    MadeInto = 17,
    /// <summary>A block lifted off its spot whole and carried in the actor's hands (CarryOn), with its contents.</summary>
    Carried = 18,
}

/// <summary>Built-in action codes. Mods should use their own "modid:action" codes.</summary>
public static class AuditActions
{
    public const string BlockBreak = "block.break";
    public const string BlockPlace = "block.place";
    public const string BlockUse = "block.use";
    /// <summary>
    /// A block changed in place by a player's item or interaction: replaced by another (wrench, harvesting...), or its
    /// contents edited, such as chisel voxel edits (data "edit").
    /// </summary>
    public const string BlockChange = "block.change";
    /// <summary>
    /// A block that fell (a cave-in, loose sand): one row where it landed, with where it came from ("from"), on the
    /// player who set it off. It landed as a block (Placed), broke into items (Dropped), or ended some other way (Broken).
    /// </summary>
    public const string BlockFall = "block.fall";
    /// <summary>A fire spreading to a new spot, and a block a fire burned away (Broken), on the player who started the fire.</summary>
    public const string FireSpread = "fire.spread";
    public const string FireBurn = "fire.burn";
    /// <summary>
    /// An explosion, on the player who lit the bomb: the bomb (Container) and the blocks it destroyed (Broken, added up per
    /// kind). Destroyed blocks with data of their own (containers, signs, chiselled blocks) have a
    /// <see cref="ExplosionBlock"/> row each instead, with their contents.
    /// </summary>
    public const string Explosion = "explosion";
    /// <summary>A container or other block with block entity data that an explosion destroyed.</summary>
    public const string ExplosionBlock = "explosion.block";
    /// <summary>A player lighting a block: a bomb, firepit, kiln, forge, coal pile, charcoal pit, torch... (a fire in the open is a placed block).</summary>
    public const string BlockIgnite = "block.ignite";
    /// <summary>A block reinforced with plumb and square, its reinforcement taken off again, and a break that only wore it down.</summary>
    public const string BlockReinforce = "block.reinforce";
    public const string BlockUnreinforce = "block.unreinforce";
    public const string BlockWeaken = "block.weaken";
    /// <summary>A padlock put on a block.</summary>
    public const string BlockLock = "block.lock";
    /// <summary>Text written on a sign, signpost, labelled chest or an entity's plaque, or a chiselled block named. The old text is data "was".</summary>
    public const string TextWrite = "text.write";
    /// <summary>A vanilla book written in or signed (After, and Before when it already had text), and a page copied from one.</summary>
    public const string BookWrite = "book.write";
    public const string BookTranscribe = "book.transcribe";
    /// <summary>A land claim made, changed (its area, description or who may use it) or given up.</summary>
    public const string ClaimAdd = "claim.add";
    public const string ClaimChange = "claim.change";
    public const string ClaimRemove = "claim.remove";

    /// <summary>One of the land claim actions.</summary>
    public static bool IsClaim(string? action) => action is ClaimAdd or ClaimChange or ClaimRemove;

    /// <summary>An action that removes a block with what was in it, whose <see cref="AuditStackRole.Contents"/> fall on the ground.</summary>
    public static bool SpillsFromBlock(string? action) => action is BlockBreak or FireBurn or ExplosionBlock;
    /// <summary>A player opening a container: a block (a chest, a firepit) or one attached to an entity (a crate on a boat, saddlebags on an elk).</summary>
    public const string ContainerOpen = "container.open";
    public const string InventoryTake = "inv.take";
    public const string InventoryPut = "inv.put";
    public const string InventoryShuffle = "inv.shuffle";
    public const string InventoryCreative = "inv.creative";
    /// <summary>A player's inventory emptied by a command (/clearinv, /player ... clearinv): every stack is gone.</summary>
    public const string InventoryClear = "inv.clear";
    /// <summary>The clothes and items a character class starts with, given on character selection (and what they replaced).</summary>
    public const string PlayerOutfit = "player.outfit";
    /// <summary>
    /// A player putting armor or clothes on another (the target, the row's "entityid"): the piece put on (Put), and what
    /// came off for it: into the first player's hand (Taken), on the ground (Contents) or kept by the wearer (Other).
    /// </summary>
    public const string PlayerEquip = "player.equip";
    /// <summary>Items made in the crafting grid: the ingredients used up (Consumed) and the items made (Created).</summary>
    public const string Craft = "inv.craft";
    /// <summary>Items put on the ground as ground storage (shift + right-click), as vanilla calls it.</summary>
    public const string GroundPut = "ground.put";
    /// <summary>Items taken off ground storage.</summary>
    public const string GroundTake = "ground.take";

    /// <summary>A put into a container or onto the ground.</summary>
    public static bool IsPut(string? action) => action is InventoryPut or GroundPut or WrittenWordWallPut;
    /// <summary>A take from a container or off the ground.</summary>
    public static bool IsTake(string? action) => action is InventoryTake or GroundTake or WrittenWordWallTake;

    /// <summary>
    /// The block code of items set down on the ground, not a container: ground storage, and the item piles
    /// (coalpile, firewoodpile, ingotpile, peatpile, plankpile, platepile, and mod piles named the same way).
    /// </summary>
    public static bool IsOnGround(string? blockCode)
    {
        if (string.IsNullOrEmpty(blockCode)) return false;
        int colon = blockCode.IndexOf(':');
        string path = blockCode.Substring(colon + 1);
        if (path.StartsWith("groundstorage", System.StringComparison.Ordinal)) return true;
        int dash = path.IndexOf('-');
        string first = dash >= 0 ? path.Substring(0, dash) : path;
        return first.Length > "pile".Length && first.EndsWith("pile", System.StringComparison.Ordinal);
    }
    /// <summary>
    /// A trade with a trader (bought and sold stacks, gears paid or received) or an exchange in an NPC dialogue. Also a
    /// purchase at a player's stall (Vinconomy, see CaptureVinconomy), at the stall and without an "entityid"
    /// (<see cref="IsStallTrade"/>): the goods come out of the stall (Bought; Contents when they fell on the ground),
    /// the payment goes into it (Sold) or is gone (Consumed).
    /// </summary>
    public const string Trade = "inv.trade";
    /// <summary>
    /// Data of a purchase at a stall: the block ("x,y,z,dim") the payment went into and the one the goods came out of, when
    /// that is not the stall but its shop's register; and "true" when an admin shop made the goods out of nothing.
    /// </summary>
    public const string PaidTo = "paid to", StockFrom = "stock from", AdminShop = "admin shop";

    /// <summary>A purchase at a stall: a trade that isn't with an entity.</summary>
    public static bool IsStallTrade(string? action, long entityId, bool hasPosition) => action == Trade && entityId == 0 && hasPosition;
    /// <summary>Placing, buying or collecting an auction at the auction house.</summary>
    public const string Auction = "inv.auction";
    public const string ItemDrop = "item.drop";
    public const string ItemPickup = "item.pickup";
    public const string PlayerDeath = "player.death";
    public const string EntityKill = "entity.kill";
    /// <summary>A player hurting an entity: one row per fight, with the hits and total damage.</summary>
    public const string EntityDamage = "entity.damage";
    /// <summary>The same for a player killing or hurting another player.</summary>
    public const string PlayerKill = "player.kill";
    public const string PlayerDamage = "player.damage";
    /// <summary>A player hurt by an entity (a mob, an animal): one row per fight, the entity is the target.</summary>
    public const string PlayerHurt = "player.hurt";
    /// <summary>
    /// A player beginning to apply a healing item (Other) to themself, another player or an animal, and the same once it
    /// is applied: the item is used up (Consumed), data "health" is what it gives. One broken off has only the first row.
    /// </summary>
    public const string PlayerHealStart = "player.healstart";
    public const string PlayerHeal = "player.heal";

    /// <summary>One of the healing actions.</summary>
    public static bool IsHealing(string? action) => action is PlayerHealStart or PlayerHeal;
    /// <summary>A player placing an item that becomes an entity: launching a raft or boat, setting up an armor stand...</summary>
    public const string EntityPlace = "entity.place";
    /// <summary>A player mounting or dismounting a boat, cart, sled, rideable animal, bed, seat...</summary>
    public const string EntityMount = "entity.mount";
    public const string EntityDismount = "entity.dismount";

    /// <summary>A kill or a fight: the target is the one killed or hurt, or (<see cref="PlayerHurt"/>) the one who did it.</summary>
    public static bool IsFight(string? action) => action is EntityKill or EntityDamage or PlayerKill or PlayerDamage or PlayerHurt;

    public const string PlayerJoin = "player.join";
    public const string PlayerLeave = "player.leave";
    public const string Chat = "chat";
    public const string Command = "command";
    /// <summary>A line of the server's audit log, or of its build log (data "log": "build").</summary>
    public const string VanillaAudit = "vanilla.audit";
    public const string AdminGive = "admin.give";
    public const string AdminTeleport = "admin.teleport";
    public const string AdminKick = "admin.kick";
    public const string AdminBan = "admin.ban";
    public const string AdminUnban = "admin.unban";
    public const string AdminGameMode = "admin.gamemode";
    /// <summary>Roles and privileges granted, revoked or denied.</summary>
    public const string AdminPrivilege = "admin.privilege";
    public const string AdminConfig = "admin.config";
    public const string ModAudit = "mod.audit";

    // CarryOn (recorded natively when that mod is installed, see CaptureCarryOn)
    /// <summary>A block picked up whole with CarryOn: the block (Carried) and its contents go into the player's hands.</summary>
    public const string CarryPickup = "carryon.pickup";
    /// <summary>A carried block placed down with CarryOn: the block (Placed) and its contents.</summary>
    public const string CarryPlace = "carryon.place";
    /// <summary>A carried block the player let go of (death, damage): placed where it fell, or dropped as items or an entity.</summary>
    public const string CarryDrop = "carryon.drop";

    /// <summary>One of CarryOn's actions.</summary>
    public static bool IsCarry(string? action) => action is CarryPickup or CarryPlace or CarryDrop;

    // Written Word (recorded natively when that mod is installed, see CaptureWrittenWord). Laying sheets
    // down and taking them back are "Put on ground" and "Took from ground"; a lectern is a container like any other.
    /// <summary>A sheet pinned to a wall, where it is an entity of its own (Put), and taken off it (Taken).</summary>
    public const string WrittenWordWallPut = "writtenword.wallput";
    public const string WrittenWordWallTake = "writtenword.walltake";
    /// <summary>Sheets or a book that came off what held them (a pile, a wall, a lectern) and dropped: lost support,
    /// knocked off a wall, or broken without a "Broke block" row. What dropped is the Contents.</summary>
    public const string WrittenWordDrop = "writtenword.drop";
    /// <summary>A placed sheet that wore away outdoors: it is gone (Consumed).</summary>
    public const string WrittenWordWear = "writtenword.wear";
    /// <summary>Text or sketches written on sheets or in a book, or a signature (data "signed"): the items as they are afterwards (After).</summary>
    public const string WrittenWordWrite = "writtenword.write";
    /// <summary>A sheet or book copied onto blanks: the blanks (Consumed), the copies (Created) and the source (Other).</summary>
    public const string WrittenWordTranscribe = "writtenword.transcribe";

    /// <summary>One of Written Word's own actions.</summary>
    public static bool IsWrittenWord(string? action)
        => action is WrittenWordWallPut or WrittenWordWallTake or WrittenWordDrop or WrittenWordWear or WrittenWordWrite or WrittenWordTranscribe;

    // Dead (recorded natively when that mod is installed, see CaptureDead). A corpse's rows have a lasting id made from
    // Dead's corpse id as their "entityid". A death whose items went into a corpse has them as Put on its own row.
    /// <summary>A corpse that came some time after the death (the player could still be revived): what went into it (Put).</summary>
    public const string DeadCorpse = "dead.corpse";
    /// <summary>All of a corpse looted at once: what the player got (Taken) and what didn't fit and fell (Contents).</summary>
    public const string DeadLootAll = "dead.lootall";
    /// <summary>
    /// A corpse moved: dragged somewhere else ("from" is where it was), hung on a hook, taken down, put on an animal's
    /// back or unloaded. Which one is its data <see cref="HowKey"/>.
    /// </summary>
    public const string DeadMove = "dead.move";
    /// <summary>A corpse butchered: what it gave (MadeOnGround). Data "stage": skinned, or quartered or harvested, after which it is gone.</summary>
    public const string DeadButcher = "dead.butcher";
    /// <summary>Text carved into a corpse.</summary>
    public const string DeadCarve = "dead.carve";
    /// <summary>A corpse that rotted away: what was in it fell (Contents).</summary>
    public const string DeadExpire = "dead.expire";
    /// <summary>/dead create: a player's items put into a corpse (Put), on that player's row.</summary>
    public const string DeadCreate = "dead.create";
    /// <summary>/dead return: a corpse's items given back (Taken; Contents fell), on the row of the player who got them.</summary>
    public const string DeadReturn = "dead.return";

    /// <summary>One of the Dead mod's own actions.</summary>
    public static bool IsDead(string? action)
        => action is DeadCorpse or DeadLootAll or DeadMove or DeadButcher
            or DeadCarve or DeadExpire or DeadCreate or DeadReturn;
    /// <summary>A Dead action whose Contents fell out of the corpse onto the ground.</summary>
    public static bool SpillsFromCorpse(string? action) => action is DeadLootAll or DeadReturn or DeadExpire;

    // Downed (recorded natively when that mod is installed, see CaptureDowned). The row's "entityid" is the downed
    // player's lasting id. How a downed player died is the "ended" of their "Died" row.
    /// <summary>A player who was downed, on their own row: the target is who or what did it.</summary>
    public const string DownedDown = "downed.down";
    /// <summary>A player downing another (the target), with the fight's hits and damage.</summary>
    public const string DownedKnock = "downed.knock";
    /// <summary>A downed player revived: the healing item is used up (Consumed).</summary>
    public const string DownedRevive = "downed.revive";
    /// <summary>A downed player executed. Takes the place of the executioner's kill row.</summary>
    public const string DownedExecute = "downed.execute";
    /// <summary>
    /// A downed player moved: dragged somewhere else ("from" is where they were), put on an animal's back or taken off
    /// it. Which one is its data <see cref="HowKey"/>.
    /// </summary>
    public const string DownedMove = "downed.move";
    /// <summary>A player who bled out but passed out instead of dying, and who came round from it.</summary>
    public const string DownedPassOut = "downed.passout";
    public const string DownedWake = "downed.wake";

    /// <summary>One of the Downed mod's own actions.</summary>
    public static bool IsDowned(string? action)
        => action is DownedDown or DownedKnock or DownedRevive or DownedExecute or DownedMove or DownedPassOut or DownedWake;

    // Thievery (recorded natively when that mod is installed, see CaptureThievery). A breaching charge going off is an
    // "Explosion" row like any bomb's. "now" is whether the lock is locked or unlocked afterwards, "lock" its type.
    /// <summary>A lock picked open (or shut) with a lockpick or skeleton key. A ruin's lock can give loot: put into its container (MadeInto) or dropped (MadeOnGround).</summary>
    public const string ThieveryPick = "thievery.pick";
    /// <summary>A lock the player failed to pick: they can't try again for a while ("locked out").</summary>
    public const string ThieveryPickFail = "thievery.pickfail";
    /// <summary>A lock opened or shut with its key.</summary>
    public const string ThieveryKeyUse = "thievery.keyuse";
    /// <summary>
    /// A key given a lock's id or a name (Before and After), or copied into a mold on the ground (the blank mold Consumed,
    /// the mold of the key MadeInto its place). Which one is its data <see cref="HowKey"/>.
    /// </summary>
    public const string ThieveryKey = "thievery.key";
    /// <summary>A lock's id copied onto a lock tool, or the tool's id given to a lock (data <see cref="HowKey"/>): only its own keys open it then.</summary>
    public const string ThieveryLockTool = "thievery.locktool";
    /// <summary>A player pickpocketing another (the target, the row's "entityid"): the items came out of the other's inventory (Taken; Contents when they fell).</summary>
    public const string ThieveryPickpocket = "thievery.pickpocket";
    public const string ThieveryPickpocketFail = "thievery.pickpocketfail";
    /// <summary>A reinforced block that a bomb or breaching charge left standing, but that lost its lock ("lock lost") or some of its contents (Consumed).</summary>
    public const string ThieveryBlast = "thievery.blast";

    /// <summary>One of the Thievery mod's own actions.</summary>
    public static bool IsThievery(string? action)
        => action is ThieveryPick or ThieveryPickFail or ThieveryKeyUse or ThieveryKey or ThieveryLockTool
            or ThieveryPickpocket or ThieveryPickpocketFail or ThieveryBlast;

    // InventoryManager (recorded natively when that mod is installed, see CaptureInventoryManager). Rows of an admin about
    // the player (the target, the row's "entityid") whose inventory it is, who can be offline. The codes keep the ID the mod
    // had at first ("inventorymanager"), as rows already in the log have them.
    /// <summary>An admin opening another player's inventory.</summary>
    public const string InventoryManagerOpen = "inventorymanager.open";
    /// <summary>An admin taking items out of another player's inventory (Taken), and putting items into it (Put; MadeInto when made in creative mode).</summary>
    public const string InventoryManagerTake = "inventorymanager.take";
    public const string InventoryManagerPut = "inventorymanager.put";

    /// <summary>One of the InventoryManager mod's own actions.</summary>
    public static bool IsInventoryManager(string? action) => action is InventoryManagerOpen or InventoryManagerTake or InventoryManagerPut;

    public const string KeyBound = "bound to lock", KeyNamed = "named", KeyImprinted = "imprinted in mold";
    public const string LockCopied = "copied", LockPasted = "pasted";

    /// <summary>An action whose <see cref="AuditStackRole.Consumed"/> stacks were in the block at its position, not with the player.</summary>
    public static bool ConsumesFromBlock(string? action) => action is WrittenWordWear or ThieveryBlast or ThieveryKey;

    // How a corpse or downed player was moved, and how far a corpse was butchered
    public const string HowKey = "how", StageKey = "stage";
    public const string Dragged = "dragged", HungUp = "hung up", TakenDown = "taken down", Stowed = "stowed", Unloaded = "unloaded";
    public const string Skinned = "skinned", Quartered = "quartered", Harvested = "harvested";

    /// <summary>An action code of an older version, the one it became, and the data that says what the old code did.</summary>
    internal sealed record Renamed(string Old, string New, string? Key = null, string? Value = null);

    /// <summary>Codes merged into others. Stored entries are converted in the background (<see cref="AuditDbWriter.BackfillActions"/>).</summary>
    internal static readonly Renamed[] RenamedActions =
    {
        new("entity.open", ContainerOpen),
        new("block.edit", BlockChange),
        new("vanilla.build", VanillaAudit, "log", "build"),
        new("writtenword.lecternput", InventoryPut),
        new("writtenword.lecterntake", InventoryTake),
        new("writtenword.sign", WrittenWordWrite),
        new("dead.drag", DeadMove, HowKey, Dragged),
        new("dead.hang", DeadMove, HowKey, HungUp),
        new("dead.takedown", DeadMove, HowKey, TakenDown),
        new("dead.stow", DeadMove, HowKey, Stowed),
        new("dead.unstow", DeadMove, HowKey, Unloaded),
        new("dead.skin", DeadButcher, StageKey, Skinned),
        new("dead.quarter", DeadButcher, StageKey, Quartered),
        new("dead.harvest", DeadButcher, StageKey, Harvested),
        new("downed.drag", DownedMove, HowKey, Dragged),
        new("downed.stow", DownedMove, HowKey, Stowed),
        new("downed.unstow", DownedMove, HowKey, Unloaded),
    };
}

/// <summary>
/// Display information about a registered action. <paramref name="ModName"/> is the mod a natively supported action belongs to:
/// the browser lists it in that mod's own section instead of its category's. The category still decides its colour.
/// </summary>
public sealed record AuditActionInfo(string Code, AuditCategory Category, string? LangKey, string? ModName = null);

# AuditManager

A structured audit log for Vintage Story servers, with an in-game browser for admins (players with the `controlserver` privilege).

## What it records

| Source | How | Action codes |
|---|---|---|
| Block break / place | `BreakBlock` (before removal: block, pick stack, container contents, block entity data) + `DidBreakBlock` / `DidPlaceBlock` | `block.break`, `block.place` |
| Using and opening blocks | `DidUseBlock`. A right-click that opened a container (chest, vessel, firepit, quern, barrel...) is "Opened container", the same action as for a crate on a boat or a corpse; doors, levers and the rest are "Used block". A click that moved an item is the put or take row instead. A click on any part of a large block (the top of a cupboard, a trunk's other half, the upper part of a door) is one on the block itself, at the spot it stands, and so is breaking it. Looking at any part and pressing the inspect key shows that spot's history. `CaptureBlockUse: false` leaves both out for blocks | `block.use`, `container.open` |
| Falling blocks | Cave-ins, sand and gravel: one row where the block landed, with where it fell `from`, on the player who set it off | `block.fall` |
| Fire | A fire spreading and the blocks it burns away, on the player who lit it. Lighting it is a placed block | `fire.spread`, `fire.burn` |
| Explosions | Harmony patches on `ServerMain.CreateExplosion` and every `Block.OnBlockExploded`: one row at the bomb, on the player who lit it (also for bombs it sets off), with the destroyed blocks counted per kind, the `radius` and how many reinforced blocks `withstood` it. Where each block stood is kept in the row's extra data. Destroyed containers and other blocks with data have a row of their own at their spot, with their contents; the browser stacks them under the explosion. Kills, deaths and damage by the blast go to the same player, with the bomb as the weapon | `explosion`, `explosion.block` |
| Lighting blocks | Harmony prefix/postfix on torches and firestarters: bombs, firepits, kilns, forges, ovens, bloomeries, coal and firewood piles, charcoal pits, torches that went out. Only when the block was really lit. Off with `CaptureBlocks` | `block.ignite` |
| Reinforcement and locks | Harmony patches on `ModSystemBlockReinforcement`: reinforcing (with the material), taking it off (with the padlock given back) and padlocks put on, with the `strength` and whose it is (`owner`, `group`) when it is not the player's own. Breaking a reinforced block only wears it down, and is "Damaged reinforcement" with the strength left, not "Broke block" | `block.reinforce`, `block.unreinforce`, `block.weaken`, `block.lock` |
| Writing | Saved texts of signs, signposts, labelled chests, plaques on entities and names of chiselled blocks, with what they said before (`was`). Vanilla books written in or signed, with the book before and after, and pages copied. Saves that change nothing are left out | `text.write`, `book.write`, `book.transcribe` |
| Land claims | Harmony patches on `ServerWorldMap`: claims made, changed and given up, with the area, the owner as the target, the name, and for a change the old area and who was `granted` or `revoked` access. The player who typed the `/land` command is the actor, and the command is on the row. Claims the world makes for its own structures are left out. The old claim is kept in the row's extra data | `claim.add`, `claim.change`, `claim.remove` |
| Inventory transfers | Harmony prefix/postfix on `InventoryNetworkUtil.HandleClientPacket`: snapshot of the player's opened inventories, diffed after the click/drag/shift-click | `inv.take`, `inv.put`, `inv.shuffle` (moves within a player's own inventories, followed through the cursor: "hotbar 1 -> backpack 5"). Items that trade places, as with the offhand key, are one row that says where each went. |
| Armor and clothes put on by right-click | What the player wears, compared around `CollectibleObject.OnHeldUseStart` and `OnHeldUseStop` (the end, for mods where it takes time, such as the DonningTime mod). On themself it is a move row ("hotbar 1 -> character 14"); put on another player it is a row about that player, and following the item goes on with them. What had to come off is on the same row | `inv.shuffle`, `player.equip` |
| Right-click transfers | the same diff around block interactions, held item uses on blocks and entity interactions: firepits, shelves, tool racks, bloomeries, armor stands... Blocks and entities that keep items outside a container (anvils, molds, pie and cheese slices, lantern glass, boat crates) get the same rows from vanilla's "Put/Took" line, with the exact stack from the player's own inventory | `inv.take`, `inv.put` |
| Ground storage and piles | the same diff, for items set down on the ground with shift + right-click and item piles (coal, firewood, ingots, peat, planks, plates). As in vanilla, it is the ground, not a container: no container icon | `ground.put`, `ground.take` |
| Crafting | Harmony prefix/finalizer on `ItemSlotCraftingOutput.TryPutInto` / `FlipWith`, counting what `TryPutIntoNoEvent` (and a shift-craft's leftovers) hands out, with the grid's ingredient slots diffed around it: the ingredients used up and the items made. The crafts of one click or shift-click are one row, and the inventory diff leaves them out, so a craft is not also a move. What a shift-click crafts straight into an open container is on the same row, which is then at that container. Tools that only lose durability are not counted as used up | `inv.craft` |
| Creative items | the same diff, plus a postfix on `ServerSystemInventory.HandleCreateItemstack` | `inv.creative` |
| Drops / pickups | `OnEntitySpawn` of `EntityItem` with `byPlayerUid`, the `onitemcollected` bus event; aggregated per player every 0.5 s. Things picked up by right-click are pickups too: loose stones and sticks, harvests, boats, armor stands, straw dummies | `item.drop`, `item.pickup` |
| Trades | a prefix/postfix on `InventoryTrader.TryBuySell`: the bought and sold stacks, and the gears from vanilla's line. Items given or taken in an NPC dialogue come from vanilla's line | `inv.trade` |
| Deaths / kills | `OnEntityDeath`, with a full inventory snapshot of the player. A player killed by a player gives the victim's death row and the killer's kill row ("Killed player", an action of its own) | `player.death`, `entity.kill`, `player.kill` |
| Damage | Harmony prefix/finalizer on every `ReceiveDamage` override: the health a player's hit took (after armor), by melee or a projectile they fired. Hits on the same entity are one row per fight, until no hit for `DamageMergeSeconds` (10 s); the row has the hits, total damage, damage types and the weapons used. A fight that ends in a kill goes on the kill row instead. Damage a player takes from an entity (mobs, animals, their projectiles) is the same, with the entity as the target and the death row taking in a fatal fight; falls, drowning, fire and other damage from no entity are not recorded. Player on player damage is only the attacker's row ("Damaged player") | `entity.damage`, `player.damage`, `player.hurt` |
| Placing entities | Items that become an entity when placed: rafts and boats launched, armor stands, straw dummies, creatures. `OnEntitySpawn` during a held item use (`CollectibleObject.OnHeldUseStart`), for the entity the held item stands for. Following the item goes on through the entity, by its id, to whoever picks it up. `CaptureEntityPlacing: false` turns it off | `entity.place` |
| Mounting | Harmony postfixes on `EntityAgent.TryMount` / `TryUnmount` (boats, carts, sleds, animals, beds, seats) | `entity.mount`, `entity.dismount` |
| Player corpses ([Dead](https://mods.vintagestory.at/dead) mod, when installed) | Dead's methods, found by name and patched. What a dead player carried goes into their corpse on the "Died" row itself; if the player can still be revived, the corpse is a row of its own once it appears. Opening a corpse and moving single items are the usual open, take and put rows, named "Bob's corpse". Dragging, hanging, taking down, stowing and unloading one are "Moved corpse" (`how`), skinning, quartering and harvesting "Butchered corpse" (`stage`, with its drops). Looting all, carving, rotting away (with what fell out) and `/dead create` / `/dead return` have their own. Dead's log lines for these are left out. Closing a corpse is not recorded. `CaptureDead: false` records Dead's lines as text instead | `dead.*`, `player.death`, `container.open`, `inv.take`, `inv.put` |
| Downed players ([Downed](https://mods.vintagestory.at/downed) mod, when installed) | Downed's methods, found by name and patched. A player downed by a player gives both a row, like a kill, with the fight's hits and damage; by a creature or a fall, only the downed player. Reviving (with the healing item used up), executing, dragging (from where), stowing on an animal and unloading are rows of the player who did them (the last three are "Moved player", with `how`), and replace the mounting rows of the one it was done to. An execution replaces the "Killed player" row. The "Died" row says how it `ended`: executed, bled out or gave up, and what was chosen or decided after bleeding out. Passing out and coming round have their own. `/downed make`, `revive` and `execute` are one row with the command. Downed's log lines for these are left out. Cancelled attempts and blood stains are not recorded. `CaptureDowned: false` records Downed's lines as text instead | `downed.*`, `player.death`, `player.kill` |
| Locks, keys and pickpocketing ([Thievery](https://mods.vintagestory.at/thievery) mod, when installed) | Thievery's methods, found by name and patched, as it logs almost nothing itself. Picking a lock (with the pick or skeleton key used, the `lock`'s type, its `owner`, and if it is `now` locked or unlocked), a failed pick with how long the player is `locked out`, and using a key. What a ruin's lock gives for being opened is on its row. "Made key" is a blank key bound to a lock, a key named, or one copied into a mold (`how`). A lock tool's copy and paste. Pickpocketing is the thief's row about the victim, so following an item or the victim goes through it; a failed attempt has its own. A breaching charge going off is an explosion like any bomb's, with how many blocks' reinforcement it weakened or took off. A reinforced container that a charge or bomb left standing but robbed of its lock or some of its contents is "Damaged by blast". Clicking a chest with a lockpick, key or lock tool in hand is not recorded as opening it, and keys and molds taken off Thievery's key molds are recorded as from any other mold. Attempts broken off, and charges that fizzle out in someone's claim, are not recorded. `CaptureThievery: false` leaves all of these out | `thievery.*`, `explosion` |
| Purchases at stalls ([Vinconomy](https://mods.vintagestory.at/vinconomy) mod, when installed) | Vinconomy's methods, found by name and patched (6.0, for game 1.22). A purchase at any of its stalls, in the dialog or by right-click, is a trade at the stall, on the buyer: the goods, what was paid (coupons too), and the shop's `owner`. The payment mostly goes to the shop's register: `paid to` is where, and `stock from` is the register that a teller's goods came out of. Following an item goes through both. What an admin shop sells (`admin shop`) is made there, and a payment no register takes is gone. A bowl or bucket that was filled is used up, and the full one is bought. A refused purchase is not recorded as a trade. Without `CaptureVinconomy`, a purchase only shows as a stall opened or used | `inv.trade` |
| Sessions | `PlayerJoin` / `PlayerDisconnect` | `player.join`, `player.leave` |
| Every vanilla audit line | `Logger.EntryAdded` (`server-audit.log`). Kicks, bans, game modes, privileges, server config changes and auctions get actions of their own, with the admin as the actor and the player as the target. A player named anywhere in a line is its actor. The rest are "Server log line", with `log: build` for lines of the build log | `vanilla.audit`, `command`, `mod.audit`, `admin.kick`, `admin.ban`, `admin.unban`, `admin.gamemode`, `admin.privilege`, `admin.config`, `inv.auction` |
| Chat | `Logger.EntryAdded` (`server-chat.log`). What a chat mod writes there itself (The Basics' proximity chat, with nicknames) is recorded for the player whose message `ServerMain.HandleChatMessage` is handling, whatever name the line has. A message said with a command (`/me`, `/yell`, `/ooc`) is one chat row, with the `command` | `chat` |

One action is one row, and the same kind of action gets the same row whatever the block keeps its items in. The rows a player action produces are held until it ends and merged (`InteractionFrame`): a put/take replaces vanilla's "Put/Took" line and the "Used block" row, and a pile it created or emptied. Without a container change, vanilla's line becomes the put, take or pickup row, with the used block or entity as the container. Without a line either (mods' blocks that keep items in a way of their own, like a stew stove's firewood), what left or reached the player's inventory during the click does, except what the block used up, such as fertilizer, daub or a sign's charcoal: that is on the "Used block" row. So does such a line about an entity that a mod logs outside any interaction (crates stowed on a boat). A held interaction such as harvesting stays one row until it ends. A kick's reason goes on the "Left" row, and a trade's gears on the "Traded" row. Vanilla's lines for joins, AFK kicks, deaths, kills, player on player damage, chutes, broken containers and fires a torch lit are skipped or merged while their structured capture is on.

Every stack is stored as the exact `ItemStack.ToBytes()` output plus its code, so all attributes survive (durability, contents, temperature, nutrition and so on), even if the mod set changes later.

## Using it

- `/audit` or **Ctrl+Shift+L** opens the browser. The **Filters** panel on the right narrows the results by player, text, item code, time and location. For time, type a **From** and/or **To** range as `yyyy-mm-dd hh:mm` in local time (a date alone covers the whole day, and a To minute includes that whole minute). The **Actions** panel on the left lets you select any number of actions (none selected means all). They are grouped by category, and each supported mod that is installed has a section of its own, named after the mod. Clicking a section's title selects all of its actions, or clears them when all are selected already. Both panels start shut, as a narrow strip with the panel's name on its side and an arrow button that opens it (clicking the name does the same); an open panel has the arrow button in the same place, next to the list, so a second click shuts it again. While a panel is shut its strip shows how many of its filters or actions are set. Pages load as you scroll.
- In each row, click the **player** or **action** to filter by it. Clicking the **coordinates** opens a small menu: **Teleport here** puts you on top of that block (audited as `admin.teleport`), and **Set as location** filters by exactly that block.
- **Location:** use **Pick block** and then left-click a block in the world (right-click cancels). **My position** filters around you, and **Anywhere** clears it. The *Radius* slider sets "This block" or a radius around the chosen location. A radius searches a ball: every block within that straight-line distance, not a box. With no location chosen, the ball is centred on you. While the browser is open, the searched ball is outlined in the world, for you only (nothing is sent to the server). Hovering a row outlines its block the same way.
- **← and →** (under the list, next to Settings) go back and forward through the views you have seen, like a web browser; the mouse's back and forward buttons do the same over the browser. A view is its filters, actions, location and what is followed. Going back shows it as you left it, with the same rows loaded, the same stacks open and the list scrolled to the same place, without querying again (**Refresh** brings it up to date). Changing anything after going back forgets the views ahead. The last 20 views are kept each way until the game is closed, also across closing and opening the browser.
- **Settings** (under the list, bottom left) holds the options for this client, and they are remembered on it:
  - **Absolute coordinates** shows world block positions instead of positions relative to the map middle, as in-game (the default).
  - **Default radius for My position** sets the radius that **My position** uses (16 blocks by default).
  - **Clear filters when the browser opens** empties the player, text, item, time and action filters each time, but keeps a block picked or inspected in the world.
- **Ctrl+Shift+K** while looking at a block opens the browser showing that block's history.
- **Following** shows where something has been and where it ended up. While following, a bar above the list says what is followed and where it was last seen, with **Go there** (teleports to that spot) and **Stop following**.
  - **An item:** click its icon, then **Follow**. The list shows its trail, newest first like every other list. Each row starts with where the item came from and went to ("Chest → Alice"), every place on the trail is outlined in the world, and lines with arrowheads join the places in the order the item went through them, with a small marker running along them from the oldest place to the newest. The trail walks both ways from the row you picked, one holder to the next. A player's next put, drop, sale, placement or death. A container's next take, or its break. A drop's next pickup within 8 blocks and 15 minutes. A placed block's break. A trader's next sale. The trail ignores the other filters. **Show all similar** lists every row with an identical item instead, together with the other filters.
  - **An entity** (boat, cart, animal, trader, player, corpse): click its icon, the framed one in front of the items, then **Follow**. An entity this world doesn't know has a "?" icon. Lists every row about it, with the other filters. A **player** is followed over time, across sessions: what others did to them (hurt, downed, revived, dragged, executed, killed), and their own "Was downed", "Took damage" and "Died" rows.
  - **A container:** click a put, take or open row's coordinates (or the container's icon), then **Follow this container**. Follows the container itself, not what is in it: where it was placed, broken, picked up, carried and placed again. A later container of the same kind at the same spot is another one. A block broken in creative mode drops nothing, so its trail ends there ("destroyed (creative mode)"). Items piled on the ground have no identity of their own: following a pile lists everything put on and taken off that spot.
  - Items have no id in Vintage Story, so stacks are matched by a fingerprint: their code and attributes, leaving out temperature, perish state, durability, the condition of clothes, a backpack's contents and what a bucket, crock, pot or mold holds (so a bucket stays the same bucket when filled). What known mods write on an item while it is handled is left out too, and so is anything mods have the game itself ignore. A placed block that was worked on where it stands (chiseled) stays the same block, and ore is followed from the block to the item it drops as. Identical items can't be told apart. A hop with another candidate close by (within a minute), or where the holder had a second identical item at the time, is marked **(?)**. The other ways it could have gone are listed next to it, shaded, as **Or maybe: ...** rows: **» Follow** on one walks the trail that way instead (and the way it replaces becomes the other way). **Back** returns to the previous choice. Durability may only go down along a trail, which tells used tools apart. A renamed or written item has a fingerprint of its own.
  - Where trails start and end outside inventory clicks: an item deleted into the creative inventory or cleared by `/clearinv` (**Inventory cleared**, also `/player <name> clearinv`, recorded when queued for an offline player) is used up there. A block placed in creative mode is a copy, so the held stack goes on. A character's **Starting outfit** is where its clothes come from. A death is one row: what dropped is its contents, what was kept (worn clothes) is listed apart.
  - Things made: knapping, clay forming and smithing are **Crafted** rows at the workplace, with what was made and where it went. A piece finished by a helve hammer has no player on its row. The stone, clay or other held item a block is made of is used up in that block's row. In a processing container (firepit, oven, quern, barrel, anvil, molds...) an item taken out when none was inside was made of what was put in and never came out: the trail goes on through it, marked **(made from it)**, with any other inputs as other ways.
- Text that doesn't fit in its row ends in "…". Hover over it to read all of it.
- Hover over an item icon to see the normal item tooltip. Click it to see the raw attributes and **Give to me**, which gives you an exact copy. The server reads the stack from its own database, and every give is itself audited (`admin.give`). **Add to search** adds the selected item to the item filter; the window stays open, so several items can be added.
- `/audit stats` shows the queue, written and dropped counts, and the database size.
- `/audit purge <days>` deletes entries older than that number of days.
- `/audit compact` shrinks the database file to the space its entries use. Deleted entries (by retention or `purge`) leave free space inside the file that new entries reuse, so the file never shrinks by itself; this rewrites it without that space. It runs in the background and posts the result when done (about 10 seconds per GB). New entries wait in the queue meanwhile, and browsing keeps working. It needs about twice the database's size free on disk, and it's refused while an import or the startup upgrade of an older database is still running.
- `/audit testrecord` writes a test entry through the event bus, the same way another mod would.
- `/audit import eventlogs <file>` imports an `event_logs.db` from another logging mod (see below). `/audit import status` shows progress and `/audit import cancel` stops it.

### Importing event_logs.db

The file is read-only and imported on a background thread, in batches, so the server keeps running normally. Give an absolute path, or a file name inside `<VintagestoryData>/ModData/AuditManager/<savegame id>/`.

- Block breaks and places, kills, mounting and dismounting (boats, sleds, carts), item drops and pickups, and container takes and puts become the same actions the live capture records, with full stacks and container icons. Block entity data and entity snapshots are kept in `entries.extra`.
- Player names are looked up from the server's player data, since the file only has uids. Items from mods that are no longer installed are kept by code and shown as unknown.
- Imported entries get ids below every existing entry, so they sort as older. Progress is saved after each batch: running the same command again resumes, and nothing is imported twice.
- If both mods were logging at the same time, events AuditManager already has are skipped and counted. An event counts as the same when the same player did the same thing to the same block, entity or items, at the same place, within 5 seconds. Items put in or taken from a container are compared over 3 minutes either way, since the other mod logs a whole visit as one event. An event that is only partly in the audit log is imported whole.
- Events older than the retention period are skipped, since retention would delete them straight away. Raise `RetentionDays` first to keep more.
- Timestamps are read as UTC. If the file was written in local time, set `ImportUtcOffsetHours` in the config.
- Damaged rows (for example from copying the file while the server was writing to it) are skipped and counted.

The data is stored in `<VintagestoryData>/ModData/AuditManager/<savegame id>/audit.db` (SQLite, WAL; a database at the old `AuditManager/audit-<savegame id>.db` location is moved there on startup). Settings are in `ModConfig/auditmanager.json`, where each source can be turned on or off and retention is set (30 days by default).

Item data is stored once per distinct item, compressed, however often the item is moved. A database from an older version is converted in the background after the update (a few minutes per GB, browsing keeps working); run `/audit compact` afterwards to shrink the file.

## Performance design

- On the main thread, capture only clones and serializes the affected stacks and puts a record into a lock-free bounded queue.
- A dedicated writer thread batch-inserts every 250 ms in one transaction. If the queue is ever full, the oldest records are dropped and counted, and the server tick is never blocked.
- Browser queries run on thread-pool threads using separate read-only connections. They are limited to 2 at a time, rate-limited per admin, keyset-paged at 50 rows, and interrupted after 5 s. Only the network send goes back to the main thread.
- Retention deletes in chunks on the writer thread.

The test harness (`tests/`, `dotnet run -- --perf`) measured these times for typical queries on 1M entries: newest page 15 ms, by player about 230 ms, by area 2 ms, by item 2 ms.

## For other mods

There are three ways to add your own actions, from least to most effort.

**1. Do nothing.** Every `Mod.Logger.Audit(...)` line is captured automatically as `mod.audit`, tagged with your mod id and attributed to the player if the line starts with their name.

**2. Event bus (no reference to this mod needed):**

```csharp
var tree = new TreeAttribute();
tree.SetString("action", "mymod:trade");           // required
tree.SetString("category", "Mod");                 // optional AuditCategory name
tree.SetString("playeruid", player.PlayerUID);
tree.SetInt("x", pos.X); tree.SetInt("y", pos.Y); tree.SetInt("z", pos.Z); tree.SetInt("dim", pos.dimension);
tree.SetString("target", "mymod:stall");
tree.SetInt("qty", 3);
tree.SetString("text", "sold 3 bread");
var stacks = new TreeAttribute();
stacks.SetItemstack("0", stack.Clone());
stacks.SetString("0-role", "Sold");                // AuditStackRole name
tree["stacks"] = stacks;
var data = new TreeAttribute(); data.SetString("price", "12"); tree["data"] = data;
sapi.Event.PushEvent("auditmanager:record", tree);
```

**3. Typed API (reference `auditmanager.dll`, `Private=false`):**

```csharp
var audit = sapi.ModLoader.GetModSystem<AuditManager.AuditManagerModSystem>()?.Log;
audit?.RegisterAction("mymod:trade", AuditCategory.Mod, "mymod:audit-trade"); // nice name in the filter
audit?.Record(AuditRecord.Create("mymod:trade").By(player).At(pos)
    .WithTarget("mymod:stall").Qty(3).Stack(AuditStackRole.Sold, stack).WithData("price", 12));
```

`Record` is thread-safe and never blocks. Call `.Stack(...)` on the thread that owns the stack, which is normally the main thread.

## Building

```powershell
.\build.ps1
```

This writes `Releases/auditmanager_<version>.zip`. To run the tests:

```powershell
dotnet run --project tests
```

## Known limits (foundation)

- Mounting and dismounting only records players, not creatures tied to a rope or loaded on a cart.
- What lies in a pile that falls (coal) goes with it on the "Block fell" row, but following one of its items ends there.
- Actions that were merged in a later version are converted in the database in the background after the update. Chests opened and blocks that fell or burned before it keep their old actions until they are deleted by age.
- Block and inventory events only cover player actions. WorldEdit, hoppers and chutes don't raise them, although their vanilla audit lines are still captured as text.
- An explosion's plain blocks (stone, planks) are on the one row at the bomb, so inspecting the spot of a wall that was blown up doesn't find it: look around it with a radius. Containers and other blocks with data do have a row at their own spot.
- A bomb going off after the player who lit it left still names them, but the kills and damage it does then only show on the victims' "Died" rows.
- Right-click interactions with blocks that keep items outside a container (pies, cheese, molds, anvils) take the stack from the player's inventory. When it never got there (a full inventory dropped it), only what vanilla's line says is kept: the item code and quantity, without attributes.
- Ids of stacks nested inside another stack's attributes, such as a backpack's contents, are not remapped if the mod set changes.
- Follow can confuse identical items (marked **(?)** where it is unsure). Hoppers, chutes and other moves without a player aren't recorded, so a trail ends there. Entities are followed by their entity id, which a world keeps for its lifetime (a corpse of the Dead mod by its corpse id, as it can come back as a new entity, and a player by their uid, as the server gives them a new entity id every time they join). Rows about a player logged before that only have the id of that session, so they are followed on their own. Rows logged before Follow get their fingerprints in the background after the update (the server log says when that is done); so do stored container items after the fingerprint change. Rows logged before these captures keep their gaps (a death's separate drop row, knapping results from nowhere).
- Trail settings in the config: `TrailPickupRadius` (8), `TrailPickupMinutes` (15) and `TrailMaxHops` each way (100). For mods not known yet, `TrailIgnoredAttributes` lists more item attributes that don't make an item another one (`["mymod:lastUsedBy"]`), and `TrailMachines` more containers or blocks that make things out of what is put in them (`["mixingbowl"]`: the start of a row's `inventory` data, or of the block's code). Stored rows are updated in the background after a change of the ignored attributes, or of the mods that add to them.
- Getting an item back means giving the admin a copy. Restoring it in place and rollback are planned. Broken blocks already keep their block entity data (`entries.extra`) for that.

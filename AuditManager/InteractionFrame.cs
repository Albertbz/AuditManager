using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// One player action often produces several rows. Putting firewood on a pile gives vanilla's "Put 2xgame:firewood..."
/// text line, the "Used block" row and the structured "Put into container" row. While the server runs such an
/// action, every row recorded on that thread is held here. When the action ends, the rows that describe the same
/// thing are merged (see <see cref="Merge"/>) so the action shows once.
/// <para>
/// Frames are opened around block interactions, held item uses on blocks and entity interactions
/// (<see cref="CaptureInventory"/>), trades, around disconnects (<see cref="CaptureEntities"/>) and around player
/// commands (<see cref="CaptureLog"/>). They are per
/// thread and never nest: a call inside an open frame belongs to it.
/// </para>
/// <para>
/// A block interaction can last longer than one packet: harvesting a berry bush starts on the click and gives the
/// berries when the player has held the button long enough. Its "Used block" row stays pending until the
/// interaction ends, so what the end does is merged into it too.
/// </para>
/// </summary>
internal static class InteractionFrame
{
    /// <summary>A frame left open this long (an end that never ran) is flushed, so rows are never held for good.</summary>
    private const long StaleMs = 10_000;
    /// <summary>A pending "Used block" row whose interaction never reported its end is stored after this long.</summary>
    private const long PendingUseMs = 30_000;
    private const int MaxHeld = 4096;
    private const string Air = "game:air";
    /// <summary>Data key of the row of a block the player clicked to take back, which fell on the ground instead.</summary>
    internal const string NoRoomKey = "noroom";

    /// <summary>
    /// Vanilla's text for an item put into, taken from or picked up off a block or entity by right-click:
    /// "Put 2xgame:firewood into...", "Took 1xgame:stick from Ground...", "Picked up 1xgame:boat-oak at...", and the
    /// henbox's lowercase "took 3x game:egg-chicken-raw from...".
    /// </summary>
    private static readonly Regex PutTakeRegex = new(@" (?<verb>[Pp]ut|[Tt]ook|Picked up) (?<qty>-?\d+)x ?(?<code>[^\s,]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>"Replaced glass {old} with {new} for Lantern at ...": the new glass went in, the old one came out.</summary>
    private static readonly Regex GlassRegex = new(@" Replaced glass (?<old>\S+) with (?<new>\S+) for Lantern",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>CarryOn's lines for the signs of a carried block that fell off: "dropped 2 attached child block(s)", "lacked permission for attached child sign".</summary>
    private static readonly Regex ChildDroppedRegex = new(@" dropped (?<n>\d+) attached child block|lacked permission for attached child (?<code>\S+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>"{0} started a fire at {pos}": the fire row of the same action says it with more detail.</summary>
    private static readonly Regex FireRegex = new(@" started a fire at ", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>The money part of vanilla's trader line: "... at trader {pos} and payed 12 RG" / "and received 5 RG".</summary>
    private static readonly Regex TradeMoneyRegex = new(@" at trader .* and (?<dir>payed|received) (?<n>-?\d+) RG$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>Vanilla's line for a disconnect: "Client {0} got removed: '{1}' ({2})" or "Client {0} disconnected."</summary>
    private static readonly Regex LeaveRegex = new(@"^Client .+? (?:got removed: '(?<reason>.*)' \(.*\)|disconnected\.)$",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private sealed class Frame
    {
        public IAuditLog Log = null!;
        public IWorldAccessor? World;
        public string? PlayerUid;
        /// <summary>For a block interaction: the block it is about. Only these frames have pending "Used block" rows.</summary>
        public BlockPos? UsedPos;
        /// <summary>For an entity interaction: the entity.</summary>
        public Entity? Entity;
        /// <summary>For an entity interaction: the selection box clicked (0-based), -1 for the body.</summary>
        public int SelectionBox = -1;
        public long StartedMs;
        public readonly List<AuditRecord> Held = new();
        public readonly List<OwnStack> Gained = new();
        public readonly List<OwnStack> Lost = new();
        /// <summary>Losses another capture records itself (see <see cref="ClaimOwnLoss"/>), by code.</summary>
        public readonly Dictionary<string, int> Claimed = new();
    }

    /// <summary>A stack that arrived in or left the player's own inventories during the action, with its attributes.</summary>
    internal sealed class OwnStack
    {
        public string Code = "";
        public ItemStack? Stack;
        /// <summary>The stack already serialized (used when <see cref="Stack"/> is null).</summary>
        public AuditStackData? Data;
        public int Remaining;
    }

    /// <summary>What <see cref="Merge"/> knows about the action besides its rows.</summary>
    internal sealed class MergeContext
    {
        public readonly List<OwnStack> Gained = new();
        public readonly List<OwnStack> Lost = new();
        /// <summary>For an entity interaction: the entity's code, id, position and the item that stands for it.</summary>
        public string? EntityCode;
        public long EntityId;
        public BlockPos? EntityPos;
        public AuditStackData? EntityStack;
        /// <summary>The attachment point of the container on the entity the items went into or out of (a boat's crate).</summary>
        public string? EntitySlot;
        /// <summary>The interaction removed the entity: the player picked it up (boats, armor stands, straw dummies).</summary>
        public bool EntityGone;
        /// <summary>
        /// Whether an item that left the player's hands on the used block was used up by it (fertilizer on a crop, daub on
        /// a wall), rather than kept in it. Null when the world isn't known: then nothing is.
        /// </summary>
        public System.Func<OwnStack, AuditRecord, bool>? UsedUp;
    }

    private sealed class PendingUse
    {
        public AuditRecord Record = null!;
        public IAuditLog Log = null!;
        public BlockPos Pos = null!;
        public long SinceMs;
    }

    [ThreadStatic] private static Frame? current;
    /// <summary>"Used block" rows of block interactions the player is still holding, by player uid.</summary>
    private static readonly Dictionary<string, PendingUse> pendingUses = new();

    public static bool IsOpen => current != null;

    /// <summary>The player whose action is running on this thread, or null outside one.</summary>
    public static string? CurrentPlayerUid => current?.PlayerUid;

    /// <summary>
    /// The player whose action is running on this thread, and the name their entity shows: their nametag, which a mod can
    /// set to something else (The Basics: a nickname, or nothing). Null outside an action, or when they aren't known.
    /// </summary>
    public static (IPlayer Player, string ShownName)? CurrentPlayer()
    {
        if (current is not { PlayerUid: { } uid, World: { } world }) return null;
        try
        {
            return world.PlayerByUid(uid) is { Entity: { } entity } player && entity.GetName() is { } shown ? (player, shown) : null;
        }
        catch
        {
            return null; // an entity that isn't set up yet (a player leaving while loading)
        }
    }

    /// <summary>Opens a frame for the player's action. False when one is already open (the outer call covers this one).</summary>
    /// <param name="usedPos">For a block interaction, the block it is about.</param>
    /// <param name="entity">For an entity interaction, the entity.</param>
    /// <param name="selectionBox">For an entity interaction, the selection box clicked (0-based), -1 for the body.</param>
    public static bool Begin(IAuditLog log, IWorldAccessor? world, string? playerUid, BlockPos? usedPos = null, Entity? entity = null, int selectionBox = -1)
    {
        if (current is { } open)
        {
            if (Environment.TickCount64 - open.StartedMs < StaleMs) return false;
            current = null;
            Flush(open);
        }
        current = new Frame { Log = log, World = world, PlayerUid = playerUid, UsedPos = usedPos?.Copy(), Entity = entity, SelectionBox = selectionBox, StartedMs = Environment.TickCount64 };
        return true;
    }

    /// <summary>
    /// Notes a stack that arrived in (positive) or left (negative) the player's own inventories during the open frame.
    /// The rows built from vanilla's text lines use it, so they get the exact stack with its attributes.
    /// </summary>
    public static void NoteOwnChange(ItemStack stack, int quantity)
    {
        if (current is not { } frame || quantity == 0 || stack?.Collectible?.Code == null) return;
        string code = stack.Collectible.Code.ToString();
        if (quantity < 0 && frame.Claimed.TryGetValue(code, out int claimed))
        {
            int take = Math.Min(claimed, -quantity);
            frame.Claimed[code] = claimed - take;
            quantity += take;
            if (quantity == 0) return;
        }
        var own = new OwnStack { Code = code, Stack = stack, Remaining = Math.Abs(quantity) };
        (quantity > 0 ? frame.Gained : frame.Lost).Add(own);
    }

    /// <summary>
    /// Another capture records this much of the code leaving the player's inventory during the open frame (the clay put
    /// on a clay form): it isn't also used up by the frame's block rows.
    /// </summary>
    public static void ClaimOwnLoss(string code, int quantity)
    {
        if (current is not { } frame || quantity <= 0) return;
        frame.Claimed[code] = frame.Claimed.GetValueOrDefault(code) + quantity;
    }

    private static MergeContext Context(Frame frame)
    {
        var ctx = new MergeContext();
        ctx.Gained.AddRange(frame.Gained);
        ctx.Lost.AddRange(frame.Lost);
        if (frame.World is { } world) ctx.UsedUp = (own, use) => IsUsedUp(own, use, world);
        if (frame.Entity is { } entity)
        {
            ctx.EntityCode = entity.Code?.ToString();
            ctx.EntityId = entity.EntityId;
            ctx.EntityPos = entity.Pos?.AsBlockPos;
            ctx.EntityGone = !entity.Alive;
            try { ctx.EntityStack = AuditStackData.From(CaptureInventory.EntityStack(entity), AuditStackRole.Container, 1); }
            catch { /* no item stands for it */ }
            // Clicked on a container attached to it (a crate on a boat): that container, and its spot
            if (entity.Alive && frame.SelectionBox >= 0 && CaptureInventory.AttachedAt(entity, frame.SelectionBox) is { Bag: { } bag } attached)
            {
                try
                {
                    ctx.EntityStack = AuditStackData.From(bag, AuditStackRole.Container, 1);
                    ctx.EntitySlot = attached.Spot;
                }
                catch { /* keep the entity */ }
            }
        }
        return ctx;
    }

    /// <summary>Called for every record: holds it when a frame is open on this thread.</summary>
    public static bool TryHold(AuditRecord record)
    {
        var frame = current;
        if (frame == null) return false;
        if (frame.Held.Count >= MaxHeld || Environment.TickCount64 - frame.StartedMs >= StaleMs)
        {
            current = null;
            Flush(frame);
            return false;
        }
        frame.Held.Add(record);
        return true;
    }

    /// <summary>Closes the frame and stores its rows, merged.</summary>
    /// <param name="interactionGoesOn">For a block interaction: the player is still holding it.</param>
    public static void End(bool interactionGoesOn = false)
    {
        var frame = current;
        if (frame == null) return;
        current = null;
        try
        {
            var rows = frame.Held;
            string? uid = frame.PlayerUid;
            if (frame.UsedPos != null && uid != null && TakePending(uid) is { } pending)
            {
                // This frame continues the pending interaction, unless it started a new one or is about another block
                bool continues = pending.Pos.Equals(frame.UsedPos) && !rows.Any(r => r.ActorUid == uid && IsBlockUse(r));
                if (continues) rows.Insert(0, pending.Record);
                else pending.Log.Record(pending.Record);
            }

            var merged = Merge(rows, uid, frame.World, Context(frame));

            if (interactionGoesOn && frame.UsedPos != null && uid != null)
            {
                int i = merged.FindIndex(r => r.ActorUid == uid && IsBlockUse(r));
                if (i >= 0)
                {
                    Park(uid, merged[i], frame.Log, frame.UsedPos);
                    merged.RemoveAt(i);
                }
            }
            foreach (var r in merged) frame.Log.Record(r);
        }
        finally
        {
            FlushStalePending();
        }
    }

    private static void Flush(Frame frame)
    {
        foreach (var r in frame.Held) frame.Log.Record(r);
    }

    #region Merging

    private enum Verb { Put, Took, PickedUp }

    /// <summary>One item a vanilla text line says moved.</summary>
    private readonly record struct Moved(Verb Verb, int Quantity, string Code);

    /// <summary>The items vanilla's put/take/pickup line names, or null for any other line.</summary>
    private static List<Moved>? ParseMoves(string text)
    {
        var m = PutTakeRegex.Match(text);
        if (m.Success)
        {
            string verb = m.Groups["verb"].Value;
            int.TryParse(m.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int qty);
            var v = verb is "Put" or "put" ? Verb.Put : verb == "Picked up" ? Verb.PickedUp : Verb.Took;
            return new List<Moved> { new(v, qty, m.Groups["code"].Value.TrimEnd('.')) };
        }
        var g = GlassRegex.Match(text);
        if (g.Success)
        {
            return new List<Moved> { new(Verb.Put, 1, g.Groups["new"].Value), new(Verb.Took, 1, g.Groups["old"].Value) };
        }
        return null;
    }

    /// <summary>
    /// Merges the rows <paramref name="playerUid"/>'s action produced, so the action shows once and the same kind of
    /// action always gets the same row, whatever the block keeps its items in:
    /// <list type="bullet">
    /// <item>A structured put/take into a container (with icons) replaces vanilla's put/take text line, the
    /// "Used block" row and the "Picked up items" row vanilla's onitemcollected event gives for the same item. It also
    /// replaces the "Placed block" row of a pile the action created and the "Broke block" row of one it emptied.</item>
    /// <item>Without a container change, vanilla's put/take/pickup lines become the rows: "Put into container" and
    /// "Took from container" with the used block (or entity) as the container, for blocks that keep items outside a
    /// container (tool molds, anvils, pie slices, lantern glass, boat crates), and "Picked up items" for what the
    /// player picked up (loose stones and sticks, harvests, boats, armor stands). The stacks come from the player's
    /// own inventory when they are found there, so their attributes are kept. These rows replace the "Used block"
    /// row, and take in what the use did to its block ("became").</item>
    /// <item>Otherwise the "Used block" row takes in what the use did to its block and the other half of a two-block
    /// door.</item>
    /// <item>Vanilla's "started a fire at" line goes when the fire's "Placed block" row is there, and its trader line
    /// gives the money to the "Traded" row.</item>
    /// <item>The "Left" row takes in vanilla's disconnect line, with the kick reason.</item>
    /// <item>An admin row (game mode, kick, ban, privilege, config) takes in the command that did it.
    /// So does a chat message said with a command.</item>
    /// </list>
    /// </summary>
    internal static List<AuditRecord> Merge(List<AuditRecord> rows, string? playerUid, IWorldAccessor? world, MergeContext? ctx = null)
    {
        if (playerUid == null || rows.Count == 0) return rows;
        var mine = rows.Where(r => r.ActorUid == playerUid).ToList();
        // A purchase by right-click at a stall (CaptureVinconomy) has all the click did: what it took out of the stall and
        // put into its register is what was bought and paid
        // (a trade with a trader has the trader as its entity)
        if (mine.Any(r => AuditActions.IsStallTrade(r.Action, r.Data?.ContainsKey("entityid") == true ? 1 : 0, r.HasPosition)
            && r.Stacks.Any(s => s.Role == AuditStackRole.Container)))
        {
            return rows.Where(r => r.ActorUid != playerUid
                || !(IsBlockUse(r) || AuditActions.IsPut(r.Action) || AuditActions.IsTake(r.Action) || r.Action == AuditActions.ItemPickup)).ToList();
        }
        var transfers = mine.Where(r => AuditActions.IsPut(r.Action) || AuditActions.IsTake(r.Action)).ToList();
        var use = mine.FirstOrDefault(r => IsBlockUse(r));
        var lines = new List<(AuditRecord Line, List<Moved> Moves)>();
        foreach (var r in mine)
        {
            if (r.Action == AuditActions.VanillaAudit && r.Text != null && ParseMoves(r.Text) is { } moves) lines.Add((r, moves));
        }
        // A piece finished at a workplace: vanilla's "Took 1x... from Anvil" line for it is the craft row (CaptureWorkplaces)
        var crafted = mine.Where(r => r.Action == AuditActions.Craft && r.Data?.ContainsKey("workplace") == true).ToList();
        var madeLines = lines.Where(l => l.Moves.All(m => m.Verb == Verb.Took && crafted.Any(c => c.Target == m.Code))).ToList();
        foreach (var l in madeLines) lines.Remove(l);
        var blocks = mine.Where(r => r.Action is AuditActions.BlockPlace or AuditActions.BlockBreak or AuditActions.BlockChange
            && r.Data?.ContainsKey("decor") != true && r.Data?.ContainsKey("edit") != true).ToList();
        var pickups = mine.Where(r => r.Action == AuditActions.ItemPickup).ToList();
        var pairs = PairPickups(lines, pickups);
        var drop = new HashSet<AuditRecord>(madeLines.Select(l => l.Line));
        // A block that fell on the ground when clicked (no room for it): that row has the item, the click only its block
        if (blocks.FirstOrDefault(b => b.Data?.ContainsKey(NoRoomKey) == true) is { } fell)
        {
            drop.UnionWith(blocks.Where(b => b != fell && SamePos(b, fell)));
            if (use != null && SamePos(use, fell))
            {
                drop.Add(use);
                use = null;
            }
        }
        var added = new List<AuditRecord>();

        if (transfers.Count > 0)
        {
            drop.UnionWith(lines.Select(l => l.Line));
            drop.UnionWith(pairs.Values);
            // An event for an item that a take row already has
            drop.UnionWith(pickups.Where(p => p.Stacks.Count > 0 && p.Stacks.All(s => transfers.Any(t => AuditActions.IsTake(t.Action)
                && t.Stacks.Any(x => x.Role == AuditStackRole.Taken && x.Code == s.Code)))));
            foreach (var b in blocks)
            {
                // A pile the action created (a put) or emptied (a take)
                System.Func<string, bool>? wanted = b.Action == AuditActions.BlockPlace ? AuditActions.IsPut
                    : b.Action == AuditActions.BlockBreak ? AuditActions.IsTake : null;
                var t = wanted == null ? null : transfers.FirstOrDefault(t => wanted(t.Action) && SamePos(t, b) && t.Target == b.Target);
                if (t == null) continue;
                drop.Add(b);
                if (b.Action == AuditActions.BlockPlace)
                {
                    t.WithData("new", "true");
                    CopyData(b, t, "replaced");
                }
                else
                {
                    t.WithData("became", Air);
                }
                if (t.Extra == null && b.Extra != null) t.WithExtra(b.Extra);
            }
            if (use != null)
            {
                drop.Add(use);
                foreach (var t in transfers.Where(t => SamePos(t, use))) CopyData(use, t, "became");
            }
        }
        else
        {
            if (use != null)
            {
                foreach (var b in blocks.Where(b => SamePos(b, use)))
                {
                    drop.Add(b);
                    use.WithData("became", b.Action == AuditActions.BlockBreak ? Air : b.Target);
                    if (use.Extra == null && b.Extra != null) use.WithExtra(b.Extra);
                }
                // The other part of the used block that toggled with it (a legacy door's other half)
                drop.UnionWith(blocks.Where(b => b.Action == AuditActions.BlockChange && Adjacent(b, use) && SameKind(b.Target, use.Target)));
            }
            // Items the use gave without a vanilla line (another mod's block)
            var loose = use != null ? pickups.Where(p => !pairs.ContainsValue(p)).ToList() : new List<AuditRecord>();
            if (lines.Count > 0 || loose.Count > 0) added.AddRange(RowsFromLines(lines, pairs, loose, use, blocks, drop, world, ctx));
        }

        // A block a held item made out of itself (a stone into loose stones or a knapping surface, clay into a clay
        // form, firewood into a firepit): the item is used up by the block's row, so its trail ends there
        if (ctx != null)
        {
            foreach (var b in blocks.Where(b => b.Action is AuditActions.BlockPlace or AuditActions.BlockChange && !drop.Contains(b)))
            {
                if (b.Data?.GetValueOrDefault("via") is not { } via || via == b.Target || via is "use" or "hand") continue;
                foreach (var own in ctx.Lost.Where(o => o.Code == via && o.Remaining > 0))
                {
                    var data = own.Stack != null ? AuditStackData.From(own.Stack, AuditStackRole.Consumed, own.Remaining)
                        : own.Data is { } d ? new AuditStackData { Role = AuditStackRole.Consumed, Class = d.Class, Code = d.Code, Quantity = own.Remaining, Bytes = d.Bytes, SearchText = d.SearchText }
                        : null;
                    if (data == null) continue;
                    b.Stack(data);
                    own.Remaining = 0;
                }
            }
        }

        // A block lit: what that made of it, and the click, are the same action
        foreach (var lit in mine.Where(r => r.Action == AuditActions.BlockIgnite))
        {
            drop.UnionWith(blocks.Where(b => SamePos(b, lit)));
            if (use != null && SamePos(use, lit)) drop.Add(use);
        }

        // Reinforcing used up a material, a padlock went onto the block, or came back off it with the reinforcement
        if (ctx != null)
        {
            foreach (var r in mine)
            {
                var (pool, other, role) = r.Action switch
                {
                    AuditActions.BlockReinforce => (ctx.Lost, ctx.Gained, AuditStackRole.Consumed),
                    AuditActions.BlockLock => (ctx.Lost, ctx.Gained, AuditStackRole.Put),
                    AuditActions.BlockUnreinforce when r.Data?.ContainsKey("locked") == true => (ctx.Gained, ctx.Lost, AuditStackRole.Taken),
                    _ => (null, null, default),
                };
                // (a tool that only changed shows up as both lost and gained)
                if (pool?.FirstOrDefault(o => o.Remaining > 0 && !other!.Any(x => x.Code == o.Code)) is not { } own) continue;
                if (TakeOwn(pool, own.Code, 1, role) is not { } moved) continue;
                r.Stack(moved);
                if (role == AuditStackRole.Taken) drop.UnionWith(pickups.Where(p => p.Stacks.All(s => s.Code == own.Code)));
            }
        }

        // Nothing else says what the click moved: the block keeps its items outside any inventory the game knows (a stew
        // stove, a smeltery), but they left or reached the player's own
        if (ctx != null && use != null && transfers.Count == 0 && added.Count == 0 && !drop.Contains(use)
            && mine.All(r => r == use || drop.Contains(r) || r.Action is AuditActions.VanillaAudit or AuditActions.ModAudit
                || blocks.Contains(r) || pickups.Contains(r)))
        {
            added.AddRange(RowsFromOwn(use, blocks, ctx));
            if (added.Count > 0) drop.Add(use);
        }

        // "started a fire at": the fire's "Placed block" row is the same action
        foreach (var line in mine.Where(r => r.Action == AuditActions.VanillaAudit && r.Text != null && FireRegex.IsMatch(r.Text)))
        {
            if (blocks.Any(b => b.Action == AuditActions.BlockPlace && SamePos(b, line))) drop.Add(line);
        }

        // A trade: vanilla's line only adds the money to the structured row
        var trade = mine.FirstOrDefault(r => r.Action == AuditActions.Trade && r.Text == null);
        if (trade != null)
        {
            foreach (var line in mine.Where(r => r.Action == AuditActions.Trade && r.Text != null))
            {
                var m = TradeMoneyRegex.Match(line.Text!);
                if (!m.Success) continue;
                trade.WithData("gears", (m.Groups["dir"].Value == "payed" ? "-" : "+") + m.Groups["n"].Value.TrimStart('-'));
                drop.Add(line);
            }
        }

        // Any player's, not only the frame's: a kick or ban command disconnects its target inside the admin's frame
        foreach (var leave in rows.Where(r => r.Action == AuditActions.PlayerLeave && r.ActorUid != null))
        {
            foreach (var line in rows.Where(r => r.ActorUid == leave.ActorUid && r.Action == AuditActions.VanillaAudit && r.Text != null))
            {
                var m = LeaveRegex.Match(line.Text!);
                if (!m.Success) continue;
                if (m.Groups["reason"].Success) leave.WithData("reason", m.Groups["reason"].Value);
                drop.Add(line);
            }
        }

        // A command that did an admin action (/gm, /kick, /ban, /op...): the admin row is the action, with the command
        var command = mine.FirstOrDefault(r => r.Action == AuditActions.Command);
        // ...or that made, changed or gave up land claims (one command can free several)
        var claims = mine.Where(r => AuditActions.IsClaim(r.Action)).ToList();
        if (command != null && claims.Count > 0)
        {
            if (!string.IsNullOrEmpty(command.Text)) foreach (var c in claims) c.WithData("command", command.Text!);
            drop.Add(command);
            command = null;
        }
        // ...and an inventory cleared, put into a corpse or given back from one by command, whoever's it was (it is that player's row, so their items' trails end there)
        // ...or a player downed, revived or executed by command (/downed ...), or their inventory opened (/inventory)
        if (command != null && rows.FirstOrDefault(r => r.Action is AuditActions.InventoryClear or AuditActions.DeadCreate or AuditActions.DeadReturn
            or AuditActions.DownedKnock or AuditActions.DownedRevive or AuditActions.DownedExecute or AuditActions.InventoryManagerOpen) is { } cleared)
        {
            if (!string.IsNullOrEmpty(command.Text)) cleared.WithData("command", command.Text!);
            drop.Add(command);
        }
        // ...or that said something (The Basics' /me, /yell, /ooc...)
        else if (command != null && mine.FirstOrDefault(r => r.Action == AuditActions.Chat) is { } said)
        {
            if (!string.IsNullOrEmpty(command.Text)) said.WithData("command", command.Text!);
            drop.Add(command);
        }
        else if (command != null && mine.FirstOrDefault(r => IsAdminLine(r.Action)) is { } admin)
        {
            if (!string.IsNullOrEmpty(command.Text) && admin.Data?.ContainsKey("command") != true) admin.WithData("command", command.Text!);
            drop.Add(command);
        }

        // A carry with CarryOn (CaptureCarryOn): its log line for the carry is the structured row, and only says what
        // became of a dropped block. A block event at the same spot (another mod reacting) is the same carry.
        var carries = mine.Where(r => AuditActions.IsCarry(r.Action) || r.Data?.ContainsKey(CaptureCarryOn.DataKey) == true).ToList();
        if (carries.Count > 0)
        {
            foreach (var line in rows.Where(r => r.Action == AuditActions.ModAudit && r.Target == CaptureCarryOn.ModId && r.Text != null))
            {
                drop.Add(line);
                // Where ground storage really took a bag
                foreach (var c in carries.Where(c => c.Data?.Remove(CaptureCarryOn.PositionFromLine) == true && line.HasPosition))
                {
                    c.At(line.X, line.Y, line.Z, line.Dimension);
                }
                // Signs on a carried block that couldn't go where it did
                var child = ChildDroppedRegex.Match(line.Text!);
                if (child.Success && carries.FirstOrDefault(c => c.Action is AuditActions.CarryPlace or AuditActions.CarryDrop) is { } parent)
                {
                    parent.WithData("childrendropped", child.Groups["n"].Success ? child.Groups["n"].Value : child.Groups["code"].Value);
                }
                if (carries.FirstOrDefault(c => c.Action == AuditActions.CarryDrop && c.Data?.ContainsKey("outcome") != true) is not { } dropped) continue;
                if (line.Text!.Contains(" was destroyed", StringComparison.Ordinal)) MarkCarryDestroyed(dropped);
                else if (line.Text.Contains(" as entity ", StringComparison.Ordinal)) dropped.WithData("outcome", "entity");
                else if (line.Text.Contains(" as item ", StringComparison.Ordinal)) dropped.WithData("outcome", "item");
            }
            drop.UnionWith(blocks.Where(b => carries.Any(c => SamePos(b, c))));
        }

        if (drop.Count == 0 && added.Count == 0) return rows;
        // The new rows go where the first row they replace was
        var result = new List<AuditRecord>(rows.Count + added.Count);
        foreach (var r in rows)
        {
            if (!drop.Contains(r))
            {
                result.Add(r);
                continue;
            }
            result.AddRange(added);
            added.Clear();
        }
        result.AddRange(added);
        return result;
    }

    /// <summary>
    /// A carried block that broke when it was dropped: the block is gone (its trail ends here, used up), only its
    /// contents fell on the ground.
    /// </summary>
    private static void MarkCarryDestroyed(AuditRecord dropped)
    {
        dropped.WithData("outcome", "destroyed");
        var block = dropped.Stacks.FirstOrDefault(s => s.Role == AuditStackRole.Dropped);
        if (block != null) block.Role = AuditStackRole.Consumed;
    }

    /// <summary>
    /// Builds the put, take and pickup rows from vanilla's lines (and the use's pickups without a line), and marks
    /// the rows they replace in <paramref name="drop"/>.
    /// </summary>
    private static List<AuditRecord> RowsFromLines(List<(AuditRecord Line, List<Moved> Moves)> lines, Dictionary<AuditRecord, AuditRecord> pairs,
        List<AuditRecord> loose, AuditRecord? use, List<AuditRecord> blocks, HashSet<AuditRecord> drop, IWorldAccessor? world, MergeContext? ctx)
    {
        // What the items went into or came out of: the used block, else a block row where the line is (block use
        // capture off), else the entity, else the block at the line's position
        AuditRecord? block = use == null ? blocks.FirstOrDefault(b => !drop.Contains(b) && lines.Any(l => SamePos(l.Line, b))) : null;
        AuditRecord first = use ?? block ?? (lines.Count > 0 ? lines[0].Line : loose[0]);
        bool fromEntity = use == null && block == null && ctx?.EntityCode != null;

        string? target;
        AuditStackData? container;
        var carry = new Dictionary<string, string>();
        if (use != null)
        {
            target = use.Target;
            container = use.Stacks.FirstOrDefault(s => s.Role == AuditStackRole.Container);
            if (use.Data?.TryGetValue("became", out var became) == true) carry["became"] = became;
        }
        else if (block != null)
        {
            container = block.Stacks.FirstOrDefault(s => s.Role is AuditStackRole.Broken or AuditStackRole.Placed);
            if (block.Action == AuditActions.BlockBreak)
            {
                target = block.Target;
                carry["became"] = Air;
            }
            else if (block.Action == AuditActions.BlockChange)
            {
                target = block.Data?.GetValueOrDefault("replaced") ?? block.Target;
                if (block.Target != null) carry["became"] = block.Target;
            }
            else
            {
                target = block.Target;
                carry["new"] = "true";
            }
        }
        else if (fromEntity)
        {
            target = ctx!.EntityCode;
            container = ctx.EntityGone ? null : ctx.EntityStack;
            if (ctx.EntityId != 0) carry["entityid"] = ctx.EntityId.ToString(CultureInfo.InvariantCulture);
            if (!ctx.EntityGone && ctx.EntitySlot != null) carry["slot"] = ctx.EntitySlot;
        }
        else
        {
            (target, container) = BlockThere(world, first);
        }
        // Ground storage is the ground, not a container (lantern glass swapped in a lantern set on the ground)
        bool ground = AuditActions.IsOnGround(target);
        if (ground) container = null;
        if (container != null) container = Copy(container, AuditStackRole.Container, 1);
        // The player picked the thing up itself: the block went away, or the entity did
        bool pickedUpWhole = !ground && (carry.GetValueOrDefault("became") == Air || (fromEntity && ctx!.EntityGone));
        string putAction = ground ? AuditActions.GroundPut : AuditActions.InventoryPut;
        string takeAction = ground ? AuditActions.GroundTake : AuditActions.InventoryTake;

        var made = new List<(AuditRecord Row, int Qty)>();
        int Find(string action)
        {
            int i = made.FindIndex(m => m.Row.Action == action);
            if (i >= 0) return i;
            var r = AuditRecord.Create(action).By(first.ActorUid, first.ActorName).WithTarget(target);
            r.TimestampMs = first.TimestampMs;
            if (fromEntity && ctx!.EntityPos != null) r.At(ctx.EntityPos);
            else if (first.HasPosition) r.At(first.X, first.Y, first.Z, first.Dimension);
            // Off the ground: no container (a block taken back whole is the stack itself)
            if (container != null && action != AuditActions.GroundTake) r.Stack(container);
            foreach (var kv in carry) r.WithData(kv.Key, kv.Value);
            var extra = use?.Extra ?? block?.Extra;
            if (extra != null) r.WithExtra(extra);
            made.Add((r, 0));
            return made.Count - 1;
        }

        foreach (var (line, moves) in lines)
        {
            pairs.TryGetValue(line, out var pickup);
            foreach (var move in moves)
            {
                bool isPickup = move.Verb == Verb.PickedUp || (move.Verb == Verb.Took && (pickup != null || pickedUpWhole));
                // A placed block taken back whole (a bucket, a crock): vanilla says "from Ground", and the block is
                // what was taken, not where it came from
                bool wholeBlock = isPickup && move.Verb == Verb.Took && !fromEntity && SameCode(move.Code, target);
                string action = move.Verb == Verb.Put ? putAction : wholeBlock ? AuditActions.GroundTake : isPickup ? AuditActions.ItemPickup : takeAction;
                var role = move.Verb == Verb.Put ? AuditStackRole.Put : wholeBlock ? AuditStackRole.Taken : isPickup ? AuditStackRole.PickedUp : AuditStackRole.Taken;
                int i = Find(action);
                var row = made[i].Row;
                if (StackFor(move, role, ctx, pickup, world) is { } stack)
                {
                    row.Stack(stack);
                    made[i] = (row, made[i].Qty + stack.Quantity);
                }
                else
                {
                    // Unknown item: keep what the line said, without the player name
                    var m = PutTakeRegex.Match(line.Text!);
                    string said = m.Success ? line.Text!.Substring(m.Index + 1) : line.Text!;
                    if (row.Text?.Contains(said, StringComparison.Ordinal) != true) row.WithText(string.IsNullOrEmpty(row.Text) ? said : row.Text + "; " + said);
                    made[i] = (row, made[i].Qty + Math.Max(0, move.Quantity));
                }
            }
            drop.Add(line);
            if (pickup != null) drop.Add(pickup);
        }
        foreach (var p in loose)
        {
            int i = Find(AuditActions.ItemPickup);
            int qty = 0;
            foreach (var s in p.Stacks)
            {
                made[i].Row.Stack(Copy(s, AuditStackRole.PickedUp, s.Quantity));
                qty += s.Quantity;
            }
            made[i] = (made[i].Row, made[i].Qty + qty);
            drop.Add(p);
        }
        if (use != null) drop.Add(use);
        if (block != null) drop.Add(block);
        return made.Select(m => m.Row.Qty(m.Qty)).ToList();
    }

    /// <summary>
    /// The put and take rows of a click on a block that nothing but the player's own inventory shows: what left it went
    /// into the block, what arrived came out of it. An item the block used up goes on the "Used block" row itself
    /// (which is then kept, so this returns nothing).
    /// </summary>
    private static List<AuditRecord> RowsFromOwn(AuditRecord use, List<AuditRecord> blocks, MergeContext ctx)
    {
        var made = new List<AuditRecord>();
        // (an item that only changed, like a worn tool or a bucket filled, shows up as both lost and gained)
        var lost = ctx.Lost.Where(o => o.Remaining > 0 && !ctx.Gained.Any(g => g.Code == o.Code) && !WornOut(o)
            && !blocks.Any(b => b.Action == AuditActions.BlockPlace && b.Stacks.Any(s => s.Code == o.Code))).ToList();
        var gained = ctx.Gained.Where(o => o.Remaining > 0 && !ctx.Lost.Any(l => l.Code == o.Code)).ToList();

        AuditStackData? Take(OwnStack own, AuditStackRole role)
        {
            int q = own.Remaining;
            own.Remaining = 0;
            return own.Stack != null ? AuditStackData.From(own.Stack, role, q) : own.Data != null ? Copy(own.Data, role, q) : null;
        }
        AuditRecord? Make(string action, List<OwnStack> moved, AuditStackRole role)
        {
            if (moved.Count == 0) return null;
            var row = AuditRecord.Create(action).By(use.ActorUid, use.ActorName).WithTarget(use.Target);
            row.TimestampMs = use.TimestampMs;
            if (use.HasPosition) row.At(use.X, use.Y, use.Z, use.Dimension);
            if (use.Stacks.FirstOrDefault(s => s.Role == AuditStackRole.Container) is { } container) row.Stack(Copy(container, AuditStackRole.Container, 1));
            CopyData(use, row, "became");
            if (use.Extra != null) row.WithExtra(use.Extra);
            foreach (var own in moved)
            {
                if (Take(own, role) is { } stack) row.Stack(stack);
            }
            made.Add(row);
            return row.Qty(moved.Count == 0 ? 0 : row.Stacks.Where(s => s.Role == role).Sum(s => s.Quantity));
        }

        // A meal taken in a bowl, or poured back out of one: the bowl is part of that, not another item put in or taken
        if (lost.Count == 1 && gained.Count == 1 && SameVessel(lost[0], gained[0]))
        {
            bool pouredBack = lost[0].Stack?.Collectible is IBlockMealContainer && gained[0].Stack?.Collectible is not IBlockMealContainer;
            if (pouredBack)
            {
                var row = Make(AuditActions.InventoryPut, lost, AuditStackRole.Put);
                if (Take(gained[0], AuditStackRole.Taken) is { } empty) row?.Stack(empty);
            }
            else
            {
                var row = Make(AuditActions.InventoryTake, gained, AuditStackRole.Taken);
                if (Take(lost[0], AuditStackRole.Consumed) is { } bowl) row?.Stack(bowl);
            }
            return made;
        }

        var usedUp = lost.Where(o => ctx.UsedUp?.Invoke(o, use) == true).ToList();
        lost.RemoveAll(usedUp.Contains);
        if (gained.Count > 0)
        {
            // The block itself, when the click made it go away
            bool gone = use.Data?.GetValueOrDefault("became") == Air;
            Make(gone ? AuditActions.ItemPickup : AuditActions.InventoryTake, gained, gone ? AuditStackRole.PickedUp : AuditStackRole.Taken);
        }
        Make(AuditActions.InventoryPut, lost, AuditStackRole.Put);
        foreach (var own in usedUp)
        {
            if (Take(own, AuditStackRole.Consumed) is { } stack) (made.Count > 0 ? made[0] : use).Stack(stack);
        }
        return made;
    }

    /// <summary>A tool that broke on the block: it is gone, not in it.</summary>
    private static bool WornOut(OwnStack own)
        => own.Stack?.Collectible is { } c && c.GetMaxDurability(own.Stack) > 1 && c.GetRemainingDurability(own.Stack) <= 0;

    /// <summary>
    /// One vessel empty and full: the full one names the empty one it becomes when eaten (also a mod's meal in a game bowl),
    /// or they are alike by code ("game:bowl-blue-fired" and "game:bowl-blue-meal").
    /// </summary>
    private static bool SameVessel(OwnStack a, OwnStack b)
    {
        static string? Vessel(OwnStack own)
        {
            var cls = own.Stack?.Class ?? own.Data?.Class;
            int dash = own.Code.LastIndexOf('-');
            return cls == EnumItemClass.Block && dash > 0 && own.Code.IndexOf('-') < dash ? own.Code.Substring(0, dash) : null;
        }
        static bool Empties(OwnStack full, OwnStack empty)
            => full.Stack?.Collectible.Attributes?["eatenBlock"].AsString() is { } code && AssetLocation.Create(code, full.Stack.Collectible.Code.Domain).ToString() == empty.Code;
        if (a.Remaining != b.Remaining) return false;
        return Empties(a, b) || Empties(b, a) || Vessel(a) is { } vessel && vessel == Vessel(b);
    }

    private static bool IsUsedUp(OwnStack own, AuditRecord use, IWorldAccessor world)
    {
        if (own.Stack?.Collectible is not { } item || !use.HasPosition) return false;
        if (item.Attributes?["fertilizerProps"].Exists == true) return true;
        var pos = LargeBlocks.PosOf(use);
        var block = world.BlockAccessor.GetBlock(pos);
        var be = world.BlockAccessor.GetBlockEntity(pos);
        // Coal or chalk to write a sign or a label with
        if (item.Attributes?["pigment"].Exists == true
            && (block is BlockSign or BlockSignPost || be is BlockEntityGenericTypedContainer or BlockEntityCrate)) return true;
        if (use.Data?.ContainsKey("became") != true) return false;
        // It made the block into its next stage (a firepit being laid, daub on wattle). A torch holder gives its torch back
        return block is BlockFirepit || block is not BlockTorchHolder && be == null;
    }

    /// <summary>
    /// The exact stack a vanilla line names: from the player's own inventory (what arrived for a take or pickup, what
    /// left for a put), else the paired pickup row when it has the line's amount (a bush harvest scales the amount
    /// after the pickup event's copy was taken), else built from the code without attributes.
    /// </summary>
    private static AuditStackData? StackFor(Moved move, AuditStackRole role, MergeContext? ctx, AuditRecord? pickup, IWorldAccessor? world)
    {
        var pool = move.Verb == Verb.Put ? ctx?.Lost : ctx?.Gained;
        if (pool != null && TakeOwn(pool, move.Code, move.Quantity, role) is { } own) return own;
        if (move.Verb == Verb.Put && ctx != null && move.Quantity > 0 && TakeOnlyLoss(ctx, move.Quantity) is { } other) return other;
        if (move.Quantity > 0 && pickup?.Stacks.FirstOrDefault(s => s.Code == move.Code && s.Quantity == move.Quantity) is { } known)
        {
            return Copy(known, role, known.Quantity);
        }
        if (move.Quantity > 0 && Resolve(world, move.Code) is { } collectible)
        {
            return AuditStackData.From(new ItemStack(collectible, move.Quantity), role);
        }
        return null;
    }

    private static AuditStackData? TakeOwn(List<OwnStack> pool, string code, int quantity, AuditStackRole role)
    {
        var own = pool.FirstOrDefault(o => o.Code == code && o.Remaining > 0);
        if (own == null) return null;
        int q = quantity > 0 ? quantity : own.Remaining;
        own.Remaining = Math.Max(0, own.Remaining - q);
        if (own.Stack != null) return AuditStackData.From(own.Stack, role, q);
        return own.Data != null ? Copy(own.Data, role, q) : null;
    }

    /// <summary>
    /// What left the player's inventory when the line names something else: an ingot put on an anvil lies there as a
    /// work item, which is what vanilla logs. Null unless it is the only thing that left.
    /// </summary>
    private static AuditStackData? TakeOnlyLoss(MergeContext ctx, int quantity)
    {
        // (a tool that only changed shows up as both lost and gained)
        var left = ctx.Lost.Where(o => o.Remaining > 0 && !ctx.Gained.Any(g => g.Code == o.Code)).Take(2).ToList();
        return left.Count == 1 ? TakeOwn(ctx.Lost, left[0].Code, Math.Min(quantity, left[0].Remaining), AuditStackRole.Put) : null;
    }

    /// <summary>"Bob Took 64xgame:stick from stowed Crate on game:boat-sailed-oak at ...": the entity the crate is on.</summary>
    private static readonly Regex OnEntityRegex = new(@" on (?<entity>[^\s:]+:\S+) at ", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const int EntityReach = 16;

    /// <summary>
    /// The row for a put or take line about an entity, logged outside any action's frame (a mod that moves items on a
    /// message of its own: crates stowed on boats): there is no structured row for it, so the line is made into one.
    /// Any other line comes back as it is.
    /// </summary>
    internal static AuditRecord FromLine(AuditRecord line, IWorldAccessor? world)
    {
        if (current != null || line.Action != AuditActions.VanillaAudit || line.ActorUid == null || line.Text == null) return line;
        if (ParseMoves(line.Text) is not [{ Verb: not Verb.PickedUp, Quantity: > 0 } move]) return line;
        if (OnEntityRegex.Match(line.Text) is not { Success: true } on) return line;
        // The world is only read on the thread that changes it
        if (world != null && Environment.CurrentManagedThreadId != RuntimeEnv.ServerMainThreadId) return line;
        string code = on.Groups["entity"].Value;
        var ctx = new MergeContext { EntityCode = code };
        if (line.HasPosition && world?.GetNearestEntity(new Vec3d(line.X + 0.5, line.Y + 0.5, line.Z + 0.5), EntityReach, EntityReach, e => e.Code?.ToString() == code) is { } entity)
        {
            ctx.EntityId = entity.EntityId;
            ctx.EntityPos = entity.Pos?.AsBlockPos;
            try { ctx.EntityStack = AuditStackData.From(CaptureInventory.EntityStack(entity), AuditStackRole.Container, 1); }
            catch { /* no item stands for it */ }
        }
        if (world != null && HeldLike(world, line.ActorUid, move.Code) is { } same)
        {
            (move.Verb == Verb.Put ? ctx.Lost : ctx.Gained).Add(new OwnStack { Code = move.Code, Stack = same, Remaining = move.Quantity });
        }
        return Merge(new List<AuditRecord> { line }, line.ActorUid, world, ctx)[0];
    }

    /// <summary>A stack of the code the player has, with its attributes. Null when they have none, or several that differ.</summary>
    private static ItemStack? HeldLike(IWorldAccessor world, string uid, string code)
    {
        try
        {
            ItemStack? found = null;
            foreach (var inv in world.PlayerByUid(uid)?.InventoryManager?.InventoriesOrdered ?? Enumerable.Empty<IInventory>())
            {
                if (inv == null || inv.ClassName is GlobalConstants.creativeInvClassName or GlobalConstants.groundInvClassName) continue;
                foreach (ItemSlot slot in inv)
                {
                    if (slot?.Itemstack is not { } stack || !SameCode(stack.Collectible?.Code?.ToString(), code)) continue;
                    if (found != null && !found.Equals(world, stack, GlobalConstants.IgnoredStackAttributes)) return null;
                    found = stack;
                }
            }
            return found;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The same collectible code, with or without the "game:" domain.</summary>
    private static bool SameCode(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        static string Full(string c) => c.Contains(':') ? c : "game:" + c;
        return string.Equals(Full(a), Full(b), StringComparison.Ordinal);
    }

    private static AuditStackData Copy(AuditStackData s, AuditStackRole role, int quantity)
        => new() { Role = role, Class = s.Class, Code = s.Code, Quantity = quantity, Bytes = s.Bytes, SearchText = s.SearchText };

    /// <summary>The block at the row's position as a container: its code and its pick stack.</summary>
    private static (string? Code, AuditStackData? Stack) BlockThere(IWorldAccessor? world, AuditRecord at)
    {
        if (world == null || !at.HasPosition) return (null, null);
        try
        {
            var pos = new BlockPos(at.X, at.Y, at.Z, at.Dimension);
            Block block = world.BlockAccessor.GetBlock(pos);
            if (block == null || block.Id == 0) return (null, null);
            ItemStack? stack = null;
            try { stack = block.OnPickBlock(world, pos); } catch { /* fall back to the plain block */ }
            return (block.Code?.ToString(), AuditStackData.From(stack ?? new ItemStack(block), AuditStackRole.Container, 1));
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Pairs each vanilla "Took" / "Picked up" line with the pickup row of the same item. Vanilla writes both for
    /// every item a block interaction hands to the player (loose sticks and stones, harvesting, processing on a pile).
    /// </summary>
    private static Dictionary<AuditRecord, AuditRecord> PairPickups(List<(AuditRecord Line, List<Moved> Moves)> lines, List<AuditRecord> pickups)
    {
        var pairs = new Dictionary<AuditRecord, AuditRecord>();
        if (pickups.Count == 0) return pairs;
        var free = new List<AuditRecord>(pickups);
        foreach (var (line, moves) in lines)
        {
            foreach (var move in moves)
            {
                if (move.Verb == Verb.Put || pairs.ContainsKey(line)) continue;
                int i = free.FindIndex(p => p.Stacks.Any(s => s.Code == move.Code));
                if (i < 0) continue;
                pairs[line] = free[i];
                free.RemoveAt(i);
            }
        }
        return pairs;
    }

    private static CollectibleObject? Resolve(IWorldAccessor? world, string code)
    {
        if (world == null || code.Length == 0) return null;
        try
        {
            var loc = new AssetLocation(code);
            CollectibleObject? c = world.GetItem(loc);
            if (c == null || c.Id == 0) c = world.GetBlock(loc);
            return c != null && c.Id != 0 ? c : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A block right-clicked, which may have opened it. (Opening a container on an entity is a row of its own.)</summary>
    private static bool IsBlockUse(AuditRecord r)
        => r.Action == AuditActions.BlockUse || r.Action == AuditActions.ContainerOpen && r.Data?.ContainsKey("entityid") != true;

    private static bool IsAdminLine(string action)
        => action is AuditActions.AdminGameMode or AuditActions.AdminKick or AuditActions.AdminBan or AuditActions.AdminUnban
            or AuditActions.AdminPrivilege or AuditActions.AdminConfig;

    private static bool SamePos(AuditRecord a, AuditRecord b)
        => a.HasPosition && b.HasPosition && a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.Dimension == b.Dimension;

    private static bool Adjacent(AuditRecord a, AuditRecord b)
        => a.HasPosition && b.HasPosition && a.Dimension == b.Dimension && Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Z - b.Z) == 1;

    /// <summary>Same first code part ("game:door-...-up-opened" and "game:door-...-down-closed").</summary>
    private static bool SameKind(string? a, string? b)
    {
        static string Kind(string code)
        {
            int colon = code.IndexOf(':');
            string path = colon >= 0 ? code.Substring(colon + 1) : code;
            int dash = path.IndexOf('-');
            return dash >= 0 ? path.Substring(0, dash) : path;
        }
        return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && Kind(a) is { Length: > 0 } kind && kind == Kind(b);
    }

    private static void CopyData(AuditRecord from, AuditRecord to, string key)
    {
        if (from.Data != null && from.Data.TryGetValue(key, out var value) && to.Data?.ContainsKey(key) != true) to.WithData(key, value);
    }

    #endregion

    #region Pending "Used block" rows

    private static PendingUse? TakePending(string uid)
    {
        lock (pendingUses) return pendingUses.Remove(uid, out var p) ? p : null;
    }

    private static void Park(string uid, AuditRecord use, IAuditLog log, BlockPos pos)
    {
        PendingUse? replaced;
        lock (pendingUses)
        {
            pendingUses.Remove(uid, out replaced);
            pendingUses[uid] = new PendingUse { Record = use, Log = log, Pos = pos, SinceMs = Environment.TickCount64 };
        }
        replaced?.Log.Record(replaced.Record);
    }

    /// <summary>Stores the player's pending "Used block" row as it is (they left).</summary>
    public static void FlushPending(string uid)
    {
        if (TakePending(uid) is { } p) p.Log.Record(p.Record);
    }

    /// <summary>Stores every pending "Used block" row as it is (the server stops).</summary>
    public static void FlushAllPending()
    {
        List<PendingUse> all;
        lock (pendingUses)
        {
            all = pendingUses.Values.ToList();
            pendingUses.Clear();
        }
        foreach (var p in all) p.Log.Record(p.Record);
    }

    private static void FlushStalePending()
    {
        List<PendingUse>? stale = null;
        long now = Environment.TickCount64;
        lock (pendingUses)
        {
            if (pendingUses.Count == 0) return;
            foreach (var uid in pendingUses.Where(kv => now - kv.Value.SinceMs >= PendingUseMs).Select(kv => kv.Key).ToList())
            {
                (stale ??= new()).Add(pendingUses[uid]);
                pendingUses.Remove(uid);
            }
        }
        if (stale != null) foreach (var p in stale) p.Log.Record(p.Record);
    }

    #endregion
}

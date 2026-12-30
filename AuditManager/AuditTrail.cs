using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// Follows one stored stack from holder to holder by its <see cref="StackFingerprint"/>: a row moves the stack out of
/// one holder (a player, a container, the ground, a placed block, a trader) and into another, and the next hop is the
/// next row that moves a stack with the same fingerprint out of that holder (the previous hop, the previous row that
/// moved one into it). Identical items can't be told apart, so a hop that had another candidate close by, or where a
/// second identical item reached the holder in between, is marked uncertain and forks: the other candidates are
/// returned as <see cref="Branch"/>es, and a <see cref="Choice"/> makes the walk take one of them instead.
/// Durability may only go down along the trail.
/// </summary>
public sealed class AuditTrail
{
    public sealed class Options
    {
        /// <summary>How far (blocks, on each axis) from a drop a pickup can be.</summary>
        public int PickupRadius = 8;
        /// <summary>How long after a drop a pickup can be.</summary>
        public int PickupMinutes = 15;
        /// <summary>Hops walked each way from the starting row.</summary>
        public int MaxHops = 100;
        /// <summary>Two candidates this close in time make a hop uncertain.</summary>
        public int AmbiguitySeconds = 60;
        /// <summary>The most other ways shown at one fork.</summary>
        public int MaxBranches = 3;
    }

    /// <param name="Made">The hop into this row made a new item out of the one before: in a processing container
    /// (a firepit, a barrel, a quern...) or at a workplace (an anvil, a knapping or clay forming surface).</param>
    public readonly record struct Hop(long EntryId, int StackIndex, bool Uncertain, bool Made = false);

    /// <summary>
    /// Another way the trail could have gone from the hop (<paramref name="FromEntry"/>, <paramref name="FromIdx"/>):
    /// on to newer rows (<paramref name="Forward"/>) or back to older ones, to (<paramref name="ToEntry"/>, <paramref name="ToIdx"/>).
    /// </summary>
    public readonly record struct Branch(long FromEntry, int FromIdx, bool Forward, long ToEntry, int ToIdx);

    /// <summary>The way to take from a hop, in one direction: see <see cref="Branch"/>.</summary>
    public readonly record struct Choice(long FromEntry, int FromIdx, bool Forward);

    public sealed class Result
    {
        /// <summary>Oldest first, the starting row included.</summary>
        public readonly List<Hop> Hops = new();
        /// <summary>The ways not taken at the trail's forks.</summary>
        public readonly List<Branch> Branches = new();
        public bool CutNewest, CutOldest;
    }

    /// <summary>Who or what holds a stack between two rows of its trail.</summary>
    public enum Kind { None, Origin, Player, Container, Ground, Block, Trader }

    /// <summary>
    /// Where the stack is: who or what holds it, and where. A container that <paramref name="Transforms"/> makes things
    /// out of what is put in it; at a workplace (<paramref name="MadeOnly"/>) only that is looked for.
    /// </summary>
    internal readonly record struct Holder(Kind Kind, long ActorId = 0, int Dim = 0, int X = 0, int Y = 0, int Z = 0, long EntityId = 0, long Ts = 0,
        bool Transforms = false, bool MadeOnly = false);

    internal sealed record Row(long EntryId, int Idx, AuditStackRole Role, string Action, long ActorId, bool HasPos,
        int Dim, int X, int Y, int Z, long Ts, long EntityId, byte[] Blob, string? Data, string? Target);

    /// <summary>
    /// The inventories that make things out of what is put in them (by their inventory class, the start of the
    /// rows' "inventory" data): an item taken out of one that never went in was made there.
    /// </summary>
    internal static readonly HashSet<string> ProcessingInventories = new(StringComparer.Ordinal)
    {
        "stove", "oven", "quern", "barrel", "boiler", "condenser", "fruitpress", "forge", "stonecoffin", "crock",
        "cookedcontainer", "moldrack", "anvil", "anvilpart", "bloomery", "toolmold", "ingotmold", "crucible",
        // The firepit's own, also used by modded firepits and cauldrons
        "smelting",
        // Mods: spinning wheels and looms, a mixing bowl, butchering and smoking hooks, StoneQuarry's rubble, bee hives
        "spinningwheel", "flyshuttleloom", "mixingbowl", "butcherstation", "meathooks", "meathook", "SQ_RubbleStorage",
        "langstrothsuper", "ceramicbroodpot",
    };

    /// <summary>
    /// The inventories of blocks that are worked down into what comes out of them (StoneQuarry's slabs into rock,
    /// tree trunks into logs): nothing goes in, what is taken out was made of the block itself.
    /// </summary>
    internal static readonly HashSet<string> MaterialInventories = new(StringComparer.Ordinal) { "SQ_StoneSlab", "LM_TreeTrunk" };

    /// <summary>More machines, from the server's config (<see cref="AuditConfig.TrailMachines"/>): inventories or blocks.</summary>
    private static HashSet<string> extraMachines = new(StringComparer.Ordinal);

    internal static void SetExtraMachines(IEnumerable<string>? names)
        => extraMachines = new HashSet<string>((names ?? Array.Empty<string>()).Select(n => n?.Trim() ?? "").Where(n => n.Length > 0), StringComparer.Ordinal);

    /// <summary>
    /// Blocks that make things out of what is put on or in them without an inventory of their own that the rows name
    /// (their put/take rows come from vanilla's lines, with the block as the container), by the first part of their code.
    /// </summary>
    internal static readonly HashSet<string> ProcessingBlocks = new(StringComparer.Ordinal)
    {
        "anvil", "firepit", "clayoven", "quern", "barrel", "toolmold", "ingotmold", "crucible", "bloomery", "forge",
        "stonecoffin", "fruitpress", "pitkiln", "cookingpot", "oven",
        // Mods: a cauldron, church bell, key and button molds, and the top of the fruit press
        "cauldron", "churchbellmold", "keymold", "mold", "fruitpresstop",
    };

    /// <summary>The row happened at a processing container: by its inventory, or by its block for vanilla's lines.</summary>
    internal static bool AtProcessing(Row r)
    {
        if (InProcessing(r.Data)) return true;
        if (r.Target is not { Length: > 0 } t) return false;
        int colon = t.IndexOf(':');
        string path = t.Substring(colon + 1);
        int dash = path.IndexOf('-');
        string kind = dash >= 0 ? path.Substring(0, dash) : path;
        return ProcessingBlocks.Contains(kind) || extraMachines.Contains(kind);
    }

    /// <summary>A row's data says it happened in creative mode.</summary>
    internal static bool IsCreative(string? data) => data != null && data.Contains("\"creative\":\"True\"", StringComparison.OrdinalIgnoreCase);

    /// <summary>A craft at a workplace (see <see cref="CaptureWorkplaces"/>): the row's data names it.</summary>
    internal static bool AtWorkplace(string? data) => data != null && data.Contains("\"workplace\":", StringComparison.Ordinal);

    /// <summary>The row happened in a processing inventory (see <see cref="ProcessingInventories"/>).</summary>
    internal static bool InProcessing(string? data) => InventoryClass(data) is { } name
        && (ProcessingInventories.Contains(name) || MaterialInventories.Contains(name) || extraMachines.Contains(name));

    /// <summary>The class of the inventory a row happened in: its id up to the first dash.</summary>
    private static string? InventoryClass(string? data)
    {
        const string Key = "\"inventory\":\"";
        int at = data?.IndexOf(Key, StringComparison.Ordinal) ?? -1;
        if (at < 0) return null;
        int start = at + Key.Length, end = data!.IndexOfAny(new[] { '-', '"' }, start);
        return end > start ? data.Substring(start, end - start) : null;
    }

    private const int Candidates = 8;
    private readonly SqliteConnection conn;
    private readonly Options options;
    private readonly CancellationToken token;
    private readonly IReadOnlyDictionary<Choice, (long Entry, int Idx)> choices;

    public AuditTrail(SqliteConnection conn, Options options, CancellationToken token,
        IReadOnlyDictionary<Choice, (long Entry, int Idx)>? choices = null)
    {
        this.conn = conn;
        this.options = options;
        this.token = token;
        this.choices = choices ?? new Dictionary<Choice, (long, int)>();
    }

    /// <summary>
    /// The trail through the stack at (<paramref name="entryId"/>, <paramref name="index"/>), or null when it isn't stored.
    /// A row's container (its <see cref="AuditStackRole.Container"/> stack, or index −1 for a row stored without one) is
    /// followed as the block itself: see <see cref="WalkContainer"/>.
    /// </summary>
    public Result? Walk(long entryId, int index)
    {
        var start = index >= 0 ? ReadRow(entryId, index) : null;
        if (index < 0 || start?.Role == AuditStackRole.Container) return WalkContainer(entryId, start);
        long? fp = AuditDatabase.StackFingerprintOf(conn, entryId, index);
        if (fp == null || start == null) return null;

        var result = new Result();
        var visited = new HashSet<(long, int)> { (start.EntryId, start.Idx) };

        // Walking back: newest first. A hop's uncertainty belongs to the newer row of the two (the hop into it)
        var older = new List<Row>();
        // Hops uncertain only for their other ways: (the hop marked, the row it forks from, which way)
        var forks = new List<((long, int) Hop, (long, int) From, bool Forward)>();
        var uncertainInto = new HashSet<(long, int)>();
        var madeInto = new HashSet<(long, int)>();
        var row = start;
        // The item changes where something is made out of it: from there on the walk follows what it was made of (made into).
        // So does a block that was worked on where it stood
        long curFp = fp.Value;
        for (int i = 0; ; i++)
        {
            var holder = HolderBefore(row);
            if (holder.Kind is Kind.None or Kind.Origin) break;
            if (i >= options.MaxHops) { result.CutOldest = true; break; }
            var step = Next(curFp, row, holder, forward: false, visited);
            AddBranches(result, row, forward: false, step.Others);
            if (step.Row == null) break;
            if (step.Uncertain)
            {
                uncertainInto.Add((row.EntryId, row.Idx));
                if (!step.SecondItem) forks.Add(((row.EntryId, row.Idx), (row.EntryId, row.Idx), false));
            }
            if (step.Made) madeInto.Add((row.EntryId, row.Idx));
            if (step.Made || step.Changed)
            {
                if (AuditDatabase.StackFingerprintOf(conn, step.Row.EntryId, step.Row.Idx) is not long made) break;
                curFp = made;
            }
            older.Add(step.Row);
            visited.Add((step.Row.EntryId, step.Row.Idx));
            row = step.Row;
        }
        for (int i = older.Count - 1; i >= 0; i--)
        {
            var r = older[i];
            result.Hops.Add(new Hop(r.EntryId, r.Idx, uncertainInto.Contains((r.EntryId, r.Idx)), madeInto.Contains((r.EntryId, r.Idx))));
        }
        result.Hops.Add(new Hop(start.EntryId, start.Idx, uncertainInto.Contains((start.EntryId, start.Idx)), madeInto.Contains((start.EntryId, start.Idx))));

        row = start;
        curFp = fp.Value;
        for (int i = 0; ; i++)
        {
            var holder = HolderAfter(row);
            if (holder.Kind is Kind.None or Kind.Origin) break;
            if (i >= options.MaxHops) { result.CutNewest = true; break; }
            var step = Next(curFp, row, holder, forward: true, visited);
            AddBranches(result, row, forward: true, step.Others);
            if (step.Row == null) break;
            if (step.Made || step.Changed)
            {
                if (AuditDatabase.StackFingerprintOf(conn, step.Row.EntryId, step.Row.Idx) is not long made) break;
                curFp = made;
            }
            result.Hops.Add(new Hop(step.Row.EntryId, step.Row.Idx, step.Uncertain, step.Made));
            if (step.Uncertain && !step.SecondItem) forks.Add(((step.Row.EntryId, step.Row.Idx), (row.EntryId, row.Idx), true));
            visited.Add((step.Row.EntryId, step.Row.Idx));
            row = step.Row;
        }
        // A branch that the trail itself reaches another way is no other way
        var onTrail = result.Hops.Select(h => (h.EntryId, h.StackIndex)).ToHashSet();
        result.Branches.RemoveAll(b => onTrail.Contains((b.ToEntry, b.ToIdx)));
        // ...and a hop whose every other way is on the trail anyway is certain after all
        var certain = forks.Where(f => !result.Branches.Exists(b => (b.FromEntry, b.FromIdx) == f.From && b.Forward == f.Forward))
            .Select(f => f.Hop).ToHashSet();
        for (int i = 0; i < result.Hops.Count; i++)
        {
            var h = result.Hops[i];
            if (h.Uncertain && certain.Contains((h.EntryId, h.StackIndex))) result.Hops[i] = h with { Uncertain = false };
        }
        return result;
    }

    private void AddBranches(Result result, Row from, bool forward, List<Row>? others)
    {
        if (others == null) return;
        foreach (var o in others) result.Branches.Add(new Branch(from.EntryId, from.Idx, forward, o.EntryId, o.Idx));
    }

    /// <summary>The stack was with the player the row is about, not its own: pickpocketed, taken off for another piece, or taken out of their inventory by an admin.</summary>
    internal static bool FromOtherPlayer(AuditStackRole role, string? action) => role is AuditStackRole.Taken or AuditStackRole.Contents
        && action is AuditActions.ThieveryPickpocket or AuditActions.PlayerEquip or AuditActions.InventoryManagerTake;

    /// <summary>The stack went to the player the row is about: put on them, or into their inventory by an admin.</summary>
    internal static bool ToOtherPlayer(AuditStackRole role, string? action) => role is AuditStackRole.Put or AuditStackRole.MadeInto
        && action is AuditActions.PlayerEquip or AuditActions.InventoryManagerPut;

    /// <summary>What kind of holder a row with a stack of this role took it out of.</summary>
    public static Kind KindBefore(AuditStackRole role, string action) => role switch
    {
        _ when action == AuditActions.InventoryShuffle => Kind.Player,
        // A fallen block was a block where it fell from (see Before), whatever became of it
        _ when action == AuditActions.BlockFall => role is AuditStackRole.Placed or AuditStackRole.Dropped or AuditStackRole.Broken ? Kind.Block : Kind.None,
        // Out of the other player's inventory (see HolderBefore)
        _ when FromOtherPlayer(role, action) => Kind.Player,
        AuditStackRole.Taken => Kind.Container,
        AuditStackRole.PickedUp => Kind.Ground,
        // An explosion's blocks stood around it, not where its row is
        AuditStackRole.Broken when action == AuditActions.Explosion => Kind.None,
        AuditStackRole.Broken => Kind.Block,
        AuditStackRole.Bought => Kind.Trader,
        AuditStackRole.Created or AuditStackRole.Given or AuditStackRole.MadeOnGround or AuditStackRole.MadeInto => Kind.Origin,
        // What a craft made as a block where it was made (a knapped or clay formed block)
        AuditStackRole.Placed when action == AuditActions.Craft => Kind.Origin,
        // A Written Word sheet that wore away where it was placed (a pile, a wall), what a blast destroyed in a chest
        AuditStackRole.Consumed when AuditActions.ConsumesFromBlock(action) => Kind.Container,
        AuditStackRole.Put or AuditStackRole.Dropped or AuditStackRole.Placed or AuditStackRole.Sold
            or AuditStackRole.Consumed => Kind.Player,
        AuditStackRole.Contents when action == AuditActions.PlayerDeath => Kind.Player,
        // A broken container's contents, Written Word sheets that came off what held them, and what fell out of a corpse
        AuditStackRole.Contents when AuditActions.SpillsFromBlock(action) || action == AuditActions.WrittenWordDrop || AuditActions.SpillsFromCorpse(action) => Kind.Container,
        // A block carried with CarryOn: lifted off its spot with its contents, and set down from the player's hands
        AuditStackRole.Carried => Kind.Block,
        AuditStackRole.Contents when action == AuditActions.CarryPickup => Kind.Container,
        AuditStackRole.Contents when action is AuditActions.CarryPlace or AuditActions.CarryDrop => Kind.Player,
        // A full container put on or taken off an entity (a chest carried onto a boat), or a bag set down as a block: its contents go with it
        AuditStackRole.Contents when action is AuditActions.InventoryPut or AuditActions.GroundPut => Kind.Player,
        AuditStackRole.Contents when action is AuditActions.InventoryTake or AuditActions.GroundTake => Kind.Container,
        // The container a row happened in stood there as a block before and after it (see WalkContainer)
        AuditStackRole.Container => Kind.Block,
        _ => Kind.None,
    };

    /// <summary>
    /// What kind of holder a row with a stack of this role put it into. A broken block drops on the ground like its
    /// contents and goes on with whoever picks it up; broken in creative mode it drops nothing, so its trail ends there.
    /// </summary>
    public static Kind KindAfter(AuditStackRole role, string action) => role switch
    {
        // (a worn piece that came off and found no room fell on the ground)
        _ when action == AuditActions.InventoryShuffle => role == AuditStackRole.Dropped ? Kind.Ground : Kind.Player,
        _ when ToOtherPlayer(role, action) => Kind.Player,
        _ when action == AuditActions.BlockFall => role switch
        {
            AuditStackRole.Placed => Kind.Block,
            AuditStackRole.Dropped => Kind.Ground,
            _ => Kind.None,
        },
        // Burned away or blown up: gone, only a container's contents drop. And the bomb itself
        AuditStackRole.Broken when action is AuditActions.FireBurn or AuditActions.ExplosionBlock or AuditActions.Explosion => Kind.None,
        AuditStackRole.Container when action == AuditActions.Explosion => Kind.None,
        AuditStackRole.Taken or AuditStackRole.PickedUp or AuditStackRole.Bought
            or AuditStackRole.Created or AuditStackRole.Given => Kind.Player,
        AuditStackRole.Broken => Kind.Ground,
        AuditStackRole.MadeOnGround => Kind.Ground,
        AuditStackRole.Put or AuditStackRole.MadeInto => Kind.Container,
        AuditStackRole.Dropped => Kind.Ground,
        AuditStackRole.Placed => Kind.Block,
        AuditStackRole.Sold => Kind.Trader,
        AuditStackRole.Contents when action is AuditActions.PlayerDeath or AuditActions.WrittenWordDrop or AuditActions.ThieveryPickpocket or AuditActions.PlayerEquip || AuditActions.SpillsFromBlock(action) || AuditActions.SpillsFromCorpse(action) => Kind.Ground,
        AuditStackRole.Carried => Kind.Player,
        AuditStackRole.Contents when action == AuditActions.CarryPickup => Kind.Player,
        AuditStackRole.Contents when action is AuditActions.CarryPlace or AuditActions.CarryDrop => Kind.Container,
        AuditStackRole.Contents when action is AuditActions.InventoryPut or AuditActions.GroundPut => Kind.Container,
        AuditStackRole.Contents when action is AuditActions.InventoryTake or AuditActions.GroundTake => Kind.Player,
        AuditStackRole.Container => Kind.Block,
        _ => Kind.None,
    };

    /// <summary>
    /// <see cref="KindBefore"/> of a purchase at a player's stall (<see cref="AuditActions.IsStallTrade"/>), a block that
    /// keeps its goods like a chest, where a trader's come and go with the entity.
    /// </summary>
    public static Kind StallKindBefore(AuditStackRole role, string? data) => role switch
    {
        AuditStackRole.Bought or AuditStackRole.Contents => HasKey(data, AuditActions.AdminShop) ? Kind.Origin : Kind.Container,
        _ => KindBefore(role, AuditActions.Trade),
    };

    /// <summary><see cref="KindAfter"/> of a purchase at a player's stall. What the buyer had no room for fell on the ground.</summary>
    public static Kind StallKindAfter(AuditStackRole role) => role switch
    {
        AuditStackRole.Sold => Kind.Container,
        AuditStackRole.Contents => Kind.Ground,
        _ => KindAfter(role, AuditActions.Trade),
    };

    private static bool HasKey(string? data, string key) => data != null && data.Contains($"\"{key}\":", StringComparison.Ordinal);

    /// <summary>The holder of a purchase's stack: its goods and payment can be in the shop's register instead of the stall.</summary>
    private static Holder StallHolder(Kind kind, Row r, string register)
        => kind == Kind.Container && BlockAt(r.Data, register) is { } at ? new Holder(Kind.Container, 0, at.Dim, at.X, at.Y, at.Z) : HolderOf(kind, r);

    /// <summary>
    /// The holder the row took the stack out of. A block placed in creative mode is a copy: the held stack stays, so
    /// the block starts a trail of its own. What a workplace made was made out of what was put there.
    /// </summary>
    internal static Holder Before(Row r)
    {
        if (r.Action == AuditActions.BlockFall && KindBefore(r.Role, r.Action) == Kind.Block)
        {
            return FellFrom(r.Data) is { } from ? new Holder(Kind.Block, 0, from.Dim, from.X, from.Y, from.Z) : new Holder(Kind.None);
        }
        if ((r.Role == AuditStackRole.Placed && r.Action != AuditActions.Craft || r.Action == AuditActions.EntityPlace) && IsCreative(r.Data)) return new Holder(Kind.Origin);
        // An entity picked up whole (a raft): it was that entity, wherever it went since it was placed
        if (r.Role == AuditStackRole.PickedUp && r.EntityId != 0) return new Holder(Kind.Container, EntityId: r.EntityId);
        if (r.Action == AuditActions.Craft && r.HasPos && AtWorkplace(r.Data)
            && r.Role is AuditStackRole.Created or AuditStackRole.MadeInto or AuditStackRole.MadeOnGround or AuditStackRole.Placed)
        {
            return new Holder(Kind.Container, 0, r.Dim, r.X, r.Y, r.Z, Transforms: true, MadeOnly: true);
        }
        if (AuditActions.IsStallTrade(r.Action, r.EntityId, r.HasPos)) return StallHolder(StallKindBefore(r.Role, r.Data), r, AuditActions.StockFrom);
        return HolderOf(KindBefore(r.Role, r.Action), r);
    }

    /// <summary><see cref="Before"/>, also for what was with the player the row is about, not its own.</summary>
    private Holder HolderBefore(Row r) => FromOtherPlayer(r.Role, r.Action) ? OtherPlayer(r) : Before(r);

    /// <summary><see cref="After"/>, also for what went to the player the row is about, not its own.</summary>
    private Holder HolderAfter(Row r) => ToOtherPlayer(r.Role, r.Action) ? OtherPlayer(r) : After(r);

    /// <summary>The player the row is about (see <see cref="PlayerEntity"/>) as a holder.</summary>
    private Holder OtherPlayer(Row r)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM players WHERE uid = $uid";
        cmd.Parameters.AddWithValue("$uid", DataValue(r.Data, PlayerEntity.UidKey) ?? "");
        return cmd.ExecuteScalar() is long other ? new Holder(Kind.Player, other) : new Holder(Kind.None);
    }

    /// <summary>The lasting id of a player (see <see cref="PlayerEntity"/>) by their id in the database, 0 when there is none.</summary>
    private long LastingIdOf(long actorId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT uid FROM players WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", actorId);
        return cmd.ExecuteScalar() is string uid ? PlayerEntity.IdOf(uid) : 0;
    }

    private static string? DataValue(string? data, string key)
    {
        if (data == null) return null;
        try { return Newtonsoft.Json.Linq.JObject.Parse(data)[key]?.ToString(); }
        catch (Newtonsoft.Json.JsonException) { return null; }
    }

    /// <summary>Where a fallen block was before, from its row's "from" ("x,y,z,dim").</summary>
    private static (int X, int Y, int Z, int Dim)? FellFrom(string? data) => BlockAt(data, "from");

    /// <summary>The block position ("x,y,z,dim") in a row's data.</summary>
    private static (int X, int Y, int Z, int Dim)? BlockAt(string? data, string key)
    {
        string mark = $"\"{key}\":\"";
        int at = data?.IndexOf(mark, StringComparison.Ordinal) ?? -1;
        if (at < 0) return null;
        int start = at + mark.Length, end = data!.IndexOf('"', start);
        var parts = end < 0 ? Array.Empty<string>() : data.Substring(start, end - start).Split(',');
        return parts.Length == 4 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y)
            && int.TryParse(parts[2], out int z) && int.TryParse(parts[3], out int dim) ? (x, y, z, dim) : null;
    }

    /// <summary>The holder the row put the stack into.</summary>
    internal static Holder After(Row r) => AuditActions.IsStallTrade(r.Action, r.EntityId, r.HasPos)
        ? StallHolder(StallKindAfter(r.Role), r, AuditActions.PaidTo)
        : HolderOf(KindAfter(r.Role, r.Action), r);

    private static Holder HolderOf(Kind kind, Row r) => kind switch
    {
        Kind.Player => new Holder(Kind.Player, r.ActorId),
        // An entity's inventory (a boat's storage) by the entity, which moves; a block's by its position
        Kind.Container when r.EntityId != 0 && (r.Role != AuditStackRole.Contents || AuditActions.IsPut(r.Action) || AuditActions.IsTake(r.Action) || AuditActions.IsCarry(r.Action)
            || r.Action == AuditActions.WrittenWordDrop || AuditActions.SpillsFromCorpse(r.Action))
            => new Holder(Kind.Container, EntityId: r.EntityId),
        Kind.Container when r.HasPos => new Holder(Kind.Container, 0, r.Dim, r.X, r.Y, r.Z, Transforms: AtProcessing(r)),
        Kind.Ground when r.HasPos => new Holder(Kind.Ground, 0, r.Dim, r.X, r.Y, r.Z, 0, r.Ts),
        Kind.Block when r.HasPos => new Holder(Kind.Block, 0, r.Dim, r.X, r.Y, r.Z),
        Kind.Trader => new Holder(Kind.Trader, EntityId: r.EntityId),
        Kind.Origin => new Holder(Kind.Origin),
        _ => new Holder(Kind.None),
    };

    private static string R(AuditStackRole role) => ((int)role).ToString();
    private static string Act(string code) => $"(SELECT id FROM actions WHERE code = '{code}')";
    /// <summary>The ids of <see cref="AuditActions.SpillsFromBlock"/>.</summary>
    private static readonly string BlockSpills = $"{Act(AuditActions.BlockBreak)}, {Act(AuditActions.FireBurn)}, {Act(AuditActions.ExplosionBlock)}";
    private static readonly string CorpseSpills = $"{Act(AuditActions.DeadLootAll)}, {Act(AuditActions.DeadReturn)}, {Act(AuditActions.DeadExpire)}";
    /// <summary>The ids of <see cref="AuditActions.ConsumesFromBlock"/>.</summary>
    private static readonly string BlockConsumes = $"IFNULL({Act(AuditActions.WrittenWordWear)}, 0), IFNULL({Act(AuditActions.ThieveryBlast)}, 0), IFNULL({Act(AuditActions.ThieveryKey)}, 0)";
    /// <summary>The ids of actions whose Taken and Put stacks went between two players (<see cref="FromOtherPlayer"/>, <see cref="ToOtherPlayer"/>), not in or out of a container at the position.</summary>
    private static readonly string BetweenPlayers = $"IFNULL({Act(AuditActions.PlayerEquip)}, 0), IFNULL({Act(AuditActions.ThieveryPickpocket)}, 0), IFNULL({Act(AuditActions.InventoryManagerTake)}, 0), IFNULL({Act(AuditActions.InventoryManagerPut)}, 0)";
    /// <summary>A purchase at a stall (<see cref="AuditActions.IsStallTrade"/>).</summary>
    private static readonly string StallTrade = $"e.action_id = {Act(AuditActions.Trade)} AND e.entity_id IS NULL";
    /// <summary>The purchase's goods or payment were in the block at the position: the stall, or the register its data names (<paramref name="key"/>).</summary>
    private static string InStall(string key, string param) => $"({AtPos} AND IFNULL(e.data, '') NOT LIKE '%\"{key}\":%' OR e.data LIKE {param})";
    private const string AtPos = "e.has_pos = 1 AND e.dim = $dim AND e.x = $x AND e.y = $y AND e.z = $z";

    /// <summary>
    /// The conditions of the rows that move a stack out of <paramref name="holder"/> (<paramref name="outOf"/>) or
    /// into it, with their parameters added to <paramref name="cmd"/>. Null for a holder that has no such rows.
    /// </summary>
    private List<string>? HolderWhere(SqliteCommand cmd, Holder holder, bool outOf)
    {
        var where = new List<string>();
        switch (holder.Kind)
        {
            case Kind.Player:
                cmd.Parameters.AddWithValue("$actor", holder.ActorId);
                cmd.Parameters.AddWithValue("$self", LastingIdOf(holder.ActorId));
                where.Add(outOf
                    // Taken by a pickpocket or an admin, or off for another piece: on the other player's row, about this one
                    ? $"(s.role IN ({R(AuditStackRole.Taken)},{R(AuditStackRole.Contents)}) AND e.action_id IN ({Act(AuditActions.ThieveryPickpocket)}, {Act(AuditActions.PlayerEquip)}, {Act(AuditActions.InventoryManagerTake)}) AND e.entity_id = $self OR e.actor_id = $actor AND "
                    // A block (or entity) placed in creative mode leaves the held stack where it was
                        + $"(s.role IN ({R(AuditStackRole.Put)},{R(AuditStackRole.Dropped)},{R(AuditStackRole.Placed)},{R(AuditStackRole.Sold)},{R(AuditStackRole.Consumed)}) AND (e.action_id IS NOT {Act(AuditActions.InventoryShuffle)} OR s.role = {R(AuditStackRole.Dropped)})"
                        // A fallen block is on the row of whoever set it off, but never was theirs
                        + $" AND e.action_id IS NOT {Act(AuditActions.BlockFall)}"
                        // What was used up where it lay, not in their hands
                        + $" AND NOT (s.role = {R(AuditStackRole.Consumed)} AND e.action_id IN ({BlockConsumes}))"
                        + $" AND NOT ((s.role = {R(AuditStackRole.Placed)} OR e.action_id IS {Act(AuditActions.EntityPlace)}) AND IFNULL(e.data, '') LIKE '%\"creative\":\"True\"%')"
                        + $" OR s.role = {R(AuditStackRole.Contents)} AND e.action_id = {Act(AuditActions.PlayerDeath)}"
                        // A carried block's contents, set down with it
                        + $" OR s.role = {R(AuditStackRole.Contents)} AND e.action_id IN ({Act(AuditActions.CarryPlace)}, {Act(AuditActions.CarryDrop)}, {Act(AuditActions.InventoryPut)}, {Act(AuditActions.GroundPut)})))"
                    // Put on this player by another
                    : $"(s.role IN ({R(AuditStackRole.Put)},{R(AuditStackRole.MadeInto)}) AND e.action_id IN ({Act(AuditActions.PlayerEquip)}, {Act(AuditActions.InventoryManagerPut)}) AND e.entity_id = $self OR e.actor_id = $actor AND (s.role IN ({R(AuditStackRole.Taken)},{R(AuditStackRole.PickedUp)},{R(AuditStackRole.Bought)},{R(AuditStackRole.Created)},{R(AuditStackRole.Given)},{R(AuditStackRole.Carried)})"
                        + $" OR s.role = {R(AuditStackRole.Contents)} AND e.action_id IN ({Act(AuditActions.CarryPickup)}, {Act(AuditActions.InventoryTake)}, {Act(AuditActions.GroundTake)})))");
                return where;
            case Kind.Container:
                string at;
                if (holder.EntityId != 0)
                {
                    at = "e.entity_id = $eid";
                    cmd.Parameters.AddWithValue("$eid", holder.EntityId);
                }
                else
                {
                    at = AtPos;
                    AddPos(cmd, holder.Dim, holder.X, holder.Y, holder.Z);
                    cmd.Parameters.AddWithValue("$register", $"%\"{(outOf ? AuditActions.StockFrom : AuditActions.PaidTo)}\":\"{holder.X},{holder.Y},{holder.Z},{holder.Dim}\"%");
                }
                where.Add(outOf
                    // A full container taken or carried away takes its contents with it
                    ? $"(s.role = {R(AuditStackRole.Taken)} AND {at} AND e.action_id NOT IN ({BetweenPlayers}) OR s.role = {R(AuditStackRole.Contents)} AND e.action_id IN ({Act(AuditActions.InventoryTake)}, {Act(AuditActions.GroundTake)}, {Act(AuditActions.CarryPickup)}, {Act(AuditActions.WrittenWordDrop)}, {CorpseSpills}) AND {at}"
                        // A Written Word sheet that wore away where it was, what a blast destroyed in a chest
                        + $" OR s.role = {R(AuditStackRole.Consumed)} AND e.action_id IN ({BlockConsumes}) AND {at}"
                        // Sold at a stall, unless an admin shop made it
                        + (holder.EntityId != 0 ? "" : $" OR s.role IN ({R(AuditStackRole.Bought)},{R(AuditStackRole.Contents)}) AND {StallTrade}"
                            + $" AND IFNULL(e.data, '') NOT LIKE '%\"{AuditActions.AdminShop}\":%' AND {InStall(AuditActions.StockFrom, "$register")}")
                        // The entity itself picked up
                        + (holder.EntityId == 0 ? $" OR s.role = {R(AuditStackRole.Contents)} AND e.action_id IN ({BlockSpills}) AND {AtPos}"
                            : $" OR s.role = {R(AuditStackRole.PickedUp)} AND {at}") + ")"
                    : $"(s.role = {R(AuditStackRole.Put)} AND {at} AND e.action_id IS NOT {Act(AuditActions.InventoryShuffle)} AND e.action_id NOT IN ({BetweenPlayers})"
                        + $" OR s.role = {R(AuditStackRole.Contents)} AND e.action_id IN ({Act(AuditActions.InventoryPut)}, {Act(AuditActions.GroundPut)}, {Act(AuditActions.CarryPlace)}, {Act(AuditActions.CarryDrop)}) AND {at}"
                        // Paid at a stall
                        + (holder.EntityId != 0 ? "" : $" OR s.role = {R(AuditStackRole.Sold)} AND {StallTrade} AND {InStall(AuditActions.PaidTo, "$register")}")
                        + $" OR s.role = {R(AuditStackRole.MadeInto)} AND {at} AND e.action_id NOT IN ({BetweenPlayers}))");
                return where;
            case Kind.Ground:
                where.Add("e.has_pos = 1 AND e.dim = $dim AND e.x BETWEEN $x - $r AND $x + $r AND e.y BETWEEN $y - $r AND $y + $r AND e.z BETWEEN $z - $r AND $z + $r");
                AddPos(cmd, holder.Dim, holder.X, holder.Y, holder.Z);
                cmd.Parameters.AddWithValue("$r", Math.Max(0, options.PickupRadius));
                long window = Math.Max(1, options.PickupMinutes) * 60_000L;
                where.Add(outOf ? "e.ts BETWEEN $ts AND $ts + $win" : "e.ts BETWEEN $ts - $win AND $ts");
                cmd.Parameters.AddWithValue("$ts", holder.Ts);
                cmd.Parameters.AddWithValue("$win", window);
                where.Add(outOf
                    // (an entity picked up whole never lay there as an item)
                    ? $"s.role = {R(AuditStackRole.PickedUp)} AND e.entity_id IS NULL"
                    // Dropped items, a death's or broken container's contents, and broken blocks themselves
                    : $"(s.role IN ({R(AuditStackRole.Dropped)},{R(AuditStackRole.MadeOnGround)}) OR s.role = {R(AuditStackRole.Contents)} AND e.action_id IN ({Act(AuditActions.PlayerDeath)}, {BlockSpills}, {Act(AuditActions.WrittenWordDrop)}, {Act(AuditActions.ThieveryPickpocket)}, {Act(AuditActions.PlayerEquip)}, {Act(AuditActions.Trade)}, {CorpseSpills})"
                        + $" OR s.role = {R(AuditStackRole.Broken)} AND e.action_id = {Act(AuditActions.BlockBreak)})");
                return where;
            case Kind.Trader:
                if (holder.EntityId == 0) return null;
                where.Add("e.entity_id = $eid");
                cmd.Parameters.AddWithValue("$eid", holder.EntityId);
                where.Add($"s.role = {(outOf ? R(AuditStackRole.Bought) : R(AuditStackRole.Sold))}");
                return where;
            default:
                return null;
        }
    }

    /// <summary>One step of the walk: the row chosen, whether it is uncertain, and the other ways (null when none).</summary>
    /// <param name="Changed">The same thing, with another fingerprint from there on (a block chiseled where it stands, ore that dropped as an item).</param>
    private readonly record struct Step(Row? Row, bool Uncertain, List<Row>? Others, bool SecondItem = false, bool Made = false, bool Changed = false);

    /// <summary>
    /// The next row (or, walking back, the previous one) with a stack of the fingerprint that moves it out of (into)
    /// <paramref name="holder"/>. Taken from <see cref="choices"/> when one was made for this hop; otherwise the
    /// nearest. The hop forks when another candidate was close by in time, or when a second identical item reached
    /// the holder (or, walking back, left it) between the two rows: then either item could be the one followed.
    /// </summary>
    private Step Next(long fp, Row from, Holder holder, bool forward, HashSet<(long, int)> visited)
    {
        token.ThrowIfCancellationRequested();
        if (holder.Kind == Kind.Block)
        {
            var next = NextOnBlock(fp, from, holder, forward, visited, out bool worked);
            return new Step(next, false, null, Changed: worked);
        }

        var candidates = holder.MadeOnly ? new List<Row>() : Moves(fp, from, holder, forward, visited);
        // A block that drops as the item of its own code (ore), and that item back to the block
        bool changed = false;
        if (candidates.Count == 0 && holder.Kind == Kind.Ground && from.Role == (forward ? AuditStackRole.Broken : AuditStackRole.PickedUp)
            && OtherClassFingerprint(from, forward ? EnumItemClass.Block : EnumItemClass.Item) is long dropped)
        {
            candidates = Moves(dropped, from, holder, forward, visited);
            if (!forward) candidates.RemoveAll(c => c.Role != AuditStackRole.Broken);
            changed = candidates.Count > 0;
        }
        // Nothing came out as it went in (or went in as it came out): look for what was made of it (or what it was made of)
        bool made = false;
        if (candidates.Count == 0 && holder.Transforms && holder.EntityId == 0)
        {
            candidates = MadeCandidates(from, holder, forward, visited);
            made = candidates.Count > 0;
        }
        if (candidates.Count == 0) return default;

        var nearest = candidates[0];
        var chosen = nearest;
        if (choices.TryGetValue(new Choice(from.EntryId, from.Idx, forward), out var pick)
            && candidates.Find(c => c.EntryId == pick.Entry && c.Idx == pick.Idx) is { } picked)
        {
            chosen = picked;
        }

        var others = new List<Row>();
        void Other(Row? r)
        {
            if (r != null && !ReferenceEquals(r, chosen) && !others.Contains(r) && others.Count < Math.Max(1, options.MaxBranches)) others.Add(r);
        }
        // A way chosen by hand keeps the nearest one as the other way, so it can be gone back to
        if (!ReferenceEquals(chosen, nearest)) Other(nearest);
        foreach (var c in candidates)
        {
            if (c.EntryId != nearest.EntryId && Math.Abs(c.Ts - nearest.Ts) <= options.AmbiguitySeconds * 1000L) Other(c);
        }
        bool second = !made && SecondItemBetween(fp, holder, forward, from.EntryId, chosen.EntryId);
        // With a second item about, the followed one may be the one that went the next way instead
        if (second) Other(candidates.Find(c => !ReferenceEquals(c, chosen) && c.EntryId != chosen.EntryId));
        return new Step(chosen, others.Count > 0 || second, others.Count > 0 ? others : null, second, made, changed);
    }

    /// <summary>The rows with a stack of the fingerprint that moves it out of (walking back, into) the holder, nearest first.</summary>
    private List<Row> Moves(long fp, Row from, Holder holder, bool forward, HashSet<(long, int)> visited)
    {
        var moves = new List<Row>();
        using var cmd = conn.CreateCommand();
        var where = HolderWhere(cmd, holder, outOf: forward);
        if (where == null) return moves;
        where.Insert(0, forward ? "s.entry_id > $cur" : "s.entry_id < $cur");
        where.Insert(0, "s.fp = $fp");
        cmd.Parameters.AddWithValue("$fp", fp);
        cmd.Parameters.AddWithValue("$cur", from.EntryId);
        cmd.CommandText = RowColumns
            + " FROM stacks s CROSS JOIN entries e ON e.id = s.entry_id JOIN actions a ON a.id = e.action_id"
            + " WHERE " + string.Join(" AND ", where)
            + (forward ? " ORDER BY s.entry_id ASC" : " ORDER BY s.entry_id DESC") + " LIMIT " + Candidates;

        // A stack without readable bytes has an unknown durability: it fits anywhere
        bool fromKnown = StackFingerprint.TryReadDurability(from.Blob, out int? fromDurability);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var r = Read(reader);
            if (visited.Contains((r.EntryId, r.Idx))) continue;
            if (fromKnown && StackFingerprint.TryReadDurability(r.Blob, out int? toDurability) && !DurabilityFits(fromDurability, toDurability, forward)) continue;
            moves.Add(r);
        }
        return moves;
    }

    /// <summary>The fingerprint of the row's stack as the other class (a block as the item of the same code), null when it isn't of <paramref name="own"/>.</summary>
    private long? OtherClassFingerprint(Row r, EnumItemClass own)
    {
        if (ClassAndCode(r) is not { } stack || stack.Class != (int)own) return null;
        return StackFingerprint.FromBytes(r.Blob, (int)(own == EnumItemClass.Block ? EnumItemClass.Item : EnumItemClass.Block), stack.Code);
    }

    private (int Class, string Code)? ClassAndCode(Row r)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT s.class, IFNULL(c.code, s.code) FROM stacks s LEFT JOIN codes c ON c.id = s.code_id WHERE s.entry_id = $e AND s.idx = $i";
        cmd.Parameters.AddWithValue("$e", r.EntryId);
        cmd.Parameters.AddWithValue("$i", r.Idx);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0), reader.GetString(1)) : null;
    }

    /// <summary>
    /// At a processing container or workplace: walking on from a put, what was made there afterwards (an item taken
    /// out when none of it was inside, or what a craft there made); walking back, what was put in and never came out again.
    /// Only within the container's life (between its breaks). Nearest first.
    /// </summary>
    private List<Row> MadeCandidates(Row from, Holder holder, bool forward, HashSet<(long, int)> visited)
    {
        if (forward) return MadeFrom(from, holder, visited);
        using var cmd = conn.CreateCommand();
        const string At2 = "e2.has_pos = 1 AND e2.dim = $dim AND e2.x = $x AND e2.y = $y AND e2.z = $z";
        cmd.CommandText = RowColumns + " FROM entries e CROSS JOIN stacks s ON s.entry_id = e.id JOIN actions a ON a.id = e.action_id"
            + " WHERE e.has_pos = 1 AND e.dim = $dim AND e.x = $x AND e.y = $y AND e.z = $z"
            + $" AND e.id > IFNULL((SELECT MAX(e2.id) FROM entries e2 CROSS JOIN stacks s2 ON s2.entry_id = e2.id WHERE {At2} AND e2.id < $cur AND s2.role IN ({R(AuditStackRole.Broken)},{R(AuditStackRole.Carried)})), -9223372036854775807)"
            + $" AND e.id < $cur AND s.role = {R(AuditStackRole.Put)} AND e.action_id IS NOT {Act(AuditActions.InventoryShuffle)} AND e.action_id NOT IN ({BetweenPlayers})"
            + $" AND NOT EXISTS (SELECT 1 FROM entries e2 CROSS JOIN stacks s2 ON s2.entry_id = e2.id WHERE {At2} AND e2.id > e.id AND e2.id < $cur"
            + $" AND s2.role = {R(AuditStackRole.Taken)} AND s2.fp = s.fp)"
            + " ORDER BY e.id DESC, s.idx LIMIT " + Candidates;
        AddPos(cmd, holder.Dim, holder.X, holder.Y, holder.Z);
        cmd.Parameters.AddWithValue("$cur", from.EntryId);
        var list = new List<Row>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var r = Read(reader);
            if (!visited.Contains((r.EntryId, r.Idx))) list.Add(r);
        }
        reader.Close();
        // Nothing was put in: it was made of the block that stood there
        if (list.Count == 0 && InventoryClass(from.Data) is { } name && MaterialInventories.Contains(name)
            && BlockPlaced(holder, from.EntryId) is { } block && !visited.Contains((block.EntryId, block.Idx))) list.Add(block);
        return list;
    }

    /// <summary>
    /// What was made at the holder's spot after the row. Counts what went in and out from the start: a crucible put back
    /// once doesn't make every later one an item that was put in.
    /// </summary>
    private List<Row> MadeFrom(Row from, Holder holder, HashSet<(long, int)> visited)
    {
        var made = new List<(long Entry, int Idx)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT s.entry_id, s.idx, s.role, s.qty, s.fp, e.action_id IS {Act(AuditActions.Craft)}, e.action_id IN ({BetweenPlayers})"
                + " FROM entries e CROSS JOIN stacks s ON s.entry_id = e.id WHERE e.has_pos = 1 AND e.dim = $dim AND e.x = $x AND e.y = $y AND e.z = $z"
                + $" AND s.role IN ({R(AuditStackRole.Put)},{R(AuditStackRole.Taken)},{R(AuditStackRole.Broken)},{R(AuditStackRole.Carried)},"
                + $"{R(AuditStackRole.Created)},{R(AuditStackRole.MadeInto)},{R(AuditStackRole.MadeOnGround)},{R(AuditStackRole.Placed)}) ORDER BY e.id, s.idx";
            AddPos(cmd, holder.Dim, holder.X, holder.Y, holder.Z);
            var inside = new Dictionary<long, long>();
            using var reader = cmd.ExecuteReader();
            while (made.Count < Candidates && reader.Read())
            {
                long entry = reader.GetInt64(0);
                bool after = entry > from.EntryId, craft = reader.GetInt64(5) != 0;
                var key = (entry, reader.GetInt32(1));
                switch ((AuditStackRole)reader.GetInt32(2))
                {
                    case AuditStackRole.Broken or AuditStackRole.Carried:
                        // The container's life ends
                        if (after) return Rows();
                        inside.Clear();
                        break;
                    case AuditStackRole.Put when !reader.IsDBNull(4):
                        inside[reader.GetInt64(4)] = inside.GetValueOrDefault(reader.GetInt64(4)) + reader.GetInt64(3);
                        break;
                    case AuditStackRole.Taken:
                        long had = reader.IsDBNull(4) ? 0 : inside.GetValueOrDefault(reader.GetInt64(4));
                        if (had > 0) inside[reader.GetInt64(4)] = Math.Max(0, had - reader.GetInt64(3));
                        else if (after && reader.GetInt64(6) == 0 && !visited.Contains(key)) made.Add(key);
                        break;
                    case AuditStackRole.Created or AuditStackRole.MadeInto or AuditStackRole.MadeOnGround or AuditStackRole.Placed:
                        if (after && craft && !visited.Contains(key)) made.Add(key);
                        break;
                }
            }
        }
        return Rows();

        List<Row> Rows() => made.Select(m => ReadRow(m.Entry, m.Idx)).OfType<Row>().ToList();
    }

    /// <summary>The placement of the block at the holder's spot, null when it isn't recorded.</summary>
    private Row? BlockPlaced(Holder at, long before)
        => LifeEvent((at.Dim, at.X, at.Y, at.Z), before, forward: false) is { Role: AuditStackRole.Placed } placed ? placed : null;

    /// <summary>
    /// Whether another stack of the fingerprint reached the holder (walking on; walking back, left it) strictly between
    /// the two rows: the holder then had two identical items, and either could have gone the way followed. Only
    /// players and containers keep items like that; the ground and traders are matched by place and time.
    /// </summary>
    private bool SecondItemBetween(long fp, Holder holder, bool forward, long fromEntry, long toEntry)
    {
        if (holder.Kind is not (Kind.Player or Kind.Container)) return false;
        using var cmd = conn.CreateCommand();
        var where = HolderWhere(cmd, holder, outOf: !forward);
        if (where == null) return false;
        where.Insert(0, "s.entry_id > $lo AND s.entry_id < $hi");
        where.Insert(0, "s.fp = $fp");
        cmd.Parameters.AddWithValue("$fp", fp);
        cmd.Parameters.AddWithValue("$lo", Math.Min(fromEntry, toEntry));
        cmd.Parameters.AddWithValue("$hi", Math.Max(fromEntry, toEntry));
        cmd.CommandText = "SELECT 1 FROM stacks s CROSS JOIN entries e ON e.id = s.entry_id WHERE " + string.Join(" AND ", where) + " LIMIT 1";
        using var reader = cmd.ExecuteReader();
        return reader.Read();
    }

    /// <summary>
    /// The block holder's next (previous) row: whatever next removed (last placed) the block at its position, which
    /// continues the trail only when it is the same item, or one of the same code: that block was worked on where it stood
    /// (<paramref name="changed"/>: chiseled, a sawhorse loaded). A later block of the same kind at the same spot is
    /// another one: the trail never jumps over a break or placement to reach it.
    /// </summary>
    private Row? NextOnBlock(long fp, Row from, Holder holder, bool forward, HashSet<(long, int)> visited, out bool changed)
    {
        changed = false;
        using var cmd = conn.CreateCommand();
        // Entries first, by position: a block's spot has few rows, the fingerprint index would scan every like item
        cmd.CommandText = RowColumns + " FROM entries e CROSS JOIN stacks s ON s.entry_id = e.id JOIN actions a ON a.id = e.action_id"
            + " WHERE e.has_pos = 1 AND e.dim = $dim AND e.x = $x AND e.y = $y AND e.z = $z"
            + // (an explosion's row is at its bomb, the blocks on it stood elsewhere)
            (forward ? " AND e.id > $cur AND (s.role IN ($broken, $carried) AND a.code NOT IN ($fall, $boom) OR s.role = $container AND a.code = $boom)" : " AND e.id < $cur AND s.role = $placed")
            + (forward ? " ORDER BY e.id ASC, s.idx" : " ORDER BY e.id DESC, s.idx") + " LIMIT 1";
        AddPos(cmd, holder.Dim, holder.X, holder.Y, holder.Z);
        cmd.Parameters.AddWithValue("$cur", from.EntryId);
        cmd.Parameters.AddWithValue("$broken", (int)AuditStackRole.Broken);
        cmd.Parameters.AddWithValue("$carried", (int)AuditStackRole.Carried);
        cmd.Parameters.AddWithValue("$placed", (int)AuditStackRole.Placed);
        if (forward)
        {
            cmd.Parameters.AddWithValue("$fall", AuditActions.BlockFall);
            cmd.Parameters.AddWithValue("$boom", AuditActions.Explosion);
            cmd.Parameters.AddWithValue("$container", (int)AuditStackRole.Container);
        }
        Row? r;
        using (var reader = cmd.ExecuteReader()) r = reader.Read() ? Read(reader) : null;
        if (forward && FallFrom((holder.Dim, holder.X, holder.Y, holder.Z), from.EntryId, fp) is { } fall && (r == null || fall.EntryId < r.EntryId)) r = fall;
        if (r == null || visited.Contains((r.EntryId, r.Idx))) return null;
        if (AuditDatabase.StackFingerprintOf(conn, r.EntryId, r.Idx) != fp)
        {
            if (ClassAndCode(from) is not { Class: (int)EnumItemClass.Block } block || ClassAndCode(r) != block) return null;
            changed = true;
        }
        bool fromKnown = StackFingerprint.TryReadDurability(from.Blob, out int? fromDurability);
        if (fromKnown && StackFingerprint.TryReadDurability(r.Blob, out int? toDurability) && !DurabilityFits(fromDurability, toDurability, forward)) return null;
        return r;
    }

    /// <summary>How far to the side (on each axis) a falling block's landing is looked for.</summary>
    private const int FallReach = 4;

    /// <summary>
    /// The next row after <paramref name="cur"/> of the block at this spot falling. The row is where the block landed, so it
    /// is looked for in the columns around, each on the position index.
    /// </summary>
    /// <param name="fp">The stack to prefer, when the block broke into several.</param>
    private Row? FallFrom((int Dim, int X, int Y, int Z) at, long cur, long? fp)
    {
        using var cmd = conn.CreateCommand();
        static string Around(int v) => string.Join(",", Enumerable.Range(v - FallReach, 2 * FallReach + 1));
        cmd.CommandText = RowColumns + " FROM entries e INDEXED BY ix_entries_pos CROSS JOIN stacks s ON s.entry_id = e.id JOIN actions a ON a.id = e.action_id"
            + $" WHERE e.has_pos = 1 AND e.x IN ({Around(at.X)}) AND e.z IN ({Around(at.Z)}) AND e.dim = $dim AND e.action_id = {Act(AuditActions.BlockFall)} AND e.id > $cur"
            + $" AND instr(e.data, $from) > 0 AND s.role IN ({R(AuditStackRole.Placed)},{R(AuditStackRole.Dropped)},{R(AuditStackRole.Broken)})"
            + " ORDER BY e.id, s.fp IS NOT $fp, s.idx LIMIT 1";
        cmd.Parameters.AddWithValue("$dim", at.Dim);
        cmd.Parameters.AddWithValue("$cur", cur);
        cmd.Parameters.AddWithValue("$from", $"\"from\":\"{at.X},{at.Y},{at.Z},{at.Dim}\"");
        cmd.Parameters.AddWithValue("$fp", (object?)fp ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>
    /// The life of the block container a row happened at (a chest taken from, a door opened), followed as the block
    /// itself and not by what went in or out: the placement that made the block there, the removal that ended it, and
    /// on from both like any stack (made, carried, placed somewhere else, broken again...). When neither is recorded the
    /// row itself is all there is.
    /// </summary>
    private Result? WalkContainer(long entryId, Row? clicked)
    {
        Result? result = null;
        if (ReadPos(entryId) is { } at)
        {
            var placed = LifeEvent(at, entryId, forward: false);
            var removed = LifeEvent(at, entryId, forward: true);
            if (placed != null) result = Walk(placed.EntryId, placed.Idx);
            if (removed != null && result?.Hops.Exists(h => h.EntryId == removed.EntryId && h.StackIndex == removed.Idx) != true
                && Walk(removed.EntryId, removed.Idx) is { } after)
            {
                result = result == null ? after : Merge(result, after);
            }
        }
        if (result != null && result.Hops.Count > 0) return result;
        result = new Result();
        if (clicked != null) result.Hops.Add(new Hop(clicked.EntryId, clicked.Idx, false));
        return result;
    }

    /// <summary>Two walks of one life, oldest first, each hop once.</summary>
    private static Result Merge(Result older, Result newer)
    {
        var merged = new Result { CutOldest = older.CutOldest, CutNewest = newer.CutNewest };
        var seen = new HashSet<(long, int)>();
        foreach (var hop in older.Hops.Concat(newer.Hops).OrderBy(h => h.EntryId))
        {
            if (seen.Add((hop.EntryId, hop.StackIndex))) merged.Hops.Add(hop);
        }
        foreach (var b in older.Branches.Concat(newer.Branches))
        {
            if (!seen.Contains((b.ToEntry, b.ToIdx)) && !merged.Branches.Contains(b)) merged.Branches.Add(b);
        }
        return merged;
    }

    /// <summary>
    /// The block's placement (walking back from <paramref name="cur"/>) or removal (walking on): a block placed or
    /// broken there, or a block set down and taken back (a basket, a crock). Items piled on the ground aren't a block
    /// and are skipped. Null when the nearest one is the other kind: the block was there before the log, or still is.
    /// </summary>
    private Row? LifeEvent((int Dim, int X, int Y, int Z) at, long cur, bool forward)
    {
        using var cmd = conn.CreateCommand();
        // The target is the row's last column (see RowColumns)
        cmd.CommandText = RowColumns + " FROM entries e CROSS JOIN stacks s ON s.entry_id = e.id JOIN actions a ON a.id = e.action_id"
            + " WHERE e.has_pos = 1 AND e.dim = $dim AND e.x = $x AND e.y = $y AND e.z = $z"
            + (forward ? " AND e.id >= $cur" : " AND e.id <= $cur")
            + " AND (s.role = $placed AND a.code IN ($place, $cplace, $cdrop, $fall) OR s.role = $broken AND a.code IN ($break, $burn, $blown) OR s.role = $container AND a.code = $boom OR s.role = $carried AND a.code = $cpickup"
            + " OR s.role = $put AND a.code = $gput OR s.role = $taken AND a.code = $gtake)"
            + (forward ? " ORDER BY e.id ASC, s.idx" : " ORDER BY e.id DESC, s.idx") + " LIMIT 64";
        AddPos(cmd, at.Dim, at.X, at.Y, at.Z);
        cmd.Parameters.AddWithValue("$cur", cur);
        cmd.Parameters.AddWithValue("$placed", (int)AuditStackRole.Placed);
        cmd.Parameters.AddWithValue("$broken", (int)AuditStackRole.Broken);
        cmd.Parameters.AddWithValue("$put", (int)AuditStackRole.Put);
        cmd.Parameters.AddWithValue("$taken", (int)AuditStackRole.Taken);
        cmd.Parameters.AddWithValue("$place", AuditActions.BlockPlace);
        cmd.Parameters.AddWithValue("$break", AuditActions.BlockBreak);
        cmd.Parameters.AddWithValue("$burn", AuditActions.FireBurn);
        cmd.Parameters.AddWithValue("$blown", AuditActions.ExplosionBlock);
        cmd.Parameters.AddWithValue("$boom", AuditActions.Explosion);
        cmd.Parameters.AddWithValue("$container", (int)AuditStackRole.Container);
        cmd.Parameters.AddWithValue("$fall", AuditActions.BlockFall);
        cmd.Parameters.AddWithValue("$gput", AuditActions.GroundPut);
        cmd.Parameters.AddWithValue("$gtake", AuditActions.GroundTake);
        cmd.Parameters.AddWithValue("$carried", (int)AuditStackRole.Carried);
        cmd.Parameters.AddWithValue("$cpickup", AuditActions.CarryPickup);
        cmd.Parameters.AddWithValue("$cplace", AuditActions.CarryPlace);
        cmd.Parameters.AddWithValue("$cdrop", AuditActions.CarryDrop);
        var fall = forward ? FallFrom(at, cur, null) : null;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var r = Read(reader);
            bool ground = r.Action is AuditActions.GroundPut or AuditActions.GroundTake;
            if (ground && AuditActions.IsOnGround(r.Target)) continue;
            if (fall != null && fall.EntryId < r.EntryId) return fall;
            bool placement = r.Role is AuditStackRole.Placed or AuditStackRole.Put;
            return placement == !forward ? r : null;
        }
        return fall;
    }

    private (int Dim, int X, int Y, int Z)? ReadPos(long entryId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT dim, x, y, z FROM entries WHERE id = $e AND has_pos = 1";
        cmd.Parameters.AddWithValue("$e", entryId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)) : null;
    }

    private static void AddPos(SqliteCommand cmd, int dim, int x, int y, int z)
    {
        cmd.Parameters.AddWithValue("$dim", dim);
        cmd.Parameters.AddWithValue("$x", x);
        cmd.Parameters.AddWithValue("$y", y);
        cmd.Parameters.AddWithValue("$z", z);
    }

    private const string RowColumns = "SELECT s.entry_id, s.idx, s.role, a.code, IFNULL(e.actor_id, 0), e.has_pos, e.dim, e.x, e.y, e.z, e.ts, IFNULL(e.entity_id, 0), " + StackBlobs.Columns + ", e.data,"
        + " IFNULL((SELECT value FROM targets WHERE id = e.target_id), e.target)";

    /// <summary>
    /// Durability only goes down with time. A stack without the attribute has never been used (full durability), so
    /// it can come before a used one, never after.
    /// </summary>
    internal static bool DurabilityFits(int? from, int? to, bool forward)
    {
        int? older = forward ? from : to, newer = forward ? to : from;
        if (older == null) return true;
        if (newer == null) return false;
        return newer.Value <= older.Value;
    }

    private Row? ReadRow(long entryId, int index)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = RowColumns + " FROM stacks s JOIN entries e ON e.id = s.entry_id JOIN actions a ON a.id = e.action_id WHERE s.entry_id = $e AND s.idx = $i";
        cmd.Parameters.AddWithValue("$e", entryId);
        cmd.Parameters.AddWithValue("$i", index);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    private static Row Read(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetInt32(1), (AuditStackRole)r.GetInt32(2), r.GetString(3), r.GetInt64(4), r.GetInt32(5) != 0,
        r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt64(10), r.GetInt64(11), StackBlobs.Read(r, 12),
        r.IsDBNull(14) ? null : r.GetString(14), r.IsDBNull(15) ? null : r.GetString(15));
}

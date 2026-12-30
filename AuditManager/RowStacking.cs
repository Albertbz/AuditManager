using System;
using System.Collections.Generic;
using System.Linq;

namespace AuditManager;

/// <summary>
/// Which rows of the browser stack into one: the same player doing the same action to the same thing, each within
/// <see cref="DefaultMaxGapMs"/> of the one before. A few actions stack with each other (see <see cref="Family"/>): the
/// opened stack still lists them in the order they happened. Only the display stacks; every entry is still stored and shown on its own
/// when the stack is opened. Works on the packet data alone, so it runs (and is tested) without a client.
/// </summary>
public static class RowStacking
{
    /// <summary>The longest pause between two rows of one stack.</summary>
    public const long DefaultMaxGapMs = 120_000;

    /// <summary>How far (in blocks, along any axis) a building row may be from the one before it in its stack.</summary>
    public const int BuildingReach = 8;

    /// <summary>Breaking, placing and changing blocks in one area, with what fell or burned there: one stack, whatever the mix.</summary>
    public const string BuildingFamily = "building";
    /// <summary>Taking from and putting into one container, or another player's inventory: one stack per visit.</summary>
    public const string ContainerFamily = "container";

    /// <summary>An explosion with the containers it blew up, and the other bombs it set off.</summary>
    public const string ExplosionFamily = "explosion";

    /// <summary>Healing one player or animal: every item begun and applied is one stack.</summary>
    public const string HealingFamily = "healing";

    /// <summary>The kind of actions that stack together with this one (see <see cref="BuildingFamily"/>), or null when only the same action does.</summary>
    public static string? Family(string? action) => action switch
    {
        AuditActions.BlockBreak or AuditActions.BlockPlace or AuditActions.BlockChange or AuditActions.BlockFall
            or AuditActions.FireSpread or AuditActions.FireBurn => BuildingFamily,
        AuditActions.Explosion or AuditActions.ExplosionBlock or AuditActions.ThieveryBlast => ExplosionFamily,
        AuditActions.InventoryTake or AuditActions.InventoryPut or AuditActions.InventoryManagerTake or AuditActions.InventoryManagerPut => ContainerFamily,
        AuditActions.PlayerHealStart or AuditActions.PlayerHeal => HealingFamily,
        _ => null,
    };

    /// <summary>Whether the action's rows only stack within <see cref="BuildingReach"/> of each other: work on blocks in one area.</summary>
    private static bool ByArea(string? action) => Family(action) is BuildingFamily or ExplosionFamily
        || action is AuditActions.BlockReinforce or AuditActions.BlockUnreinforce or AuditActions.BlockIgnite;

    /// <summary>
    /// What a row stacks by: player, action (or its family) and the thing it is about. Null when the row never stacks
    /// (kills and fights are already one row each, joins and admin actions should stand out, log lines say different things).
    /// </summary>
    public static string? StackKey(AuditEntryDto e)
    {
        string? actor = e.ActorUid ?? e.ActorName;
        if (string.IsNullOrEmpty(actor)) return null;
        string pos = e.HasPosition ? $"{e.Dimension}/{e.X}/{e.Y}/{e.Z}" : "-";
        string? subject = e.Action switch
        {
            // Digging, building, fixing a wall: any blocks, as long as each is near the others (see CanJoin)
            _ when ByArea(e.Action) => e.HasPosition ? $"{e.Dimension}" : null,
            // Breaking away at one reinforced block
            AuditActions.BlockWeaken => pos,
            // One container, items both ways
            AuditActions.InventoryTake or AuditActions.InventoryPut => pos,
            // Whatever items: picking up drops, setting things down
            AuditActions.GroundPut or AuditActions.GroundTake or AuditActions.ItemPickup or AuditActions.ItemDrop
                // Pinning sheets to walls and taking them off
                or AuditActions.WrittenWordWallPut or AuditActions.WrittenWordWallTake => "",
            // Sorting one's own inventories: whatever moved, wherever the player stood
            AuditActions.InventoryShuffle => "",
            // Dressing one other player
            AuditActions.PlayerEquip => e.Target ?? "",
            // One player's inventory, items both ways
            AuditActions.InventoryManagerTake or AuditActions.InventoryManagerPut => "player " + (e.Target ?? ""),
            // Healing one player, or animals of one kind
            AuditActions.PlayerHealStart or AuditActions.PlayerHeal => e.Target ?? "",
            // Taking items out of the creative inventory: whatever was taken, wherever the player stood
            AuditActions.InventoryCreative => "",
            // A door or lever used again and again, or locked and unlocked
            AuditActions.BlockUse or AuditActions.ContainerOpen or AuditActions.ThieveryKeyUse => (e.Target ?? "") + "@" + pos,
            AuditActions.Craft => e.Stacks.FirstOrDefault(s => s.Role == (int)AuditStackRole.Created)?.Code ?? e.Target ?? "",
            AuditActions.Chat => e.Target ?? "",
            AuditActions.Command => FirstWord(e.Text),
            _ => null,
        };
        return subject == null ? null : actor + "|" + (Family(e.Action) ?? e.Action) + "|" + subject;
    }

    /// <summary>
    /// Rows of one player this close in time are one action (an axe felling a whole tree, a scythe through a field): building
    /// rows that close to the stack's last row join it however far apart their blocks are.
    /// </summary>
    public const long SameActionMs = 250;

    /// <summary>How many of a building stack's latest blocks a new row is checked against.</summary>
    public const int MaxNeighbourScan = 256;

    /// <summary>
    /// Whether a row with the same key may join the stack of these rows: a building row must be within
    /// <see cref="BuildingReach"/> of one of its blocks (not only the last, so going back and forth along a wall or the
    /// spread of a tree keeps it), or come with the stack's last row as one action.
    /// </summary>
    private static bool CanJoin(IReadOnlyList<AuditEntryDto> entries, List<int> members, AuditEntryDto e)
    {
        if (!ByArea(e.Action)) return true;
        if (Math.Abs(entries[members[^1]].TimestampMs - e.TimestampMs) <= SameActionMs) return true;
        if (!e.HasPosition) return false;
        // Newest first: the blocks just worked on are the likeliest neighbours. Only the last few hundred, so a huge stack
        // (thousands of entries loaded) doesn't make grouping slow
        for (int k = members.Count - 1; k >= Math.Max(0, members.Count - MaxNeighbourScan); k--)
        {
            var m = entries[members[k]];
            if (m.HasPosition && m.Dimension == e.Dimension
                && Math.Max(Math.Abs(m.X - e.X), Math.Max(Math.Abs(m.Y - e.Y), Math.Abs(m.Z - e.Z))) <= BuildingReach) return true;
        }
        return false;
    }

    /// <summary>
    /// What makes two items of a stacked row the same, so they are counted as one: the code, the data (what
    /// <see cref="StackFingerprint"/> goes by, so wear and temperature don't matter) and the shown name. Two parchments
    /// with different titles are two items. The name also tells apart what the fingerprint leaves out, where it shows.
    /// </summary>
    public static (string Code, long? Fingerprint, string? Name) ItemKey(AuditStackDto stack, string? name)
        => (stack.Code, StackFingerprint.FromBytes(stack.Bytes, stack.Class, stack.Code), name);

    private static string FirstWord(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string t = text.TrimStart();
        int space = t.IndexOf(' ');
        return (space >= 0 ? t.Substring(0, space) : t).ToLowerInvariant();
    }

    /// <summary>
    /// The stacks of a list, newest first: each is the indices of its rows, newest first, and the stacks are in the order
    /// of their newest row. A row joins its player's open stack when it has the same key and is within
    /// <paramref name="maxGapMs"/> of that stack's last row. Anything else the same player did in between ends the stack,
    /// so a player's own rows keep their order (break, place, break stays three rows); other players' rows in between
    /// don't, and keep their place. <paramref name="extraKey"/> can split stacks further (the browser splits them by day).
    /// </summary>
    public static List<List<int>> Group(IReadOnlyList<AuditEntryDto> entries, Func<AuditEntryDto, string>? extraKey = null, long maxGapMs = DefaultMaxGapMs)
    {
        var groups = new List<List<int>>();
        // Each player's latest stack, the only one their next row can join
        var open = new Dictionary<string, (string? Key, List<int> Members, long LastMs)>();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            string? actor = e.ActorUid ?? e.ActorName;
            string? key = StackKey(e);
            if (key != null && extraKey != null) key += "|" + extraKey(e);
            if (key != null && actor != null && open.TryGetValue(actor, out var g) && g.Key == key && Math.Abs(g.LastMs - e.TimestampMs) <= maxGapMs
                && CanJoin(entries, g.Members, e))
            {
                g.Members.Add(i);
                open[actor] = (key, g.Members, e.TimestampMs);
                continue;
            }
            var members = new List<int> { i };
            groups.Add(members);
            // A row that never stacks still ends the player's stack
            if (!string.IsNullOrEmpty(actor)) open[actor] = (key, members, e.TimestampMs);
        }
        return groups;
    }
}

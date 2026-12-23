using System.Linq;
using System.Text.RegularExpressions;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// The text of a move between a player's own slots (<see cref="AuditActions.InventoryShuffle"/>): "hotbar 3 -> offhand".
/// When two items traded places both sides name both slots, and the row's stacks are in the order of the right side:
/// "offhand, hotbar 3 -> hotbar 3, offhand".
/// </summary>
internal static class MoveText
{
    public const string Offhand = "offhand";
    private const string Arrow = " -> ";

    /// <summary>Rows recorded before the offhand had its name call it by its place in the hotbar inventory.</summary>
    private static readonly Regex OldOffhand = new(@"\bhotbar 12\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string SlotName(IInventory inv, int slot) =>
        slot >= 0 && slot < inv.Count && inv[slot] is ItemSlotOffhand ? Offhand : $"{inv.ClassName} {slot + 1}";

    public static string Target(string from, string to) => from + Arrow + to;

    public static string Readable(string text) => OldOffhand.Replace(text, Offhand);

    /// <summary>
    /// For two items that traded places: where each of the row's two stacks came from and went, in their order. Null for
    /// any other move. Rows recorded before the left side was put in the stacks' order are read right too.
    /// </summary>
    public static (string From, string To)[]? Swap(string? target, int stacks)
    {
        if (stacks != 2 || target?.Split(Arrow) is not { Length: 2 } sides) return null;
        var from = sides[0].Split(", ");
        var to = sides[1].Split(", ");
        if (from.Length != 2 || to.Length != 2 || to[0] == to[1] || !to.All(from.Contains)) return null;
        return new[] { (to[1], to[0]), (to[0], to[1]) };
    }
}

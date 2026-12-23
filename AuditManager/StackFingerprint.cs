using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;

namespace AuditManager;

/// <summary>
/// What makes a stored stack "the same item" for Follow, without ever changing the stack: a 64-bit hash of its class,
/// code and attributes, leaving out what changes while the item sits or is used (temperature, perish state, durability,
/// what is inside a backpack). Two stacks with the same fingerprint can't be told apart; a renamed or written item
/// usually has one of its own. Computed from the stored bytes, without the world, on the writer thread.
/// </summary>
public static class StackFingerprint
{
    /// <summary>Attributes left out at any depth: they change on their own or with use.</summary>
    public static readonly HashSet<string> IgnoredKeys = new(StringComparer.Ordinal)
    {
        "durability",
        // Clothes wear down while worn, also on one of Dead's corpses
        "condition",
        // Things that are inside the item, not the item: they come and go without it changing identity. A backpack's
        // items; what a bucket, crock, pot or mold holds, the meal in it, how much is left and whether it is sealed.
        "backpack", "contents", "recipeCode", "quantityServings", "sealed",
        // What is strapped onto a bag with Immersive Modular Backpacks (an empty list once the bag has been set down)
        "placed_addons",
        // CarryOn's copy of a block's data while it sits on a boat or cart: bookkeeping, not the block
        "carryonbackup",
        // Thievery's mark on a lockpick while it is used. It is taken off again right after, so stored stacks hardly ever
        // have it: not worth a new Version, which goes through every stored stack
        CaptureThievery.SessionKey,

        // What mods write on an item while it is handled, and take off or change again as it goes from holder to holder.
        // Immersive Modular Backpacks: hides a worn bag while it is in the hand
        "immersiveBackpacksHideAttachmentWhileSelected",
        // AllTheStats: who touched a hot ingot last
        "ATS:HotItemLastTouchedUID",
        // Dropped when the item is placed as a block, and given back when it is picked up
        "quality", "chiselPickupFacing", "slabPlaceMode", "collected",
        // Worked out from a chiseled block's shape, or how it (or a work item) is turned
        "sideSolid", "sideAlmostSolid", "emitSideAo", "groundSnowCuboids", "rotation",
        // How a tool is set, and what it remembers of the last use (Chisel Tools keeps its undo and copied block on the tool)
        "materialId", "lastToolMode", "loggingmodAxeMode", "sawmode", "undopositionX", "undopositionY", "undopositionZ", "undovoxels", "undomats",
        "copiedblockvoxels", "copiedmateriallist", "copiedblockcodes", "copiedblockname", "materialpasteok",
        // A fishing pole's line, and how long a can has watered or meat has smoked
        "fishing", "fishingBait", "ropeHeldByEntityId", "bobberEntityId", "clothId", "wateringSeconds", "smokingTime",
        // Written Word sheets and books wear
        "wear", "wearseed", "lossfront", "lossback", "pagewear",
        // How much of a pie is left and how its top was cut, what an Eternal Stew bowl or a crucible holds
        "bakeable", "pieSize", "topCrustType", "esServingPayload", "esVisualDescriptor", "esWarmBonusC", "units", "output", "fstats:poured",
        // Itemizer's lock against renaming, StoneQuarry's workaround for stacking
        "itemizerLocked", "itemizerLockedBy", "itemstackequalhack",
    };

    /// <summary>
    /// More attributes to leave out, from the server's config (<see cref="AuditConfig.TrailIgnoredAttributes"/>): for
    /// mods not known here. Set once, before the database is opened.
    /// </summary>
    internal static IReadOnlySet<string> ExtraIgnoredKeys { get; private set; } = new HashSet<string>();

    internal static void SetExtraIgnoredKeys(IEnumerable<string>? keys) => ExtraIgnoredKeys = new HashSet<string>(
        (keys ?? Array.Empty<string>()).Select(k => k?.Trim() ?? "").Where(k => k.Length > 0 && !k.Contains(KeySeparator) && !IgnoredKeys.Contains(k)), StringComparer.Ordinal);

    private const char KeySeparator = '|';

    /// <summary>What the game itself leaves out when it compares stacks. Mods add to its list.</summary>
    private static readonly HashSet<string> VanillaKeys = new(StringComparer.Ordinal) { "temperature", "toolMode", "renderVariant", "transitionstate" };

    /// <summary>
    /// The keys left out on this server on top of <see cref="IgnoredKeys"/>: the config's, and those other mods have the
    /// game ignore (who forged an item and how good it is). Another set of mods means other fingerprints, so they are part
    /// of the <see cref="Signature"/>.
    /// </summary>
    internal static IEnumerable<string> RuntimeKeys => ExtraIgnoredKeys.Concat((GlobalConstants.IgnoredStackAttributes ?? Array.Empty<string>())
        .Where(k => !string.IsNullOrEmpty(k) && !k.Contains(KeySeparator) && !VanillaKeys.Contains(k) && !IgnoredKeys.Contains(k))).Distinct();

    /// <summary>
    /// Raised whenever <see cref="IgnoredKeys"/> changes: stored fingerprints of stacks with the newly ignored keys
    /// (<see cref="VersionKeys"/>) are then worked out again in the background (see AuditDbWriter.BackfillFollow).
    /// </summary>
    public const int Version = 6;
    /// <summary>The keys ignored since version 1, which stored stacks are searched for.</summary>
    public static readonly string[] VersionKeys = IgnoredKeys.Except(new[] { "durability", "backpack", CaptureThievery.SessionKey }).ToArray();

    /// <summary>What the stored fingerprints were made with: the version, and the <see cref="RuntimeKeys"/>.</summary>
    internal static string Signature => SignatureOf(Version, RuntimeKeys);

    internal static string SignatureOf(int version, IEnumerable<string> extraKeys) =>
        string.Join(KeySeparator, extraKeys.OrderBy(k => k, StringComparer.Ordinal).Prepend(version.ToString()));

    internal static (int Version, string[] ExtraKeys) ReadSignature(string? signature)
    {
        var parts = (signature ?? "").Split(KeySeparator);
        int.TryParse(parts[0], out int version);
        return (version, parts.Skip(1).ToArray());
    }

    private const int MaxDepth = 16;
    private const int MinStackBytes = 12;
    private const ulong FnvOffset = 14695981039346656037UL, FnvPrime = 1099511628211UL;

    /// <summary>
    /// The fingerprint of stored stack bytes and code, or null when the bytes can't be read. A stack stored without
    /// bytes (imported by code only) counts as one without attributes, so it still matches the same item logged in full.
    /// </summary>
    public static long? FromBytes(byte[]? bytes, int itemClass, string code)
    {
        if (bytes == null || bytes.Length == 0) return OfCodeOnly(itemClass, code);
        // Shorter than a stack's class, id and size: not a stack (and no exception thrown to find that out)
        if (bytes.Length < MinStackBytes) return null;
        try
        {
            var stack = new ItemStack(bytes);
            return Of(itemClass, code, stack.Attributes);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The fingerprint of a class, code and attribute tree.</summary>
    public static long Of(int itemClass, string code, ITreeAttribute? attributes)
    {
        ulong h = FnvOffset;
        h = Mix(h, (byte)itemClass);
        h = Mix(h, code);
        if (attributes != null) h = MixAttr(h, attributes, 0);
        // Never 0, so a stored 0 can't be mistaken for a fingerprint
        long fp = unchecked((long)h);
        return fp == 0 ? 1 : fp;
    }

    /// <summary>The fingerprint of a stack known only by its code: the same as that item with no attributes.</summary>
    public static long OfCodeOnly(int itemClass, string code) => Of(itemClass, code, new TreeAttribute());

    /// <summary>
    /// The stack's durability attribute: null when it has none (a fresh tool has none until first used). False when
    /// it can't be known: no bytes were stored, or they can't be read.
    /// </summary>
    public static bool TryReadDurability(byte[]? bytes, out int? durability)
    {
        durability = null;
        if (bytes == null || bytes.Length < MinStackBytes) return false;
        try
        {
            var stack = new ItemStack(bytes);
            if (stack.Attributes?.HasAttribute("durability") == true) durability = stack.Attributes.GetInt("durability");
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool Ignored(string key) =>
        IgnoredKeys.Contains(key) || ExtraIgnoredKeys.Contains(key) || Array.IndexOf(GlobalConstants.IgnoredStackAttributes, key) >= 0;

    private static ulong MixAttr(ulong h, IAttribute attr, int depth)
    {
        if (depth > MaxDepth) return h;
        switch (attr)
        {
            case ITreeAttribute tree:
                h = Mix(h, (byte)'{');
                // Sorted, so the order attributes were set in doesn't matter
                foreach (var kv in tree.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (kv.Value == null || Ignored(kv.Key)) continue;
                    h = Mix(h, kv.Key);
                    h = MixAttr(h, kv.Value, depth + 1);
                }
                return Mix(h, (byte)'}');
            case TreeArrayAttribute { value: { } trees }:
                h = Mix(h, (byte)'[');
                foreach (var t in trees)
                {
                    if (t != null) h = MixAttr(h, t, depth + 1);
                }
                return Mix(h, (byte)']');
            case ItemstackAttribute itemstack:
                // A stack inside this one (a bucket's liquid, a meal) counts by what it is, not how much is left
                h = Mix(h, (byte)'<');
                if (itemstack.value is { } nested)
                {
                    h = Mix(h, (byte)nested.Class);
                    h = Mix(h, nested.Collectible?.Code?.ToString() ?? ("#" + nested.Id));
                }
                return Mix(h, (byte)'>');
            default:
                h = Mix(h, (byte)attr.GetAttributeId());
                using (var ms = new MemoryStream())
                {
                    using var w = new BinaryWriter(ms);
                    attr.ToBytes(w);
                    w.Flush();
                    foreach (byte b in ms.GetBuffer().AsSpan(0, (int)ms.Length)) h = Mix(h, b);
                }
                return h;
        }
    }

    private static ulong Mix(ulong h, byte b) => unchecked((h ^ b) * FnvPrime);

    private static ulong Mix(ulong h, string s)
    {
        foreach (byte b in Encoding.UTF8.GetBytes(s)) h = Mix(h, b);
        return Mix(h, 0);
    }
}

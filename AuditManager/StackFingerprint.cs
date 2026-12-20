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
    };

    /// <summary>
    /// Raised whenever <see cref="IgnoredKeys"/> changes: stored fingerprints of stacks with the newly ignored keys
    /// (<see cref="VersionKeys"/>) are then worked out again in the background (see AuditDbWriter.BackfillFollow).
    /// </summary>
    public const int Version = 5;
    /// <summary>The keys ignored since version 1, which stored stacks are searched for.</summary>
    public static readonly string[] VersionKeys = { "contents", "recipeCode", "quantityServings", "sealed", "carryonbackup", "condition", "placed_addons" };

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
        IgnoredKeys.Contains(key) || Array.IndexOf(GlobalConstants.IgnoredStackAttributes, key) >= 0;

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

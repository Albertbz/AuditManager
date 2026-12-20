using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace AuditManager;

/// <summary>
/// The text the browser's text filter finds a stack by, beyond its code: the name it shows when that isn't the
/// collectible's plain name (renamed with Itemizer or similar, a titled book or parchment), and the short strings in its
/// attributes (a book's "title", a mod's custom name attribute, a label). Markup (VTML colours, icons) is stripped, so
/// "&lt;font color=red&gt;Excalibur&lt;/font&gt;" is found by "excalibur". Null when there is nothing beyond the code.
/// Stacks stored inside this one (backpack contents) are their own items and are left out.
/// </summary>
public static class StackNames
{
    public const int MaxLength = 500;
    /// <summary>Longer strings are page text or data, not names.</summary>
    private const int MaxValueLength = 200;
    private const int MaxDepth = 8;
    private static readonly Regex Markup = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    /// <summary>From a live stack: its shown name when renamed, and its attribute strings.</summary>
    public static string? Of(ItemStack? stack)
    {
        if (stack == null) return null;
        var parts = new List<string>();
        if (stack.Collectible != null)
        {
            try
            {
                string name = stack.GetName();
                string plain = new ItemStack(stack.Collectible).GetName();
                if (!string.Equals(name, plain, StringComparison.Ordinal)) Add(parts, name);
            }
            catch (Exception) { /* a collectible whose name needs more than the stack */ }
        }
        AddStrings(parts, stack.Attributes, 0);
        return Join(parts);
    }

    /// <summary>From stored stack bytes, without the world: the attribute strings only.</summary>
    public static string? FromBytes(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            var stack = new ItemStack(bytes);
            var parts = new List<string>();
            AddStrings(parts, stack.Attributes, 0);
            return Join(parts);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Markup and entities removed, runs of whitespace made one space.</summary>
    public static string Plain(string text)
    {
        string s = Markup.Replace(text, " ");
        s = WebUtility.HtmlDecode(s);
        return Spaces.Replace(s, " ").Trim();
    }

    private static void AddStrings(List<string> parts, IAttribute? attr, int depth)
    {
        if (attr == null || depth > MaxDepth) return;
        switch (attr)
        {
            case ITreeAttribute tree:
                foreach (var kv in tree) AddStrings(parts, kv.Value, depth + 1);
                break;
            case TreeArrayAttribute { value: { } trees }:
                foreach (var t in trees) AddStrings(parts, t, depth + 1);
                break;
            case StringAttribute { value: { } s }:
                if (s.Length <= MaxValueLength) Add(parts, s);
                break;
            case StringArrayAttribute { value: { } arr }:
                foreach (string s in arr)
                {
                    if (s != null && s.Length <= MaxValueLength) Add(parts, s);
                }
                break;
        }
    }

    private static void Add(List<string> parts, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        string s = Plain(text);
        if (s.Length == 0) return;
        foreach (string p in parts)
        {
            if (string.Equals(p, s, StringComparison.OrdinalIgnoreCase)) return;
        }
        parts.Add(s);
    }

    /// <summary>One part per line, so a search never matches across two of them.</summary>
    private static string? Join(List<string> parts)
    {
        if (parts.Count == 0) return null;
        string joined = string.Join("\n", parts);
        return joined.Length <= MaxLength ? joined : joined.Substring(0, MaxLength);
    }
}

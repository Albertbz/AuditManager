using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace AuditManager;

/// <summary>
/// Helpers for the item stacks stored inside another stack's attributes (backpack contents and similar),
/// and a JSON view of attributes that does not break on them. Vanilla's ToJsonToken writes invalid JSON
/// for unresolved or empty nested stacks.
/// </summary>
internal static class StackAttributes
{
    private const int MaxDepth = 16;

    /// <summary>Resolves the block/item of every stack nested in the attributes (they come out of bytes unresolved).</summary>
    public static void ResolveNested(ItemStack? stack, IWorldAccessor world, int depth = 0)
    {
        if (stack?.Attributes == null || depth > MaxDepth) return;
        foreach (var nested in Walk(stack.Attributes, "", depth))
        {
            if (nested.Stack.Collectible == null) nested.Stack.ResolveBlockOrItem(world);
            ResolveNested(nested.Stack, world, depth + 1);
        }
    }

    /// <summary>The stacks directly inside this stack's attributes (not the ones inside those), with their paths.</summary>
    public static List<(string Path, ItemStack Stack)> Contents(ItemStack? stack)
    {
        var list = new List<(string, ItemStack)>();
        if (stack?.Attributes == null) return list;
        foreach (var nested in Walk(stack.Attributes, "", 0)) list.Add((nested.Path, nested.Stack));
        return list;
    }

    /// <summary>The stacks directly inside an attribute tree (e.g. a block entity's inventory), with their paths.</summary>
    public static List<(string Path, ItemStack Stack)> Contents(ITreeAttribute? tree)
    {
        var list = new List<(string, ItemStack)>();
        if (tree == null) return list;
        foreach (var nested in Walk(tree, "", 0)) list.Add((nested.Path, nested.Stack));
        return list;
    }

    /// <summary>The nested stack at a path returned by <see cref="Contents"/>, or null.</summary>
    public static ItemStack? AtPath(ItemStack? stack, string path)
    {
        if (stack?.Attributes == null || string.IsNullOrEmpty(path)) return null;
        foreach (var nested in Walk(stack.Attributes, "", 0))
        {
            if (nested.Path == path) return nested.Stack;
        }
        return null;
    }

    private static IEnumerable<(string Path, ItemStack Stack)> Walk(IAttribute attr, string path, int depth)
    {
        if (depth > MaxDepth) yield break;
        switch (attr)
        {
            case ItemstackAttribute { value: { } nested }:
                yield return (path, nested);
                break;
            case ITreeAttribute tree:
                foreach (var kv in tree)
                {
                    if (kv.Value == null) continue;
                    foreach (var r in Walk(kv.Value, path.Length == 0 ? kv.Key : path + "/" + kv.Key, depth + 1)) yield return r;
                }
                break;
            case TreeArrayAttribute { value: { } array }:
                for (int i = 0; i < array.Length; i++)
                {
                    if (array[i] == null) continue;
                    foreach (var r in Walk(array[i], path + "/" + i, depth + 1)) yield return r;
                }
                break;
        }
    }

    /// <summary>The attributes as JSON. Nested stacks show as type, code, quantity and their own attributes.</summary>
    public static JToken ToJson(IAttribute? attr, int depth = 0)
    {
        if (attr == null) return JValue.CreateNull();
        if (depth > MaxDepth) return new JValue("...");
        switch (attr)
        {
            case ITreeAttribute tree:
            {
                var obj = new JObject();
                foreach (var kv in tree) obj[kv.Key] = ToJson(kv.Value, depth + 1);
                return obj;
            }
            case ItemstackAttribute stackAttr:
            {
                var s = stackAttr.value;
                if (s == null) return JValue.CreateNull();
                var obj = new JObject
                {
                    ["type"] = s.Class.ToString().ToLowerInvariant(),
                    ["code"] = s.Collectible?.Code?.ToShortString() ?? ("#" + s.Id),
                    ["quantity"] = s.StackSize,
                };
                if (s.Attributes != null && s.Attributes.Count > 0) obj["attributes"] = ToJson(s.Attributes, depth + 1);
                return obj;
            }
            case TreeArrayAttribute { value: { } trees }:
            {
                var arr = new JArray();
                foreach (var t in trees) arr.Add(ToJson(t, depth + 1));
                return arr;
            }
        }

        object? value;
        try { value = attr.GetValue(); }
        catch (Exception) { return new JValue(attr.ToString()); }
        return Value(value);
    }

    private static JToken Value(object? value)
    {
        switch (value)
        {
            case null: return JValue.CreateNull();
            case string or bool or int or long or float or double or byte: return new JValue(value);
            case byte[] bytes: return new JValue(bytes.Length <= 64 ? Convert.ToBase64String(bytes) : $"<{bytes.Length} bytes>");
            case IEnumerable list:
            {
                var arr = new JArray();
                foreach (var v in list) arr.Add(Value(v));
                return arr;
            }
            default: return new JValue(value.ToString());
        }
    }
}

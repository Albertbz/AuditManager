using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace AuditManager;

/// <summary>
/// Every distinct stack code stored, shared by the writer (which adds each code it stores) and the readers (the item
/// filter and the item picker's list of logged codes). Also keeps the codes in the order they were added: that list
/// only grows, so a client that has the first n codes is sent just the ones after them.
/// </summary>
internal sealed class StackCodeSet
{
    private readonly ConcurrentDictionary<string, byte> set = new(StringComparer.Ordinal);
    private readonly List<string> order = new();

    public int Count
    {
        get { lock (order) return order.Count; }
    }

    /// <summary>Adds a code. A code already there costs one lock-free lookup, which is what the writer nearly always hits.</summary>
    public void Add(string code)
    {
        if (!set.TryAdd(code, 0)) return;
        lock (order) order.Add(code);
    }

    public bool Contains(string code) => set.ContainsKey(code);

    /// <summary>The codes, in no particular order. Enumerating the dictionary itself takes no locks, unlike its Keys.</summary>
    public IEnumerable<string> All()
    {
        foreach (var pair in set) yield return pair.Key;
    }

    /// <summary>The codes added from index <paramref name="from"/> on, in the order they were added.</summary>
    public List<string> From(int from)
    {
        lock (order)
        {
            from = Math.Clamp(from, 0, order.Count);
            return order.GetRange(from, order.Count - from);
        }
    }
}

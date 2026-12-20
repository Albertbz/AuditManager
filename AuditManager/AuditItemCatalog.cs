using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Util;

namespace AuditManager;

/// <summary>
/// Every block and item variant in the game, indexed by name and code for the item picker, and which of them appear in
/// the audit log. Built once per game session, a slice per frame, so opening the picker never stalls the game; the
/// collectibles don't change while playing. A search is one pass over plain strings, ranked the way the creative
/// inventory ranks, and returns only the best few hundred: the picker never lays out a slot per match.
/// </summary>
public sealed class AuditItemCatalog
{
    /// <summary>Collectibles indexed per frame while building.</summary>
    private const int SliceSize = 1000;
    /// <summary>The logged codes are asked for again at most this often.</summary>
    private const long LoggedRefreshMs = 60_000;

    private readonly ICoreClientAPI capi;
    private readonly Action<int> requestLogged;

    private readonly List<CollectibleObject> collectibles = new();
    private readonly List<string> codes = new();
    /// <summary>Lowercase, search friendly names, as the creative inventory's search cache has them.</summary>
    private readonly List<string> names = new();
    private readonly List<bool> logged = new();
    private readonly Dictionary<string, int> indexByCode = new(StringComparer.Ordinal);

    // The logged codes, in the order of the server's list (so the next request asks only for the ones after them)
    private readonly List<string> loggedCodes = new();
    private readonly HashSet<string> loggedSet = new(StringComparer.Ordinal);
    private long lastLoggedRequestMs = long.MinValue;

    private List<CollectibleObject>? source;
    private int next;
    private long buildListener;

    /// <summary>Raised when more items were indexed, or the logged codes changed.</summary>
    public event Action? Changed;

    public AuditItemCatalog(ICoreClientAPI capi, Action<int> requestLogged)
    {
        this.capi = capi;
        this.requestLogged = requestLogged;
    }

    public bool IsBuilt => source != null && next >= source.Count;
    public float Progress => source == null || source.Count == 0 ? 0 : (float)next / source.Count;
    public int Count => codes.Count;
    /// <summary>True once the server has answered with the logged codes.</summary>
    public bool HasLoggedCodes { get; private set; }

    public string CodeAt(int index) => codes[index];
    public bool IsLogged(int index) => logged[index];

    /// <summary>A fresh stack of the item at <paramref name="index"/>, for showing it.</summary>
    public ItemStack StackAt(int index) => new(collectibles[index]);

    /// <summary>The stack for a code, or null when no block or item has it (e.g. from a removed mod).</summary>
    public ItemStack? StackOf(string code)
    {
        if (indexByCode.TryGetValue(code, out int i)) return StackAt(i);
        try
        {
            var loc = new AssetLocation(code);
            if (capi.World.GetBlock(loc) is { Id: > 0 } block) return new ItemStack(block);
            if (capi.World.GetItem(loc) is { Id: > 0 } item) return new ItemStack(item);
        }
        catch { /* not a code */ }
        return null;
    }

    /// <summary>Starts indexing, if it hasn't yet, and asks the server for the logged codes it doesn't have (at most once a minute).</summary>
    public void Prepare()
    {
        if (source == null)
        {
            source = capi.World.Collectibles;
            buildListener = capi.Event.RegisterGameTickListener(_ => BuildSlice(), 0);
        }
        long now = Environment.TickCount64;
        if (lastLoggedRequestMs == long.MinValue || now - lastLoggedRequestMs >= LoggedRefreshMs)
        {
            lastLoggedRequestMs = now;
            requestLogged(loggedCodes.Count);
        }
    }

    private void BuildSlice()
    {
        if (source == null) return;
        int end = Math.Min(source.Count, next + SliceSize);
        for (; next < end; next++)
        {
            var c = source[next];
            if (c?.Code == null || c.Id <= 0 || c.IsMissing) continue;
            string code = c.Code.ToString();
            if (indexByCode.ContainsKey(code)) continue;
            string name;
            try { name = new ItemStack(c).GetName() ?? code; }
            catch { name = code; }
            indexByCode[code] = codes.Count;
            collectibles.Add(c);
            codes.Add(code);
            names.Add(name.ToSearchFriendly().ToLowerInvariant());
            logged.Add(loggedSet.Contains(code));
        }
        if (next >= source.Count)
        {
            capi.Event.UnregisterGameTickListener(buildListener);
            buildListener = 0;
        }
        Changed?.Invoke();
    }

    /// <summary>The server's answer: its logged codes from index <paramref name="from"/> on.</summary>
    public void AddLoggedCodes(int from, List<string>? newCodes)
    {
        HasLoggedCodes = true;
        if (from != loggedCodes.Count)
        {
            // The server's list was rebuilt (a restart): start over from what it sent, if it sent all of it
            loggedCodes.Clear();
            loggedSet.Clear();
            for (int i = 0; i < logged.Count; i++) logged[i] = false;
            if (from != 0)
            {
                requestLogged(0);
                return;
            }
        }
        if (newCodes == null || newCodes.Count == 0)
        {
            Changed?.Invoke();
            return;
        }
        foreach (string code in newCodes)
        {
            loggedCodes.Add(code);
            if (!loggedSet.Add(code)) continue;
            if (indexByCode.TryGetValue(code, out int i)) logged[i] = true;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// The best matches for <paramref name="text"/>, at most <paramref name="max"/>, and how many there are in all.
    /// Ranked like the creative inventory: the whole name, a whole word of it, the start of a word, then anywhere in
    /// the name, then the code. Logged items come first within each rank. An empty search lists everything, logged first.
    /// </summary>
    public (List<int> Indices, int Total) Search(string text, bool loggedOnly, int max)
    {
        string search = (text ?? "").Trim().ToSearchFriendly().ToLowerInvariant();
        // Rank * 2 + (not logged), so one sort key orders by rank and then logged first; the index keeps it stable
        var matches = new List<(int Key, int Index)>();
        for (int i = 0; i < codes.Count; i++)
        {
            if (loggedOnly && !logged[i]) continue;
            int rank = search.Length == 0 ? 0 : Rank(names[i], codes[i], search);
            if (rank < 0) continue;
            matches.Add((rank * 2 + (logged[i] ? 0 : 1), i));
        }
        matches.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Index.CompareTo(b.Index));
        var result = new List<int>(Math.Min(max, matches.Count));
        for (int i = 0; i < matches.Count && i < max; i++) result.Add(matches[i].Index);
        return (result, matches.Count);
    }

    /// <summary>The index of every match for <paramref name="text"/>, unranked (for "Select all").</summary>
    public IEnumerable<int> AllMatches(string text, bool loggedOnly)
    {
        string search = (text ?? "").Trim().ToSearchFriendly().ToLowerInvariant();
        for (int i = 0; i < codes.Count; i++)
        {
            if (loggedOnly && !logged[i]) continue;
            if (search.Length == 0 || Rank(names[i], codes[i], search) >= 0) yield return i;
        }
    }

    /// <summary>The creative inventory's weights, as whole numbers: lower is better, -1 is no match.</summary>
    private static int Rank(string name, string code, string search)
    {
        int at = name.IndexOf(search, StringComparison.Ordinal);
        if (at == 0 && name.Length == search.Length) return 0;
        if (at == 0 && name[search.Length] == ' ') return 1;
        if (at > 0 && name[at - 1] == ' ' && at + search.Length == name.Length) return 2;
        if (at > 0 && name[at - 1] == ' ') return 3;
        if (at == 0) return 4;
        if (at > 0) return 5;
        // The code, with or without its domain: "ingot-gold" or "game:ingot-gold"
        int colon = code.IndexOf(':');
        if (code.StartsWith(search, StringComparison.OrdinalIgnoreCase)
            || code.AsSpan(colon + 1).StartsWith(search, StringComparison.OrdinalIgnoreCase)) return 6;
        if (code.Contains(search, StringComparison.OrdinalIgnoreCase)) return 7;
        return -1;
    }

    public void Dispose()
    {
        if (buildListener != 0) capi.Event.UnregisterGameTickListener(buildListener);
        buildListener = 0;
    }
}

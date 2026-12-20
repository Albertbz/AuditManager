using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace AuditManager;

/// <summary>
/// One audit entry. Build it with <see cref="Create"/> and the fluent methods, then pass it to
/// <see cref="IAuditLog.Record"/>:
/// <code>
/// audit.Record(AuditRecord.Create("mymod:trade").By(player).At(pos).Stack(AuditStackRole.Sold, stack).WithText("sold to npc"));
/// </code>
/// Stacks are serialized when they are added, so call <see cref="Stack"/> on the thread that owns the stack
/// (normally the server main thread).
/// </summary>
public sealed class AuditRecord
{
    public const int MaxTextLength = 2000;
    public const int MaxTargetLength = 200;
    public const int MaxDataEntries = 32;
    public const int MaxDataValueLength = 500;
    public const int MaxStacks = 128;
    public const int MaxExtraBytes = 256 * 1024;

    public long TimestampMs { get; set; }
    public string Action { get; set; } = "";
    public string? ActorUid { get; set; }
    public string? ActorName { get; set; }
    public bool HasPosition { get; set; }
    public int Dimension { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Z { get; set; }
    /// <summary>What was acted upon: a block/entity code, an inventory id, a player name...</summary>
    public string? Target { get; set; }
    public int Quantity { get; set; }
    public string? Text { get; set; }
    public Dictionary<string, string>? Data { get; set; }
    public List<AuditStackData> Stacks { get; } = new();
    /// <summary>
    /// Opaque binary data kept on the server only (not sent to the browser), e.g. a broken block's block entity
    /// tree, for later restore/rollback features. Capped at <see cref="MaxExtraBytes"/>.
    /// </summary>
    public byte[]? Extra { get; set; }

    public static AuditRecord Create(string action) => new()
    {
        Action = action,
        TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    public AuditRecord By(IPlayer? player)
    {
        if (player == null) return this;
        ActorUid = player.PlayerUID;
        ActorName = player.PlayerName;
        return this;
    }

    public AuditRecord By(string? uid, string? name)
    {
        ActorUid = uid;
        ActorName = name;
        return this;
    }

    public AuditRecord At(BlockPos? pos)
    {
        if (pos == null) return this;
        HasPosition = true;
        X = pos.X; Y = pos.Y; Z = pos.Z; Dimension = pos.dimension;
        return this;
    }

    public AuditRecord At(EntityPos? pos)
    {
        if (pos == null) return this;
        HasPosition = true;
        X = (int)Math.Floor(pos.X); Y = (int)Math.Floor(pos.Y); Z = (int)Math.Floor(pos.Z); Dimension = pos.Dimension;
        return this;
    }

    public AuditRecord At(Entity? entity) => entity == null ? this : At(entity.Pos);

    public AuditRecord At(int x, int y, int z, int dimension = 0)
    {
        HasPosition = true;
        X = x; Y = y; Z = z; Dimension = dimension;
        return this;
    }

    public AuditRecord WithTarget(string? target)
    {
        Target = Truncate(target, MaxTargetLength);
        return this;
    }

    public AuditRecord Qty(int quantity)
    {
        Quantity = quantity;
        return this;
    }

    public AuditRecord WithText(string? text)
    {
        Text = Truncate(text, MaxTextLength);
        return this;
    }

    public AuditRecord WithData(string key, object? value)
    {
        Data ??= new Dictionary<string, string>();
        if (Data.Count >= MaxDataEntries && !Data.ContainsKey(key)) return this;
        Data[Truncate(key, 64)!] = Truncate(value?.ToString() ?? "", MaxDataValueLength)!;
        return this;
    }

    /// <summary>Adds a serialized copy of the stack. Null and empty stacks are ignored.</summary>
    public AuditRecord Stack(AuditStackRole role, ItemStack? stack, int? quantity = null)
    {
        if (stack == null || (quantity ?? stack.StackSize) <= 0) return this;
        if (Stacks.Count >= MaxStacks) return this;
        var data = AuditStackData.From(stack, role, quantity);
        if (data != null) Stacks.Add(data);
        return this;
    }

    public AuditRecord Stack(AuditStackData? data)
    {
        if (data != null && Stacks.Count < MaxStacks) Stacks.Add(data);
        return this;
    }

    public AuditRecord WithExtra(byte[]? bytes)
    {
        Extra = bytes != null && bytes.Length <= MaxExtraBytes ? bytes : null;
        return this;
    }

    /// <summary>Adds every non-empty slot of the inventory as a <see cref="AuditStackRole.Contents"/> stack.</summary>
    public AuditRecord Contents(IInventory? inventory)
    {
        if (inventory == null) return this;
        foreach (ItemSlot slot in inventory)
        {
            if (slot?.Itemstack != null) Stack(AuditStackRole.Contents, slot.Itemstack);
        }
        return this;
    }

    internal static string? Truncate(string? s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max);
}

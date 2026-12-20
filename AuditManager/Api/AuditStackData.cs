using System;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// A serialized item stack. <see cref="Bytes"/> is the exact <see cref="ItemStack.ToBytes()"/> output, so every
/// attribute survives. <see cref="Code"/> is kept as well because numeric ids are only valid for one world and mod set.
/// </summary>
public sealed class AuditStackData
{
    public AuditStackRole Role { get; set; }
    public EnumItemClass Class { get; set; }
    public string Code { get; set; } = "";
    public int Quantity { get; set; }
    public byte[] Bytes { get; set; } = Array.Empty<byte>();
    /// <summary>
    /// What the browser's text filter finds this stack by besides its code: a custom name, a book title...
    /// (see <see cref="StackNames"/>). Filled by <see cref="From"/>; stored on the server only.
    /// </summary>
    public string? SearchText { get; set; }

    /// <summary>Serializes a copy of the stack right now, so later changes to it don't affect the record.</summary>
    public static AuditStackData? From(ItemStack? stack, AuditStackRole role, int? quantityOverride = null)
    {
        if (stack == null) return null;
        ItemStack copy = stack;
        if (quantityOverride is int q && q != stack.StackSize)
        {
            copy = stack.Clone();
            copy.StackSize = q;
        }

        return new AuditStackData
        {
            Role = role,
            Class = stack.Class,
            Code = stack.Collectible?.Code?.ToString() ?? "",
            Quantity = copy.StackSize,
            Bytes = copy.ToBytes(),
            SearchText = StackNames.Of(stack),
        };
    }

    /// <summary>
    /// Rebuilds the stack for this world. The id is re-resolved from the code first, so stacks logged before a mod
    /// set change still come back as the right collectible. Returns null when the collectible no longer exists.
    /// </summary>
    public ItemStack? Restore(IWorldAccessor world)
    {
        if (Bytes.Length == 0) return null;
        ItemStack stack;
        try
        {
            stack = new ItemStack(Bytes);
        }
        catch (Exception)
        {
            return null;
        }

        if (Code.Length > 0)
        {
            var loc = new AssetLocation(Code);
            CollectibleObject? byCode = Class == EnumItemClass.Block ? world.GetBlock(loc) : world.GetItem(loc);
            if (byCode != null && byCode.Id != 0) stack.Id = byCode.Id;
        }

        if (!stack.ResolveBlockOrItem(world)) return null;
        // Stacks stored inside this one (backpack contents...) come out of the bytes unresolved
        StackAttributes.ResolveNested(stack, world);
        return stack;
    }
}

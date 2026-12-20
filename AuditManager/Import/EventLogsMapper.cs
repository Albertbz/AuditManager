using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;
using static AuditManager.Import.EventLogsFormat;

namespace AuditManager.Import;

/// <summary>
/// Turns decoded <see cref="SourceEvent"/>s into AuditManager records shaped like the ones the live capture writes,
/// so the browser shows them the same way (icons, +/- signs, containers). Thread-safe after construction: it only
/// reads the code lookups it was given.
/// </summary>
public sealed class EventLogsMapper
{
    private readonly IReadOnlyDictionary<string, Block> blocks;
    private readonly IReadOnlyDictionary<string, Item> items;
    private readonly IWorldAccessor? world;
    private readonly IReadOnlyDictionary<string, string> playerNames;

    public EventLogsMapper(IReadOnlyDictionary<string, Block> blocks, IReadOnlyDictionary<string, Item> items,
        IWorldAccessor? world, IReadOnlyDictionary<string, string> playerNames)
    {
        this.blocks = blocks;
        this.items = items;
        this.world = world;
        this.playerNames = playerNames;
    }

    /// <summary>One source event becomes one record, or two for a container event that both took and put items.</summary>
    public IEnumerable<AuditRecord> Map(SourceEvent e)
    {
        switch (e.Type)
        {
            case TypeBlock: yield return Block(e); break;
            case TypeEntity: yield return Entity(e); break;
            case TypeItem: yield return ItemEvent(e); break;
            case TypeContainer:
                // Ground storage is the ground, like the live capture records it
                bool ground = !e.IsEntityContainer && AuditActions.IsOnGround(e.Code);
                if (e.Taken.Count > 0) yield return Container(e, ground ? AuditActions.GroundTake : AuditActions.InventoryTake, AuditStackRole.Taken, e.Taken);
                if (e.Put.Count > 0) yield return Container(e, ground ? AuditActions.GroundPut : AuditActions.InventoryPut, AuditStackRole.Put, e.Put);
                break;
        }
    }

    private AuditRecord Start(SourceEvent e, string action)
    {
        playerNames.TryGetValue(e.PlayerUid, out string? name);
        var r = AuditRecord.Create(action).By(e.PlayerUid, name ?? e.PlayerUid).At(e.X, e.Y, e.Z);
        // The "imported" tag (file#event id) is worked out from the entry's id when read, see AuditDatabase.ImportRange
        r.TimestampMs = e.TimestampMs;
        return r;
    }

    private AuditRecord Block(SourceEvent e)
    {
        bool placed = e.Flag == 1;
        var r = Start(e, placed ? AuditActions.BlockPlace : AuditActions.BlockBreak).WithTarget(e.Code).Qty(1);
        var role = placed ? AuditStackRole.Placed : AuditStackRole.Broken;
        if (blocks.TryGetValue(e.Code, out var block)) r.Stack(role, new ItemStack(block));
        else r.Stack(Unknown(e.Code, 1, role, EnumItemClass.Block));
        if (e.Related is { } rel) r.WithData("related", $"{rel.X}, {rel.Y}, {rel.Z}");

        if (!placed && e.BlockEntityTree is { Length: > 0 } tree)
        {
            r.WithExtra(tree);
            // A broken container: list what was in it, like the live capture does
            try
            {
                var attrs = TreeAttribute.CreateFromBytes(tree);
                if (attrs["inventory"] is ITreeAttribute inv)
                {
                    foreach (var (_, stack) in StackAttributes.Contents(inv))
                    {
                        if (Resolve(stack)) r.Stack(AuditStackRole.Contents, stack);
                    }
                }
            }
            catch (Exception)
            {
                // Unreadable tree: keep the raw bytes only
            }
        }
        return r;
    }

    private AuditRecord Entity(SourceEvent e)
    {
        string action = e.Flag switch
        {
            EntityMounted => AuditActions.EntityMount,
            EntityDismounted => AuditActions.EntityDismount,
            _ => e.Code == "game:player" ? AuditActions.PlayerKill : AuditActions.EntityKill,
        };
        var r = Start(e, action).WithTarget(e.Code);
        if (e.EntityId != 0) r.WithData("entityid", e.EntityId);
        if (!string.IsNullOrEmpty(e.DamageType)) r.WithData("type", e.DamageType);
        if (EntityItem(e.Code) is { } stack) r.Stack(AuditStackRole.Other, stack);
        if (e.EntitySnapshot is { Length: > 0 }) r.WithExtra(e.EntitySnapshot);
        return r;
    }

    private AuditRecord ItemEvent(SourceEvent e)
    {
        bool dropped = e.Flag == 1;
        int qty = Math.Max(1, e.Quantity);
        var r = Start(e, dropped ? AuditActions.ItemDrop : AuditActions.ItemPickup).WithTarget(e.Code).Qty(qty);
        r.Stack(MakeStack(e.Code, qty, 0, e.Attributes, dropped ? AuditStackRole.Dropped : AuditStackRole.PickedUp));
        return r;
    }

    private AuditRecord Container(SourceEvent e, string action, AuditStackRole role, List<SourceStack> stacks)
    {
        var r = Start(e, action).WithTarget(e.Code);
        if (e.IsEntityContainer)
        {
            if (e.EntityId != 0) r.WithData("entityid", e.EntityId);
            if (EntityItem(e.Code) is { } entityStack) r.Stack(AuditStackRole.Container, entityStack);
        }
        else if (!AuditActions.IsOnGround(e.Code) && blocks.TryGetValue(e.Code, out var block))
        {
            r.Stack(AuditStackRole.Container, new ItemStack(block));
        }

        int total = 0;
        foreach (var s in stacks)
        {
            var data = MakeStack(s.Code, s.Quantity, s.Litres, s.Attributes, role);
            total += data.Quantity;
            r.Stack(data);
        }
        return r.Qty(total);
    }

    private AuditStackData MakeStack(string code, int quantity, float litres, byte[]? attributes, AuditStackRole role)
    {
        CollectibleObject? coll = items.TryGetValue(code, out var item) ? item : blocks.TryGetValue(code, out var block) ? block : null;
        if (coll == null) return Unknown(code, Math.Max(1, quantity), role, EnumItemClass.Item);

        ItemStack stack = coll is Block b ? new ItemStack(b, 1) : new ItemStack((Item)coll, 1);
        if (attributes is { Length: > 0 })
        {
            try
            {
                var tree = new TreeAttribute();
                tree.FromBytes(attributes);
                stack.Attributes = tree;
                if (world != null) StackAttributes.ResolveNested(stack, world);
            }
            catch (Exception)
            {
                // Keep the stack without attributes
            }
        }

        if (quantity <= 0 && litres > 0)
        {
            // Liquids are logged in litres
            float perLitre = 100;
            try { perLitre = BlockLiquidContainerBase.GetContainableProps(stack)?.ItemsPerLitre ?? 100; } catch { /* not a liquid */ }
            quantity = (int)Math.Round(litres * perLitre);
        }
        stack.StackSize = Math.Max(1, quantity);
        return AuditStackData.From(stack, role) ?? Unknown(code, stack.StackSize, role, stack.Class);
    }

    /// <summary>An item that stands for the entity: the item it is placed with (boats, carts), else its creature item.</summary>
    private ItemStack? EntityItem(string code)
    {
        if (items.TryGetValue(code, out var item)) return new ItemStack(item);
        var loc = new AssetLocation(code);
        if (items.TryGetValue(loc.Domain + ":creature-" + loc.Path, out item)) return new ItemStack(item);
        return null;
    }

    private bool Resolve(ItemStack stack)
    {
        if (stack.Collectible != null) return true;
        if (world == null) return false;
        if (!stack.ResolveBlockOrItem(world)) return false;
        StackAttributes.ResolveNested(stack, world);
        return true;
    }

    /// <summary>A stack whose collectible doesn't exist in this world: shown as unknown, kept for its code.</summary>
    private static AuditStackData Unknown(string code, int quantity, AuditStackRole role, EnumItemClass cls) => new()
    {
        Role = role,
        Class = cls,
        Code = code,
        Quantity = quantity,
    };
}

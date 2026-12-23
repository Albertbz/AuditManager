using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.Common;

namespace AuditManager;

/// <summary>
/// Grid crafting. Every way of taking a result out of the crafting grid's output slot (click, right-click, wheel,
/// shift-click, flip) runs <c>ItemSlotCraftingOutput.TryPutInto</c> or <c>FlipWith</c>; we snapshot the grid's
/// ingredient slots around it, count what the output slot handed out (<c>TryPutIntoNoEvent</c> for each craft, the
/// base <c>ItemSlot.TryPutInto</c> for a shift-craft's leftovers) and record one "Crafted" row with the ingredients
/// used up and the items made.
/// <para>
/// While an inventory packet is handled (<see cref="CaptureInventory"/>), the crafts it makes are batched into one
/// row, and the inventory diff leaves out what the craft already explains: the grid's changes and the crafted items
/// arriving on the cursor or in the player's slots. So a craft is one row, not a craft and a move.
/// </para>
/// </summary>
internal sealed class CaptureCrafting : IDisposable
{
    internal static CaptureCrafting? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    /// <summary>One TryPutInto/FlipWith of the output slot (they don't nest, but are counted in case a mod does).</summary>
    private sealed class Frame
    {
        public IServerPlayer Player = null!;
        public InventoryCraftingGrid Grid = null!;
        public ItemSlotCraftingOutput Slot = null!;
        public ItemStack?[] Inputs = null!;
        public int[] Sizes = null!;
        public readonly List<Delta> Created = new();
        public int Depth = 1;
    }

    /// <summary>The crafts of one player action: what it used up and made.</summary>
    internal sealed class Batch
    {
        public IServerPlayer? Player;
        public readonly List<Delta> Consumed = new();
        public readonly List<Delta> Created = new();
        public bool Any => Consumed.Count > 0 || Created.Count > 0;
        /// <summary>The open container a shift-click crafted into: puts it on the row. See <see cref="Delta.Into"/>.</summary>
        public Action<AuditRecord>? Container;
        public bool Stored;
    }

    internal sealed class Delta
    {
        public ItemStack Stack = null!;
        public int Quantity;
        /// <summary>How many of the made items went straight into the container (<see cref="Batch.Container"/>), not to the player.</summary>
        public int Into;
    }

    [ThreadStatic] private static Frame? frame;
    [ThreadStatic] private static Batch? batch;

    public CaptureCrafting(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        try
        {
            Type t = typeof(ItemSlotCraftingOutput);
            MethodInfo? putInto = AccessTools.Method(t, nameof(ItemSlotCraftingOutput.TryPutInto), new[] { typeof(ItemSlot), typeof(ItemStackMoveOperation).MakeByRefType() });
            MethodInfo? flip = AccessTools.Method(t, "FlipWith", new[] { typeof(ItemSlot) });
            MethodInfo? noEvent = AccessTools.Method(t, nameof(ItemSlotCraftingOutput.TryPutIntoNoEvent), new[] { typeof(ItemSlot), typeof(ItemStackMoveOperation).MakeByRefType() });
            // A shift-craft's leftovers are handed out by the base method (ItemSlot.TryPutInto), called from the override
            MethodInfo? basePutInto = AccessTools.Method(typeof(ItemSlot), nameof(ItemSlot.TryPutInto), new[] { typeof(ItemSlot), typeof(ItemStackMoveOperation).MakeByRefType() });
            if (putInto == null || flip == null || noEvent == null || basePutInto == null)
            {
                sapi.Logger.Warning("[auditmanager] ItemSlotCraftingOutput methods not found; grid crafting won't be audited.");
                return;
            }
            foreach (var m in new[] { putInto, flip })
            {
                harmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(CaptureCrafting), nameof(BeginPrefix)),
                    finalizer: new HarmonyMethod(typeof(CaptureCrafting), nameof(EndFinalizer)));
            }
            foreach (var m in new[] { noEvent, basePutInto })
            {
                harmony.Patch(m,
                    prefix: new HarmonyMethod(typeof(CaptureCrafting), nameof(MovePrefix)),
                    postfix: new HarmonyMethod(typeof(CaptureCrafting), nameof(MovePostfix)));
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Error("[auditmanager] Failed to patch crafting, grid crafting won't be audited: {0}", e);
        }
    }

    // ---- Batching (called by CaptureInventory around an inventory packet) ----

    /// <summary>Crafts from here on are held until <see cref="EndBatch"/>.</summary>
    internal static void BeginBatch()
    {
        // A batch whose end never ran (the packet threw): store it rather than lose it
        if (batch != null) Instance?.Flush(batch);
        batch = Instance != null && Instance.config.CaptureCrafting ? new Batch() : null;
    }

    /// <summary>
    /// Returns the held crafts, so the inventory diff can leave them out and say what went into a container. The caller
    /// records them as one row with <see cref="Store"/>.
    /// </summary>
    internal static Batch? EndBatch()
    {
        var b = batch;
        batch = null;
        return b == null || !b.Any ? null : b;
    }

    /// <summary>Records the crafts, once.</summary>
    internal static void Store(Batch? b)
    {
        if (b == null || b.Stored) return;
        b.Stored = true;
        Instance?.Flush(b);
    }

    /// <summary>A craft is being made on this thread.</summary>
    internal static bool InCraft => frame != null;

    /// <summary>
    /// Another item the craft on this thread made, handed to the player by the recipe's own code rather than through
    /// the output slot (Written Word's sheets beyond the first parchment stack of a cut book).
    /// </summary>
    internal static void NoteCreated(ItemStack stack)
    {
        if (frame is not { } f || stack == null || stack.StackSize <= 0) return;
        try { Add(f.Created, stack, stack.StackSize, f.Grid.Api.World); }
        catch { /* best effort */ }
    }

    // ---- Harmony patches ----

    public static void BeginPrefix(ItemSlotCraftingOutput __instance, out bool __state)
    {
        __state = false;
        var self = Instance;
        if (self == null || !self.config.CaptureCrafting) return;
        try
        {
            __state = self.Begin(__instance);
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] crafting snapshot failed: {0}", e.Message);
        }
    }

    public static void EndFinalizer(bool __state)
    {
        if (!__state) return;
        var f = frame;
        if (f == null || --f.Depth > 0) return;
        frame = null;
        try
        {
            Instance?.End(f);
        }
        catch (Exception e)
        {
            Instance?.sapi.Logger.Debug("[auditmanager] crafting diff failed: {0}", e.Message);
        }
    }

    public static void MovePrefix(ItemSlot __instance, out ItemStack? __state)
    {
        // Cheap for every other slot: ItemSlot.TryPutInto is patched too
        __state = frame != null && ReferenceEquals(__instance, frame.Slot) ? __instance.Itemstack?.Clone() : null;
    }

    public static void MovePostfix(int __result, ItemStack? __state)
    {
        if (__state == null || __result <= 0 || frame == null) return;
        try
        {
            Add(frame.Created, __state, __result, frame.Grid.Api.World);
        }
        catch { /* best effort */ }
    }

    // ---- Frames ----

    private bool Begin(ItemSlotCraftingOutput slot)
    {
        if (frame != null)
        {
            frame.Depth++;
            return true;
        }
        if (slot.Inventory is not InventoryCraftingGrid grid || grid.Api?.Side != EnumAppSide.Server) return false;
        if (grid.Player is not IServerPlayer player) return false;
        // Every slot but the output (the last one)
        int n = Math.Max(0, grid.Count - 1);
        var inputs = new ItemStack?[n];
        var sizes = new int[n];
        for (int i = 0; i < n; i++)
        {
            var stack = grid[i]?.Itemstack;
            // Cloned: consuming changes the live stacks in place
            inputs[i] = stack?.Clone();
            sizes[i] = stack?.StackSize ?? 0;
        }
        frame = new Frame { Player = player, Grid = grid, Slot = slot, Inputs = inputs, Sizes = sizes };
        return true;
    }

    private void End(Frame f)
    {
        var world = f.Grid.Api.World;
        var consumed = new List<Delta>();
        for (int i = 0; i < f.Inputs.Length; i++)
        {
            var before = f.Inputs[i];
            int beforeSize = f.Sizes[i];
            if (before == null || beforeSize <= 0) continue;
            var now = f.Grid[i]?.Itemstack;
            if (now != null && now.Collectible?.Code != null && now.Collectible.Code.Equals(before.Collectible?.Code))
            {
                // Still there: what was taken off it. A tool that lost durability is still the tool, not used up
                int used = beforeSize - now.StackSize;
                if (used > 0) Add(consumed, before, used, world);
            }
            else
            {
                // Gone, or turned into something else (a bucket emptied): all of it was used up
                Add(consumed, before, beforeSize, world);
            }
        }
        if (consumed.Count == 0 && f.Created.Count == 0) return;

        if (batch != null)
        {
            batch.Player ??= f.Player;
            foreach (var d in consumed) Add(batch.Consumed, d.Stack, d.Quantity, world);
            foreach (var d in f.Created) Add(batch.Created, d.Stack, d.Quantity, world);
            return;
        }
        var single = new Batch { Player = f.Player };
        single.Consumed.AddRange(consumed);
        single.Created.AddRange(f.Created);
        Flush(single);
    }

    private void Flush(Batch b)
    {
        if (b.Player == null || !b.Any) return;
        try
        {
            var main = b.Created.OrderByDescending(d => d.Quantity).FirstOrDefault();
            var rec = AuditRecord.Create(AuditActions.Craft).By(b.Player).At(b.Player.Entity)
                .WithTarget(main?.Stack.Collectible?.Code?.ToString() ?? "craftinggrid");
            b.Container?.Invoke(rec);
            int total = 0;
            foreach (var d in b.Created)
            {
                if (d.Quantity > d.Into) rec.Stack(AuditStackRole.Created, d.Stack, d.Quantity - d.Into);
                if (d.Into > 0) rec.Stack(AuditStackRole.MadeInto, d.Stack, d.Into);
                total += d.Quantity;
            }
            foreach (var d in b.Consumed) rec.Stack(AuditStackRole.Consumed, d.Stack, d.Quantity);
            if (total > 0) rec.Qty(total);
            log.Record(rec);
        }
        catch (Exception e)
        {
            sapi.Logger.Debug("[auditmanager] crafting record failed: {0}", e.Message);
        }
    }

    private static void Add(List<Delta> list, ItemStack stack, int qty, IWorldAccessor world)
    {
        foreach (var d in list)
        {
            if (d.Stack.Equals(world, stack, GlobalConstants.IgnoredStackAttributes))
            {
                d.Quantity += qty;
                return;
            }
        }
        list.Add(new Delta { Stack = stack.Clone(), Quantity = qty });
    }

    public void Dispose()
    {
        if (ReferenceEquals(Instance, this)) Instance = null;
        frame = null;
        batch = null;
    }
}

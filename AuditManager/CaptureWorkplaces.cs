using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Things made at a workplace instead of in the crafting grid: knapping, clay forming and smithing. The game puts
/// the result straight into the player's inventory (or on the ground, into ground storage, or as the block itself),
/// so without this the made item would appear from nowhere. Each finished piece is a craft row
/// (<see cref="AuditActions.Craft"/>, data "workplace") at the workplace: the workplace as its container, the clay
/// used up for it, and what was made, by where it went. Follow walks back from it to what was put on the anvil
/// (see <see cref="AuditTrail"/>).
/// </summary>
internal sealed class CaptureWorkplaces : IDisposable
{
    internal static CaptureWorkplaces? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    /// <summary>Clay added to a clay forming surface by each player, until the piece is done (or the surface gone).</summary>
    private readonly Dictionary<(int X, int Y, int Z, int Dim), List<(string Uid, AuditStackData Clay)>> clay = new();
    private const int MaxClaySurfaces = 512;

    public CaptureWorkplaces(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;
        foreach (var type in new[] { typeof(BlockEntityKnappingSurface), typeof(BlockEntityClayForm), typeof(BlockEntityAnvil) })
        {
            Patch(harmony, AccessTools.Method(type, "CheckIfFinished"), nameof(FinishPrefix), nameof(FinishPostfix), type.Name + " results", nameof(FinishFinalizer));
        }
        Patch(harmony, AccessTools.Method(typeof(BlockEntityClayForm), nameof(BlockEntityClayForm.PutClay)), nameof(PutClayPrefix), null, "clay put on a clay form");
    }

    private void Patch(Harmony harmony, System.Reflection.MethodInfo? target, string prefix, string? postfix, string what, string? finalizer = null)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CaptureWorkplaces), prefix),
                // Last, so what other mods write on the finished piece is on it
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureWorkplaces), postfix) { priority = Priority.Last },
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(CaptureWorkplaces), finalizer));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch {0}: {1}", what, e.Message);
        }
    }

    private static (int, int, int, int) Key(BlockPos pos) => (pos.X, pos.Y, pos.Z, pos.dimension);

    /// <summary>The workplace's name in the row's data, and how to read its chosen recipe.</summary>
    private static string WorkplaceOf(BlockEntity be) => be switch
    {
        BlockEntityKnappingSurface => "knapping",
        BlockEntityClayForm => "clayforming",
        _ => "smithing",
    };

    private static int RecipeId(BlockEntity be)
    {
        var t = Traverse.Create(be);
        return be is BlockEntityAnvil anvil ? anvil.SelectedRecipeId : t.Field("selectedRecipeId").GetValue<int>();
    }

    private static ItemStack? OutputOf(BlockEntity be)
    {
        object? recipe = Traverse.Create(be).Property("SelectedRecipe").GetValue();
        if (recipe == null) return null;
        var output = Traverse.Create(recipe).Field("Output").GetValue() ?? Traverse.Create(recipe).Property("Output").GetValue();
        return output == null ? null : (Traverse.Create(output).Field("ResolvedItemstack").GetValue() as ItemStack)?.Clone();
    }

    /// <summary>The player's stacks of the code, outside the creative inventory.</summary>
    private static Dictionary<ItemSlot, (ItemStack Stack, int Size)> Held(IServerPlayer? player, AssetLocation code)
    {
        var held = new Dictionary<ItemSlot, (ItemStack, int)>();
        if (player == null) return held;
        foreach (var inv in player.InventoryManager.InventoriesOrdered)
        {
            if (inv == null || inv.ClassName == GlobalConstants.creativeInvClassName || inv.ClassName == GlobalConstants.groundInvClassName) continue;
            foreach (ItemSlot slot in inv)
            {
                if (slot?.Itemstack is { } stack && stack.Collectible?.Code == code) held[slot] = (stack, stack.StackSize);
            }
        }
        return held;
    }

    public sealed class FinishState
    {
        /// <summary>Null when a helve hammer struck it.</summary>
        public IServerPlayer? Player;
        public BlockPos Pos = null!;
        public string Workplace = "";
        public ItemStack Output = null!;
        public ItemStack? Surface;
        public ItemStack? WorkItem;
        /// <summary>The player's stacks of the output's code before.</summary>
        public Dictionary<ItemSlot, (ItemStack Stack, int Size)> HeldBefore = new();
        /// <summary>A frame was opened, so vanilla's line for the piece ("Took 1x... from Anvil") joins the craft row.</summary>
        public bool OwnsFrame;
    }

    /// <summary>What arrived with the player: how many, and the stack as it is now (a mod may write on it: who made it, how good it is).</summary>
    private static (int Quantity, ItemStack? Stack) Arrived(IServerPlayer? player, AssetLocation code, Dictionary<ItemSlot, (ItemStack Stack, int Size)> before)
    {
        int quantity = 0;
        ItemStack? stack = null;
        foreach (var (slot, now) in Held(player, code))
        {
            int more = now.Size - before.GetValueOrDefault(slot).Size;
            before.Remove(slot);
            quantity += more;
            if (more > 0) stack ??= now.Stack;
        }
        // Moved out of a slot meanwhile
        foreach (var gone in before.Values) quantity -= gone.Size;
        return (quantity, stack);
    }

    /// <summary>The piece dropped at the workplace just now, null when there is none.</summary>
    private ItemStack? DroppedAt(BlockPos pos, AssetLocation code)
    {
        long now = sapi.World.ElapsedMilliseconds;
        var found = sapi.World.GetNearestEntity(pos.ToVec3d().Add(0.5, 0.5, 0.5), 1.5f, 1.5f,
            e => e is EntityItem i && i.Itemstack?.Collectible?.Code == code && now - i.itemSpawnedMilliseconds < 250);
        return (found as EntityItem)?.Itemstack;
    }

    public static void FinishPrefix(BlockEntity __instance, IPlayer byPlayer, out FinishState? __state)
    {
        __state = null;
        if (Instance is not { } self || !self.config.CaptureCrafting || __instance?.Api?.Side != EnumAppSide.Server) return;
        try
        {
            var player = byPlayer as IServerPlayer;
            // Only a helve hammer works without a player
            if (player == null && (byPlayer != null || __instance is not BlockEntityAnvil) || RecipeId(__instance) < 0 || OutputOf(__instance) is not { } output) return;
            var pos = __instance.Pos.Copy();
            Block block = self.sapi.World.BlockAccessor.GetBlock(pos);
            ItemStack? surface = null;
            try { surface = block.OnPickBlock(self.sapi.World, pos); } catch { /* the plain block below */ }
            __state = new FinishState
            {
                Player = player, Pos = pos, Workplace = WorkplaceOf(__instance), Output = output,
                Surface = surface ?? (block.Id != 0 ? new ItemStack(block) : null),
                WorkItem = __instance is BlockEntityAnvil ? (Traverse.Create(__instance).Field("workItemStack").GetValue() as ItemStack)?.Clone() : null,
                HeldBefore = Held(player, output.Collectible.Code),
            };
            if (player != null) __state.OwnsFrame = InteractionFrame.Begin(self.log, self.sapi.World, player.PlayerUID, pos);
            else CaptureLog.HelveFinishing = true;
        }
        catch (Exception e) { self.Fail("workplace", e); }
    }

    public static void FinishFinalizer(FinishState? __state)
    {
        if (__state?.Player == null) CaptureLog.HelveFinishing = false;
        if (__state?.OwnsFrame == true) InteractionFrame.End();
    }

    public static void FinishPostfix(BlockEntity __instance, FinishState? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            // Not finished: the recipe is still being worked
            if (RecipeId(__instance) >= 0 && self.sapi.World.BlockAccessor.GetBlockEntity(__state.Pos) == __instance) return;
            var output = __state.Output;
            var rec = AuditRecord.Create(AuditActions.Craft).By(__state.Player).At(__state.Pos)
                .WithTarget(output.Collectible.Code.ToString()).Qty(output.StackSize).WithData("workplace", __state.Workplace);
            rec.Stack(AuditStackRole.Container, __state.Surface, 1);
            // The anvil's work item became the result: shown, and Follow finds it where it was put
            if (__state.WorkItem != null) rec.Stack(AuditStackRole.Other, __state.WorkItem);
            if (self.clay.Remove(Key(__state.Pos), out var used))
            {
                foreach (var g in used.GroupBy(u => (u.Uid, u.Clay.Code)))
                {
                    var data = g.First().Clay;
                    data.Quantity = g.Sum(u => u.Clay.Quantity);
                    rec.Stack(data);
                }
            }

            // Where it went: the player's inventory, the block itself, ground storage at the spot, or the ground
            int left = output.StackSize;
            var arrived = Arrived(__state.Player, output.Collectible.Code, __state.HeldBefore);
            int given = Math.Clamp(arrived.Quantity, 0, left);
            if (given > 0) rec.Stack(AuditStackRole.Created, arrived.Stack ?? output, given);
            left -= given;
            if (left > 0)
            {
                Block now = self.sapi.World.BlockAccessor.GetBlock(__state.Pos);
                if (output.Class == EnumItemClass.Block && now.Id == output.Block?.Id) rec.Stack(AuditStackRole.Placed, output, left);
                else if (self.sapi.World.BlockAccessor.GetBlockEntity(__state.Pos) is BlockEntityGroundStorage) rec.Stack(AuditStackRole.MadeInto, output, left);
                else rec.Stack(AuditStackRole.MadeOnGround, self.DroppedAt(__state.Pos, output.Collectible.Code) ?? output, left);
            }
            self.log.Record(rec);
        }
        catch (Exception e) { self.Fail("workplace", e); }
    }

    /// <summary>Clay put on a clay form comes from the player's hand: used up for the piece being formed.</summary>
    public static void PutClayPrefix(BlockEntityClayForm __instance, ItemSlot slot)
    {
        if (Instance is not { } self || !self.config.CaptureCrafting || __instance?.Api?.Side != EnumAppSide.Server) return;
        try
        {
            if (slot?.Itemstack == null || (slot.Inventory as InventoryBasePlayer)?.Player is not IServerPlayer player) return;
            // The held clay is recorded here, not as the item the interaction used up for the form's block
            InteractionFrame.ClaimOwnLoss(slot.Itemstack.Collectible.Code.ToString(), 1);
            var data = AuditStackData.From(slot.Itemstack, AuditStackRole.Consumed, 1);
            if (data == null) return;
            if (self.clay.Count >= MaxClaySurfaces && !self.clay.ContainsKey(Key(__instance.Pos))) self.clay.Clear();
            if (!self.clay.TryGetValue(Key(__instance.Pos), out var list)) self.clay[Key(__instance.Pos)] = list = new();
            list.Add((player.PlayerUID, data));
        }
        catch (Exception e) { self.Fail("clay forming", e); }
    }

    private void Fail(string what, Exception e) => sapi.Logger.Debug("[auditmanager] {0} capture failed: {1}", what, e.Message);

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

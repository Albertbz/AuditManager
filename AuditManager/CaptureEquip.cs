using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Armor and clothes put on by right-clicking with them in hand. The game (or a mod) moves the held stack straight into
/// a worn slot, without an inventory packet and mostly without a targeted block, so no other capture sees it.
/// <para>
/// What the player wears is compared around the start of a held item use, which is when the game puts them on, and around
/// its end, for mods where it takes time (DonningTime). When the player uses the item on another player, what that one
/// wears is compared too.
/// </para>
/// <list type="bullet">
/// <item>On themself: a move row (<see cref="AuditActions.InventoryShuffle"/>), like the same swap in the inventory window.</item>
/// <item>On another player: a row about that player (<see cref="AuditActions.PlayerEquip"/>), as the item changes hands.</item>
/// </list>
/// What was worn there and had to come off is on the same row.
/// </summary>
internal sealed class CaptureEquip : IDisposable
{
    internal static CaptureEquip? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    /// <summary>The player each player began using their held item on, by uid: they may look away before it ends.</summary>
    private readonly Dictionary<string, string> targets = new();

    public CaptureEquip(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;
        sapi.Event.OnEntitySpawn += OnSpawn;
        Patch(harmony, nameof(CollectibleObject.OnHeldUseStart), nameof(StartPrefix));
        Patch(harmony, nameof(CollectibleObject.OnHeldUseStop), nameof(StopPrefix));
    }

    private void Patch(Harmony harmony, string method, string prefix)
    {
        MethodInfo? target = AccessTools.Method(typeof(CollectibleObject), method);
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] CollectibleObject.{0} not found; armor and clothes put on by right-clicking may not be audited.", method);
            return;
        }
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CaptureEquip), prefix), finalizer: new HarmonyMethod(typeof(CaptureEquip), nameof(Finalizer)));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch CollectibleObject.{0}, armor and clothes put on by right-clicking may not be audited: {1}", method, e.Message);
        }
    }

    /// <summary>The held item use running on this thread, to see what falls on the ground during it.</summary>
    [ThreadStatic] private static State? current;

    private static void OnSpawn(Entity entity)
    {
        if (current is { } state && entity is EntityItem { Itemstack: { } stack }) state.Fallen.Add(stack);
    }

    public void Forget(string playerUid) => targets.Remove(playerUid);

    /// <summary>What a player wears, by slot.</summary>
    private sealed class Worn
    {
        public IPlayer Player = null!;
        public IInventory Inv = null!;
        public ItemStack?[] Stacks = null!;
        public int[] Sizes = null!;
    }

    /// <summary>The held stack and what was worn before a held item use. Only references are kept, so it is cheap.</summary>
    public sealed class State
    {
        internal IServerPlayer Player = null!;
        internal ItemSlot Hand = null!;
        internal ItemStack Held = null!;
        /// <summary>What fell on the ground during it.</summary>
        internal readonly List<ItemStack> Fallen = new();
        private readonly List<Worn> worn = new();

        internal void Add(IPlayer? player)
        {
            if (player?.InventoryManager?.GetOwnInventory(GlobalConstants.characterInvClassName) is not { } inv || ReferenceEquals(Hand.Inventory, inv)) return;
            var w = new Worn { Player = player, Inv = inv, Stacks = new ItemStack?[inv.Count], Sizes = new int[inv.Count] };
            for (int i = 0; i < w.Stacks.Length; i++)
            {
                w.Stacks[i] = inv[i]?.Itemstack;
                w.Sizes[i] = w.Stacks[i]?.StackSize ?? 0;
            }
            worn.Add(w);
        }

        /// <summary>Who wears the held stack now, and in which slot. Null when it wasn't put on.</summary>
        internal (IPlayer Wearer, int Slot, List<(int Slot, ItemStack Stack, int Size)> Off)? PutOn()
        {
            foreach (var w in worn)
            {
                int n = Math.Min(w.Stacks.Length, w.Inv.Count);
                for (int i = 0; i < n; i++)
                {
                    if (!ReferenceEquals(w.Inv[i]?.Itemstack, Held) || ReferenceEquals(w.Stacks[i], Held)) continue;
                    var off = new List<(int, ItemStack, int)>();
                    for (int j = 0; j < n; j++)
                    {
                        if (w.Stacks[j] is not { } old || w.Sizes[j] <= 0) continue;
                        var now = w.Inv[j]?.Itemstack;
                        // Still there (or the same piece as a new stack), or moved to another worn slot
                        if (ReferenceEquals(now, old) || j != i && now?.Collectible != null && now.Collectible == old.Collectible) continue;
                        if (w.Inv.Any(s => ReferenceEquals(s?.Itemstack, old))) continue;
                        off.Add((j, old, w.Sizes[j]));
                    }
                    return (w.Player, i, off);
                }
            }
            return null;
        }
    }

    public static void StartPrefix(ItemSlot slot, EntityAgent byEntity, EntitySelection entitySel, EnumHandInteract useType, out State? __state)
        => current = __state = Before(slot, byEntity, entitySel, useType, start: true);

    public static void StopPrefix(ItemSlot slot, EntityAgent byEntity, EntitySelection entitySel, EnumHandInteract useType, out State? __state)
        => current = __state = Before(slot, byEntity, entitySel, useType, start: false);

    private static State? Before(ItemSlot? slot, EntityAgent? byEntity, EntitySelection? entitySel, EnumHandInteract useType, bool start)
    {
        if (useType != EnumHandInteract.HeldItemInteract || byEntity?.World?.Side != EnumAppSide.Server || slot?.Itemstack is not { } held) return null;
        if (Instance is not { } self || !self.config.CaptureInventory) return null;
        try
        {
            if (byEntity is not EntityPlayer ep || self.sapi.World.PlayerByUid(ep.PlayerUID) is not IServerPlayer player) return null;
            string? target = (entitySel?.Entity as EntityPlayer)?.PlayerUID;
            if (start)
            {
                if (target != null) self.targets[player.PlayerUID] = target;
                else self.targets.Remove(player.PlayerUID);
            }
            else if (self.targets.Remove(player.PlayerUID, out var began))
            {
                target = began;
            }
            var state = new State { Player = player, Hand = slot, Held = held };
            state.Add(player);
            if (target != null && target != player.PlayerUID) state.Add(self.sapi.World.PlayerByUid(target));
            return state;
        }
        catch (Exception e)
        {
            self.sapi.Logger.Debug("[auditmanager] equip snapshot failed: {0}", e.Message);
            return null;
        }
    }

    public static void Finalizer(State? __state)
    {
        current = null;
        if (__state == null || Instance is not { } self) return;
        try
        {
            if (__state.Hand.Inventory == null || ReferenceEquals(__state.Hand.Itemstack, __state.Held)) return;
            if (__state.PutOn() is not { } on) return;
            if (on.Wearer.PlayerUID == __state.Player.PlayerUID) self.RecordOwn(__state, on.Slot, on.Off);
            else self.RecordOther(__state, on.Wearer, on.Off);
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] equip capture failed: {0}", e.Message); }
    }

    private void RecordOwn(State state, int slot, List<(int Slot, ItemStack Stack, int Size)> off)
    {
        if (!config.CapturePlayerInventoryShuffles) return;
        string hand = MoveText.SlotName(state.Hand.Inventory, state.Hand.Inventory.GetSlotId(state.Hand));
        static string WornSlot(int i) => $"{GlobalConstants.characterInvClassName} {i + 1}";
        var from = new List<string> { hand };
        var to = new List<string> { WornSlot(slot) };
        var rec = AuditRecord.Create(AuditActions.InventoryShuffle).By(state.Player).At(state.Player.Entity)
            .Stack(AuditStackRole.Put, state.Held, state.Held.StackSize);
        foreach (var (i, stack, size) in off)
        {
            from.Add(WornSlot(i));
            bool fell = false;
            if (ReferenceEquals(state.Hand.Itemstack, stack)) to.Add(hand);
            else to.Add((fell = Fell(state, stack)) ? "ground" : "inventory");
            rec.Stack(fell ? AuditStackRole.Dropped : AuditStackRole.Put, Whole(stack, size), size);
        }
        string a = string.Join(", ", from.Distinct()), b = string.Join(", ", to.Distinct());
        log.Record(rec.WithTarget(MoveText.Target(a, b)).WithData("from", a).WithData("to", b).Qty(state.Held.StackSize + off.Sum(o => o.Size)));
    }

    private void RecordOther(State state, IPlayer wearer, List<(int Slot, ItemStack Stack, int Size)> off)
    {
        var rec = PlayerEntity.About(AuditRecord.Create(AuditActions.PlayerEquip).By(state.Player).At(wearer.Entity).WithTarget(wearer.PlayerName),
                wearer.PlayerUID, wearer.Entity?.Code?.ToString())
            .Qty(state.Held.StackSize).Stack(AuditStackRole.Put, state.Held, state.Held.StackSize);
        foreach (var (_, stack, size) in off)
        {
            // Swapped into the hand of who did it, on the ground, or still with the player who wore it
            var role = ReferenceEquals(state.Hand.Itemstack, stack) ? AuditStackRole.Taken
                : Fell(state, stack) ? AuditStackRole.Contents : AuditStackRole.Other;
            rec.Stack(role, Whole(stack, size), size);
        }
        log.Record(rec);
    }

    /// <summary>The stack as it was worn: one given to a player's inventory is left empty.</summary>
    private static ItemStack Whole(ItemStack stack, int size)
    {
        if (stack.StackSize == size) return stack;
        var whole = stack.Clone();
        whole.StackSize = size;
        return whole;
    }

    /// <summary>There was no room for a piece that came off: it was dropped.</summary>
    private static bool Fell(State state, ItemStack stack) => state.Fallen.Any(f => ReferenceEquals(f, stack) || f.Collectible != null && f.Collectible == stack.Collectible);

    public void Dispose()
    {
        sapi.Event.OnEntitySpawn -= OnSpawn;
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

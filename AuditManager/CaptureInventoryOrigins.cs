using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Items that appear in or vanish from a player's inventory without an inventory click, so Follow knows where their
/// trails start and end:
/// <list type="bullet">
/// <item>/clearinv and /player ... clearinv: everything the player had is used up (<see cref="AuditActions.InventoryClear"/>).
/// For a player who is offline the clear only runs when they next join; their saved inventory is recorded when it is queued.</item>
/// <item>A character class's starting clothes and items, given on character selection, and what they replaced
/// (<see cref="AuditActions.PlayerOutfit"/>).</item>
/// </list>
/// </summary>
internal sealed class CaptureInventoryOrigins : IDisposable
{
    internal static CaptureInventoryOrigins? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    public CaptureInventoryOrigins(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        Patch(harmony, AccessTools.Method(AccessTools.TypeByName("Vintagestory.Common.PlayerInventoryManager"), "DiscardAll"),
            nameof(DiscardPrefix), nameof(ClearPostfix), "/clearinv");
        Patch(harmony, AccessTools.Method(AccessTools.TypeByName("Vintagestory.Server.CmdPlayer"), "WipePlayerInventory"),
            nameof(WipePrefix), nameof(ClearPostfix), "/player ... clearinv");
        Patch(harmony, AccessTools.Method(AccessTools.TypeByName("Vintagestory.GameContent.CharacterSystem"), "setCharacterClass"),
            nameof(OutfitPrefix), nameof(OutfitPostfix), "character class outfits");
    }

    private void Patch(Harmony harmony, System.Reflection.MethodInfo? target, string prefix, string postfix, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CaptureInventoryOrigins), prefix),
                postfix: new HarmonyMethod(typeof(CaptureInventoryOrigins), postfix));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch {0}: {1}", what, e.Message);
        }
    }

    private bool On => config.CaptureInventory;

    /// <summary>The inventories that hold a player's own items (not the creative inventory or the ground).</summary>
    private static IEnumerable<IInventory> OwnInventories(IEnumerable<IInventory> inventories)
        => inventories.Where(inv => inv != null && inv.ClassName != GlobalConstants.creativeInvClassName && inv.ClassName != GlobalConstants.groundInvClassName);

    /// <summary>
    /// A clear in progress: every slot of the player's own inventories as it was. Only what is gone afterwards is used
    /// up (the clothes they wear stay with /clearinv).
    /// </summary>
    public sealed class ClearState
    {
        public AuditRecord Record = null!;
        public readonly List<(ItemSlot Slot, ItemStack Before)> Slots = new();
    }

    private static ClearState? BeginClear(string uid, string name, IEnumerable<IInventory> inventories)
    {
        var st = new ClearState { Record = AuditRecord.Create(AuditActions.InventoryClear).By(uid, name).WithTarget(name) };
        foreach (var inv in OwnInventories(inventories))
        {
            foreach (ItemSlot slot in inv)
            {
                if (slot?.Itemstack is { StackSize: > 0 } stack) st.Slots.Add((slot, stack.Clone()));
            }
        }
        return st.Slots.Count > 0 ? st : null;
    }

    public static void ClearPostfix(ClearState? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            var rec = __state.Record;
            int total = 0;
            foreach (var (slot, before) in __state.Slots)
            {
                var now = slot.Itemstack;
                int left = now != null && now.Equals(self.sapi.World, before, GlobalConstants.IgnoredStackAttributes) ? now.StackSize : 0;
                int gone = before.StackSize - left;
                if (gone <= 0) continue;
                rec.Stack(AuditStackRole.Consumed, before, gone);
                total += gone;
            }
            if (total > 0) self.log.Record(rec.Qty(total));
        }
        catch (Exception e) { self.Fail("inventory clear", e); }
    }

    /// <summary>A row with every stack of the inventories as used up; null when they are empty.</summary>
    private static AuditRecord? Cleared(string uid, string name, IEnumerable<IInventory> inventories)
    {
        var rec = AuditRecord.Create(AuditActions.InventoryClear).By(uid, name).WithTarget(name);
        int total = 0;
        foreach (var inv in OwnInventories(inventories))
        {
            foreach (ItemSlot slot in inv)
            {
                if (slot?.Itemstack is not { StackSize: > 0 } stack) continue;
                rec.Stack(AuditStackRole.Consumed, stack);
                total += stack.StackSize;
            }
        }
        return total > 0 ? rec.Qty(total) : null;
    }

    // ---- /clearinv (the player's own) ----

    public static void DiscardPrefix(object __instance, out ClearState? __state)
    {
        __state = null;
        if (Instance is not { On: true } self) return;
        try
        {
            if (Traverse.Create(__instance).Field("player").GetValue() is not IServerPlayer player) return;
            __state = BeginClear(player.PlayerUID, player.PlayerName, player.InventoryManager.InventoriesOrdered);
            __state?.Record.At(player.Entity);
        }
        catch (Exception e) { self.Fail("inventory clear", e); }
    }

    // ---- /player <name> clearinv ----

    public static void WipePrefix(object targetPlayer, TextCommandCallingArgs args, out ClearState? __state)
    {
        __state = null;
        if (Instance is not { On: true } self) return;
        try
        {
            var t = Traverse.Create(targetPlayer);
            string? uid = t.Field("Uid").GetValue<string>() ?? t.Property("Uid").GetValue<string>();
            string? name = t.Field("Name").GetValue<string>() ?? t.Property("Name").GetValue<string>();
            if (uid == null) return;
            name ??= uid;
            var online = self.sapi.World.AllOnlinePlayers.FirstOrDefault(p => p.PlayerUID == uid) as IServerPlayer;
            if (online != null)
            {
                __state = BeginClear(uid, name, online.InventoryManager.InventoriesOrdered);
                __state?.Record.At(online.Entity);
            }
            // Offline: everything is cleared when they next join, which is all they can do with the items until then
            else if (Cleared(uid, name, self.SavedInventories(uid)) is { } queued)
            {
                if (args?.Caller?.Player is { } admin && admin.PlayerUID != uid) queued.WithData("by", admin.PlayerName);
                self.log.Record(queued.WithData("queued", true));
                return;
            }
            if (args?.Caller?.Player is { } by && by.PlayerUID != uid) __state?.Record.WithData("by", by.PlayerName);
        }
        catch (Exception e) { self.Fail("inventory clear", e); }
    }

    /// <summary>The server's class registry (ServerMain.ClassRegistry) and its CreateInventory, which the API doesn't offer.</summary>
    private static readonly object? ClassRegistry = AccessTools.Field(AccessTools.TypeByName("Vintagestory.Server.ServerMain"), "ClassRegistry")?.GetValue(null);
    private static readonly System.Reflection.MethodInfo? CreateInventory = ClassRegistry == null ? null
        : AccessTools.Method(ClassRegistry.GetType(), "CreateInventory", new[] { typeof(string), typeof(string), typeof(ICoreAPI) });

    /// <summary>An offline player's inventories as saved, the way the server loads them when they join.</summary>
    private List<IInventory> SavedInventories(string uid)
    {
        var list = new List<IInventory>();
        var byUid = Traverse.Create(sapi.World).Field("PlayerDataManager").Field("WorldDataByUID").GetValue() as IDictionary;
        if (byUid?[uid] is not { } data) return list;
        if (Traverse.Create(data).Field("inventoriesSerialized").GetValue() is not Dictionary<string, byte[]> saved) return list;
        foreach (var (key, bytes) in saved)
        {
            try
            {
                if (CreateInventory?.Invoke(ClassRegistry, new object[] { key.Split('-')[0], key, sapi }) is not InventoryBase inv) continue;
                var tree = new TreeAttribute();
                using (var reader = new BinaryReader(new MemoryStream(bytes))) tree.FromBytes(reader);
                inv.FromTreeAttributes(tree);
                list.Add(inv);
            }
            catch { /* an inventory the server can't load either */ }
        }
        return list;
    }

    // ---- Character class outfits ----

    /// <summary>What every slot of the player's own inventories held before the outfit was put on.</summary>
    public sealed class OutfitState
    {
        public IServerPlayer Player = null!;
        public readonly List<(ItemSlot Slot, ItemStack? Before)> Slots = new();
    }

    public static void OutfitPrefix(EntityPlayer eplayer, bool initializeGear, out OutfitState? __state)
    {
        __state = null;
        if (!initializeGear || Instance is not { On: true } self || eplayer?.World?.Side != EnumAppSide.Server) return;
        try
        {
            if (eplayer.Player is not IServerPlayer player) return;
            var st = new OutfitState { Player = player };
            foreach (var inv in OwnInventories(player.InventoryManager.InventoriesOrdered))
            {
                foreach (ItemSlot slot in inv) st.Slots.Add((slot, slot.Itemstack?.Clone()));
            }
            __state = st;
        }
        catch (Exception e) { self.Fail("character outfit", e); }
    }

    public static void OutfitPostfix(OutfitState? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            var world = self.sapi.World;
            var rec = AuditRecord.Create(AuditActions.PlayerOutfit).By(__state.Player).At(__state.Player.Entity);
            int given = 0;
            foreach (var (slot, before) in __state.Slots)
            {
                var now = slot.Itemstack;
                if (before == null && now == null) continue;
                if (before != null && now != null && before.StackSize == now.StackSize && before.Equals(world, now, GlobalConstants.IgnoredStackAttributes)) continue;
                // What the outfit replaced is gone; what it put there is given
                if (before != null) rec.Stack(AuditStackRole.Consumed, before);
                if (now != null)
                {
                    rec.Stack(AuditStackRole.Given, now);
                    given += now.StackSize;
                }
            }
            if (rec.Stacks.Count > 0) self.log.Record(rec.Qty(given));
        }
        catch (Exception e) { self.Fail("character outfit", e); }
    }

    private void Fail(string what, Exception e) => sapi.Logger.Debug("[auditmanager] {0} capture failed: {1}", what, e.Message);

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

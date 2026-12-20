using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Player corpses of the Dead mod (when it is installed), recorded as structured rows instead of its log lines, which
/// name no items:
/// <list type="bullet">
/// <item>What a dead player carried goes into their corpse: the "Died" row says so (Put). When the corpse only comes
/// later (after the window in which the player can be revived), it is an <see cref="AuditActions.DeadCorpse"/> row.</item>
/// <item>Opening a corpse is "Opened container"; items moved in and out one by one are the normal take and put rows
/// (<see cref="CaptureInventory"/>); looting all of it is one <see cref="AuditActions.DeadLootAll"/> row.</item>
/// <item>Hanging, taking down, stowing, unloading, skinning, quartering, harvesting, carving and dragging a corpse,
/// with what butchering dropped.</item>
/// <item>A corpse that rotted away, with what fell out of it, and an admin's /dead create and /dead return.</item>
/// </list>
/// <para>
/// A corpse Dead brings back from its database is a new entity with the same corpse id, so its rows have an id made
/// from that one (<see cref="IdOf"/>) instead of the entity's. Dead's types are never referenced at compile time: its
/// methods are found by name and patched, in a scope that leaves Dead's own lines out. A method that is not found
/// (another Dead version) keeps its line.
/// </para>
/// </summary>
internal sealed class CaptureDead : IDisposable
{
    public const string ModId = "dead";
    /// <summary>The entity a corpse is (its rows' target).</summary>
    public const string CorpseCode = "dead:playercorpse";

    /// <summary>Data keys: Dead's id of the corpse, and whose it is.</summary>
    public const string CorpseKey = "corpseid", OwnerKey = "corpseowner";

    private const string Behaviors = "Dead.Behaviors.";
    private const int PacketOpen = 1000000, PacketTakeDown = 1000009, PacketQuarter = 1000013, PacketHarvest = 1000014;

    /// <summary>Dead's audit lines all name the corpse by its id: "Bob looted all from Al's corpse 1b4e28ba-...", "... created corpse 1b4e28ba-... of Al".</summary>
    private static readonly Regex LineRegex = new(@"\bcorpse [0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static CaptureDead? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private int patched, missing;

    // Dead's members, read by reflection
    private readonly Type? contentsType;
    private readonly PropertyInfo?[] inventories = Array.Empty<PropertyInfo?>();

    /// <summary>Corpses being dragged, by the dragging player's entity id.</summary>
    private readonly Dictionary<long, (Entity Corpse, BlockPos From)> drags = new();

    /// <summary>One patched Dead method and those it calls.</summary>
    internal sealed class Scope
    {
        public int Depth = 1;
        /// <summary>Items that fell on the ground in it.</summary>
        public readonly List<ItemStack> Fallen = new();
        /// <summary>Who ran the /dead command it is.</summary>
        public string? Admin;
        /// <summary>Another row of the scope tells what becomes of the corpse: it rotting away is no row of its own.</summary>
        public bool Butchering;
        /// <summary>The corpse is put somewhere: the drag that ends in it is part of that, from here.</summary>
        public bool Placing;
        public BlockPos? DraggedFrom;
    }

    /// <summary>What a patch keeps from its prefix to its postfix and finalizer.</summary>
    public sealed class State
    {
        public bool Began;
        public int FallenFrom;
        public AuditRecord? Held;
        public bool Hanging, Stowed, Skinned, Alive;
        public string? Carving;
    }

    [ThreadStatic] internal static Scope? scope;

    /// <summary>One of Dead's lines, logged while a patched Dead method runs on this thread: a row records it.</summary>
    internal static bool Suppresses(string line) => scope != null && LineRegex.IsMatch(line);

    public static bool Present(ICoreAPI api) => api.ModLoader.IsModEnabled(ModId);

    public CaptureDead(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        contentsType = AccessTools.TypeByName(Behaviors + "EntityBehaviorDeadContents");
        Type? hang = AccessTools.TypeByName(Behaviors + "EntityBehaviorDeadHang");
        Type? dragger = AccessTools.TypeByName(Behaviors + "EntityBehaviorCorpseDragger");
        Type? system = AccessTools.TypeByName("Dead.DeadModSystem");
        Type? commands = AccessTools.TypeByName("Dead.DeadCommands");
        if (contentsType != null)
        {
            inventories = new[] { "GearInventory", "ArmorInventory", "LooseInventory", "BackpackInventory" }
                .Select(n => AccessTools.Property(contentsType, n)).ToArray();
            if (inventories.Any(p => p == null)) sapi.Logger.Warning("[auditmanager] Not every inventory of Dead's corpses was found (another Dead version?); some of their items won't be listed.");
        }

        sapi.Event.OnEntitySpawn += OnEntitySpawn;

        // The corpse a death leaves
        Patch(harmony, Method(system, "SpawnDeathCorpse", ("player", typeof(IServerPlayer)), ("entity", typeof(EntityPlayer))),
            nameof(BeginPrefix), nameof(SpawnCorpsePostfix), "corpses of dead players");

        // Looting
        Patch(harmony, Method(contentsType, "OnReceivedClientPacket", ("player", typeof(IServerPlayer)), ("packetid", typeof(int))),
            nameof(BeginPrefix), nameof(ContentsPacketPostfix), "opening corpses");
        Patch(harmony, Method(contentsType, "LootAll", ("player", typeof(IServerPlayer))),
            nameof(LootAllPrefix), nameof(LootAllPostfix), "looting all of a corpse");

        // Hanging, stowing and butchering
        Patch(harmony, Method(hang, "TryHangOnHook", ("player", typeof(IServerPlayer)), ("hookPos", typeof(BlockPos))),
            nameof(PlacePrefix), nameof(HangPostfix), "hanging corpses");
        Patch(harmony, Method(hang, "TryStowOnMount", ("player", typeof(IServerPlayer)), ("mount", typeof(Entity))),
            nameof(PlacePrefix), nameof(StowPostfix), "stowing corpses");
        Patch(harmony, Method(hang, "OnReceivedClientPacket", ("player", typeof(IServerPlayer)), ("packetid", typeof(int))),
            nameof(HangPacketPrefix), nameof(HangPacketPostfix), "butchering corpses");
        Patch(harmony, Method(AccessTools.TypeByName(Behaviors + "EntityBehaviorDeadCarving"), "OnReceivedClientPacket", ("player", typeof(IServerPlayer)), ("packetid", typeof(int))),
            nameof(CarvePrefix), nameof(CarvePostfix), "carving corpses");

        // Dragging (Dead logs nothing for it)
        Patch(harmony, Method(dragger, "BeginDrag", ("target", typeof(Entity))), null, nameof(BeginDragPostfix), "dragging corpses");
        Patch(harmony, Method(dragger, "CleanupDrag"), nameof(EndDragPrefix), null, "letting go of corpses", finalizer: null);

        // Rotting away
        Patch(harmony, Method(AccessTools.TypeByName(Behaviors + "EntityBehaviorDeadExpire"), "Decay"),
            nameof(DecayPrefix), nameof(DecayPostfix), "corpses rotting away");

        // /dead create and /dead return
        Patch(harmony, Method(commands, "OnCreateCorpse", ("args", typeof(TextCommandCallingArgs))), nameof(CommandPrefix), null, "/dead create");
        Patch(harmony, Method(system, "CreateCorpseOf", ("player", typeof(IServerPlayer))), nameof(BeginPrefix), nameof(CreatePostfix), "creating corpses by command");
        Patch(harmony, Method(commands, "OnReturn", ("args", typeof(TextCommandCallingArgs))), nameof(CommandPrefix), null, "/dead return");
        Patch(harmony, Method(commands, "ReturnFromSnapshot", ("record", null), ("target", typeof(IServerPlayer))),
            nameof(SnapshotPrefix), nameof(SnapshotPostfix), "returning unloaded corpses");

        sapi.Logger.Debug("[auditmanager] Recording Dead natively: {0} of {1} methods patched.", patched, patched + missing);
    }

    #region Setup

    private static MethodInfo? Method(Type? type, string name, params (string Name, Type? Type)[] wanted)
    {
        if (type == null) return null;
        return AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == name
            && wanted.All(w => m.GetParameters().Any(p => p.Name == w.Name && (w.Type == null || p.ParameterType == w.Type))));
    }

    private void Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string what, string? finalizer = nameof(Finalizer))
    {
        if (target == null)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Dead is installed but its method for {0} was not found (another Dead version?); "
                + "that is recorded from Dead's log line only, if it has one.", what);
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureDead), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureDead), postfix),
                finalizer: prefix == null || finalizer == null ? null : new HarmonyMethod(typeof(CaptureDead), finalizer));
            patched++;
        }
        catch (Exception e)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Could not patch Dead for {0}: {1}", what, e.Message);
        }
    }

    #endregion

    #region Scopes

    private static bool On => Instance is { } self && self.config.CaptureDead;

    /// <summary>Opens a scope (or goes one deeper into the open one). Only on the server: in singleplayer the client runs the same code.</summary>
    private static State Begin(bool server)
    {
        var state = new State();
        if (!server || !On) return state;
        if (scope != null) scope.Depth++;
        else scope = new Scope();
        state.Began = true;
        state.FallenFrom = scope.Fallen.Count;
        return state;
    }

    public static void Finalizer(State __state)
    {
        if (__state?.Began == true && scope is { } s && --s.Depth <= 0) scope = null;
    }

    private static bool ServerSide(object? instance) => instance is not EntityBehavior b || b.entity?.World?.Side == EnumAppSide.Server;

    private void OnEntitySpawn(Entity entity)
    {
        if (scope is { } s && entity is EntityItem { Itemstack: { } stack }) s.Fallen.Add(stack.Clone());
    }

    private static List<ItemStack> FallenSince(State state) => scope is { } s ? s.Fallen.Skip(state.FallenFrom).ToList() : new List<ItemStack>();

    /// <summary>A capture that failed: logged, and Dead's action goes on as if it weren't recorded.</summary>
    private static void Fail(Exception e) => Instance?.sapi.Logger.Debug("[auditmanager] Dead capture failed: {0}", e.Message);

    /// <summary>Runs a postfix's recording when its scope was opened.</summary>
    private static void Guard(State state, Action<CaptureDead> record)
    {
        if (state?.Began != true || Instance is not { } self) return;
        try { record(self); }
        catch (Exception e) { Fail(e); }
    }

    #endregion

    #region Corpses

    public static bool IsCorpse(Entity? entity) => entity?.Code is { Domain: ModId, Path: "playercorpse" };

    /// <summary>The id an entity's rows have: its own, or a corpse's lasting one, whatever entity it is at the time.</summary>
    public static long IdOf(Entity entity)
        => IsCorpse(entity) && entity.WatchedAttributes.GetString("corpseId") is { Length: > 0 } id ? IdOf(id) : entity.EntityId;

    /// <summary>A lasting id made from Dead's corpse id. Negative, which the game's entity ids never are.</summary>
    internal static long IdOf(string corpseId)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in corpseId) h = unchecked((h ^ c) * 1099511628211UL);
        return unchecked((long)(h | 0x8000000000000000UL));
    }

    /// <summary>Which corpse, and whose, on a row about an entity; nothing for any other entity.</summary>
    public static void AddCorpse(AuditRecord rec, Entity entity)
    {
        if (!IsCorpse(entity)) return;
        AddCorpse(rec, entity.WatchedAttributes.GetString("corpseId"), entity.WatchedAttributes.GetString("ownerName"));
    }

    private static void AddCorpse(AuditRecord rec, string? corpseId, string? owner)
    {
        if (!string.IsNullOrEmpty(corpseId)) rec.WithData("entityid", IdOf(corpseId)).WithData(CorpseKey, corpseId);
        if (!string.IsNullOrEmpty(owner)) rec.WithData(OwnerKey, owner);
    }

    /// <summary>The player is dead, but Dead waits with the corpse (they can still be revived): what they carry stays on them until then.</summary>
    public static bool IsPending(EntityPlayer entity) => On && !entity.Alive && entity.WatchedAttributes.GetBool("deadPending");

    private static AuditRecord Row(string action, Entity corpse)
    {
        var rec = AuditRecord.Create(action).At(corpse).WithTarget(CorpseCode);
        AddCorpse(rec, corpse);
        return rec;
    }

    /// <summary>Adds everything in the corpse: worn, carried, its bags and what is in them.</summary>
    private void AddContents(AuditRecord rec, Entity corpse)
    {
        var behavior = contentsType == null ? null : corpse.SidedProperties?.Behaviors?.FirstOrDefault(contentsType.IsInstanceOfType);
        if (behavior == null) return;
        foreach (var p in inventories) rec.Contents(p?.GetValue(behavior) as IInventory);
    }

    /// <summary>
    /// What came out of a corpse and went to a player, less what fell on the ground instead (it didn't fit): the first
    /// become Taken, the second stay Contents.
    /// </summary>
    internal static void SplitLoot(AuditRecord rec, List<AuditStackData> fallen)
    {
        var left = fallen.Select(s => (Fp: StackFingerprint.FromBytes(s.Bytes, (int)s.Class, s.Code), Qty: s.Quantity)).ToList();
        var taken = new List<AuditStackData>();
        foreach (var s in rec.Stacks.Where(s => s.Role == AuditStackRole.Contents).ToList())
        {
            long? fp = StackFingerprint.FromBytes(s.Bytes, (int)s.Class, s.Code);
            int fell = 0;
            for (int i = 0; i < left.Count && fell < s.Quantity; i++)
            {
                if (left[i].Fp != fp || left[i].Qty <= 0) continue;
                int n = Math.Min(left[i].Qty, s.Quantity - fell);
                left[i] = (left[i].Fp, left[i].Qty - n);
                fell += n;
            }
            if (fell == s.Quantity) continue;
            if (fell == 0)
            {
                s.Role = AuditStackRole.Taken;
                continue;
            }
            taken.Add(new AuditStackData { Role = AuditStackRole.Taken, Class = s.Class, Code = s.Code, Quantity = s.Quantity - fell, Bytes = Resized(s.Bytes, s.Quantity - fell), SearchText = s.SearchText });
            s.Quantity = fell;
            s.Bytes = Resized(s.Bytes, fell);
        }
        rec.Stacks.AddRange(taken);
        rec.Qty(rec.Stacks.Where(s => s.Role == AuditStackRole.Taken).Sum(s => s.Quantity));
    }

    /// <summary>The stored stack with another count.</summary>
    private static byte[] Resized(byte[] bytes, int size)
    {
        if (bytes.Length == 0) return bytes;
        try { return new ItemStack(bytes) { StackSize = size }.ToBytes(); }
        catch (Exception) { return bytes; }
    }

    /// <summary>The fallen stacks, with what is in a fallen bag (listed apart in a corpse).</summary>
    private List<AuditStackData> WithBagContents(List<ItemStack> stacks)
    {
        var list = AuditRecord.Create(AuditActions.DeadLootAll);
        foreach (var s in stacks)
        {
            list.Stack(AuditStackRole.Contents, s);
            CaptureCarryOn.AddBackpack(list, s, AuditStackRole.Contents, sapi.World);
        }
        return list.Stacks;
    }

    private static string Key(BlockPos pos) => $"{pos.X},{pos.Y},{pos.Z},{pos.dimension}";

    #endregion

    #region Patches

    /// <summary>A scope around a method whose rows its postfix (or the methods it calls) records.</summary>
    public static void BeginPrefix(object __instance, out State __state) => __state = Begin(ServerSide(__instance));

    public static void SpawnCorpsePostfix(IServerPlayer player, Entity? __result, State __state) => Guard(__state, self =>
    {
        // A dying player's corpse made by /dead create: that row has it (CreatePostfix)
        if (__result == null || scope?.Admin != null) return;
        var contents = AuditRecord.Create(AuditActions.DeadCorpse);
        self.AddContents(contents, __result);
        if (CaptureEntities.Instance?.TakeDeath(player.PlayerUID) is { } death)
        {
            WithCorpse(death, contents.Stacks);
            AddCorpse(death, __result);
            self.log.Record(death);
            return;
        }
        var rec = Row(AuditActions.DeadCorpse, __result).By(player);
        foreach (var s in contents.Stacks)
        {
            s.Role = AuditStackRole.Put;
            rec.Stack(s);
        }
        self.log.Record(rec);
    });

    /// <summary>The death row with what went into the corpse as Put, and what the player kept as Other.</summary>
    internal static void WithCorpse(AuditRecord death, List<AuditStackData> corpse)
    {
        int kept = 0;
        var left = corpse.Select(s => (Stack: s, Fp: StackFingerprint.FromBytes(s.Bytes, (int)s.Class, s.Code))).ToList();
        foreach (var s in death.Stacks)
        {
            if (s.Role != AuditStackRole.Contents) continue;
            long? fp = StackFingerprint.FromBytes(s.Bytes, (int)s.Class, s.Code);
            int i = left.FindIndex(l => l.Fp == fp && l.Stack.Quantity == s.Quantity);
            if (i < 0) i = left.FindIndex(l => l.Fp == fp);
            if (i >= 0)
            {
                left.RemoveAt(i);
                s.Role = AuditStackRole.Put;
                continue;
            }
            s.Role = AuditStackRole.Other;
            kept++;
        }
        // In the corpse, but not with the player as they died
        foreach (var (s, _) in left)
        {
            s.Role = AuditStackRole.Put;
            death.Stack(s);
        }
        if (kept > 0) death.WithData("kept", kept);
    }

    public static void ContentsPacketPostfix(EntityBehavior __instance, IServerPlayer player, int packetid, ref EnumHandling handled, State __state)
    {
        // Handled only when the player was allowed to
        if (packetid != PacketOpen || handled == EnumHandling.PassThrough) return;
        Guard(__state, self => self.log.Record(Row(AuditActions.ContainerOpen, __instance.entity).By(player)));
    }

    public static void LootAllPrefix(EntityBehavior __instance, out State __state)
    {
        var state = __state = Begin(ServerSide(__instance));
        Guard(state, self => self.AddContents(state.Held = Row(AuditActions.DeadLootAll, __instance.entity), __instance.entity));
    }

    public static void LootAllPostfix(IServerPlayer player, State __state) => Guard(__state, self => self.RecordLoot(player, __state));

    /// <summary>What a player got out of a corpse, by looting all of it or returned by an admin (/dead return).</summary>
    private void RecordLoot(IServerPlayer player, State state)
    {
        if (state.Held is not { } rec) return;
        SplitLoot(rec, WithBagContents(FallenSince(state)));
        if (scope?.Admin is { } admin)
        {
            // The items come to the player, not the player to the corpse
            rec.Action = AuditActions.DeadReturn;
            rec.WithData("by", admin);
            if (rec.HasPosition) rec.WithData("from", Key(new BlockPos(rec.X, rec.Y, rec.Z, rec.Dimension)));
            rec.At(player.Entity);
        }
        else if (rec.Stacks.Count == 0) return;
        log.Record(rec.By(player));
    }

    public static void PlacePrefix(EntityBehavior __instance, out State __state)
    {
        __state = Begin(ServerSide(__instance));
        if (!__state.Began) return;
        scope!.Placing = true;
        Read(__instance.entity, __state);
    }

    private static void Read(Entity corpse, State state)
    {
        state.Hanging = corpse.WatchedAttributes.GetBool("deadhanging");
        state.Stowed = corpse.WatchedAttributes.GetBool("deadstowed");
        state.Skinned = corpse.WatchedAttributes.GetBool("deadskinned");
        state.Alive = corpse.Alive;
    }

    private static AuditRecord Moved(string how, Entity corpse) => Row(AuditActions.DeadMove, corpse).WithData(AuditActions.HowKey, how);

    private static AuditRecord Placed(string how, Entity corpse, IServerPlayer player)
    {
        var rec = Moved(how, corpse).By(player);
        if (scope?.DraggedFrom is { } from) rec.WithData("from", Key(from));
        return rec;
    }

    public static void HangPostfix(EntityBehavior __instance, IServerPlayer player, BlockPos hookPos, State __state) => Guard(__state, self =>
    {
        if (__state.Hanging || !__instance.entity.WatchedAttributes.GetBool("deadhanging")) return;
        self.log.Record(Placed(AuditActions.HungUp, __instance.entity, player).At(hookPos));
    });

    public static void StowPostfix(EntityBehavior __instance, IServerPlayer player, Entity mount, State __state) => Guard(__state, self =>
    {
        if (__state.Stowed || !__instance.entity.WatchedAttributes.GetBool("deadstowed")) return;
        self.log.Record(Placed(AuditActions.Stowed, __instance.entity, player).At(mount).WithData("mount", mount.Code));
    });

    public static void HangPacketPrefix(EntityBehavior __instance, int packetid, out State __state)
    {
        __state = Begin(ServerSide(__instance));
        if (!__state.Began) return;
        scope!.Butchering = packetid is PacketQuarter or PacketHarvest;
        Read(__instance.entity, __state);
    }

    public static void HangPacketPostfix(EntityBehavior __instance, IServerPlayer player, int packetid, State __state) => Guard(__state, self =>
    {
        // Dead returns early when the player may not or can't: only what changed on the corpse tells that it happened
        var corpse = __instance.entity;
        var now = new State();
        Read(corpse, now);
        string? stage = __state.Alive && !now.Alive && packetid is PacketQuarter or PacketHarvest ? packetid == PacketQuarter ? AuditActions.Quartered : AuditActions.Harvested
            : !__state.Skinned && now.Skinned ? AuditActions.Skinned
            : null;
        string? how = stage != null ? null
            : __state.Hanging && !now.Hanging && packetid == PacketTakeDown ? AuditActions.TakenDown
            : __state.Stowed && !now.Stowed ? AuditActions.Unloaded
            : null;
        if (stage == null && how == null) return;
        var rec = (how != null ? Moved(how, corpse) : Row(AuditActions.DeadButcher, corpse).WithData(AuditActions.StageKey, stage!)).By(player);
        if (stage != null)
        {
            foreach (var s in FallenSince(__state)) rec.Stack(AuditStackRole.MadeOnGround, s);
        }
        self.log.Record(rec);
    });

    public static void CarvePrefix(EntityBehavior __instance, out State __state)
    {
        __state = Begin(ServerSide(__instance));
        if (__state.Began) __state.Carving = __instance.entity.WatchedAttributes.GetString("deadcarving") ?? "";
    }

    public static void CarvePostfix(EntityBehavior __instance, IServerPlayer player, State __state) => Guard(__state, self =>
    {
        string text = __instance.entity.WatchedAttributes.GetString("deadcarving") ?? "";
        if (text == __state.Carving) return;
        self.log.Record(Row(AuditActions.DeadCarve, __instance.entity).By(player).WithText(text));
    });

    public static void BeginDragPostfix(EntityBehavior __instance, Entity target)
    {
        try
        {
            if (!On || Instance is not { } self || !ServerSide(__instance) || !IsCorpse(target)) return;
            long dragger = __instance.entity.EntityId;
            if (target.WatchedAttributes.GetLong("draggerId") != dragger || !target.WatchedAttributes.GetBool("dragged")) return;
            self.drags.TryAdd(dragger, (target, target.Pos.AsBlockPos));
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>Every way a drag ends: let go, hands full, exhausted, left the game. A row when the corpse was moved.</summary>
    public static void EndDragPrefix(EntityBehavior __instance)
    {
        try
        {
            if (Instance is not { } self || !ServerSide(__instance) || !self.drags.Remove(__instance.entity.EntityId, out var drag)) return;
            if (scope is { Placing: true } s)
            {
                s.DraggedFrom = drag.From;
                return;
            }
            if (!On || drag.Corpse.Pos.AsBlockPos.Equals(drag.From)) return;
            if (__instance.entity is not EntityPlayer ep) return;
            self.log.Record(Moved(AuditActions.Dragged, drag.Corpse).By(ep.Player).WithData("from", Key(drag.From)));
        }
        catch (Exception e) { Fail(e); }
    }

    public static void DecayPrefix(EntityBehavior __instance, out State __state)
    {
        var state = __state = Begin(ServerSide(__instance));
        Guard(state, self =>
        {
            state.Alive = __instance.entity.Alive;
            if (!state.Alive || scope!.Butchering) return;
            self.AddContents(state.Held = Row(AuditActions.DeadExpire, __instance.entity), __instance.entity);
        });
    }

    public static void DecayPostfix(EntityBehavior __instance, State __state) => Guard(__state, self =>
    {
        if (__state.Held is { } rec && !__instance.entity.Alive) self.log.Record(rec);
    });

    /// <summary>A /dead command: the rows made in it say who ran it.</summary>
    public static void CommandPrefix(TextCommandCallingArgs args, out State __state)
    {
        __state = Begin(true);
        if (__state.Began) scope!.Admin = args?.Caller?.GetName() ?? "?";
    }

    public static void CreatePostfix(IServerPlayer player, Entity? __result, State __state) => Guard(__state, self =>
    {
        if (__result == null) return;
        // The player died just now: this row has what went into the corpse, not their death row
        if (player.PlayerUID != null && CaptureEntities.Instance?.TakeDeath(player.PlayerUID) is { } death) self.log.Record(CaptureEntities.CorpseLater(death));
        var owner = __result.WatchedAttributes;
        var rec = Row(AuditActions.DeadCreate, __result).By(player.PlayerUID ?? owner.GetString("ownerUID"), player.PlayerName ?? owner.GetString("ownerName"));
        self.AddContents(rec, __result);
        foreach (var s in rec.Stacks) s.Role = AuditStackRole.Put;
        if (scope?.Admin is { } admin) rec.WithData("by", admin);
        self.log.Record(rec);
    });

    /// <summary>An unloaded or rotted corpse: its items are handed out from what Dead stored of it.</summary>
    public static void SnapshotPrefix(object record, out State __state)
    {
        var state = __state = Begin(true);
        Guard(state, self =>
        {
            var t = Traverse.Create(record);
            var rec = state.Held = AuditRecord.Create(AuditActions.DeadReturn).WithTarget(CorpseCode)
                .At(t.Field("X").GetValue<int>(), t.Field("Y").GetValue<int>(), t.Field("Z").GetValue<int>(), t.Field("Dim").GetValue<int>());
            AddCorpse(rec, t.Field("CorpseId").GetValue<string>(), t.Field("OwnerName").GetValue<string>());
            if (t.Field("Data").GetValue<byte[]>() is not { Length: > 0 } bytes) return;
            var tree = TreeAttribute.CreateFromBytes(bytes);
            foreach (string key in new[] { tree.HasAttribute("seraphinventory") ? "seraphinventory" : "wearablesInv", "deadarmorInv", "deadbackpackInv", "deadlooseInv" })
            {
                if (tree.GetTreeAttribute(key)?.GetTreeAttribute("slots") is not { } slots) continue;
                foreach (var slot in slots)
                {
                    if (slot.Value is not ItemstackAttribute { value: { } stack } || !stack.ResolveBlockOrItem(self.sapi.World)) continue;
                    rec.Stack(AuditStackRole.Contents, stack);
                    CaptureCarryOn.AddBackpack(rec, stack, AuditStackRole.Contents, self.sapi.World);
                }
            }
        });
    }

    public static void SnapshotPostfix(IServerPlayer target, State __state) => Guard(__state, self => self.RecordLoot(target, __state));

    #endregion

    public void Dispose()
    {
        sapi.Event.OnEntitySpawn -= OnEntitySpawn;
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// What players do with the Written Word mod (when it is installed), recorded as structured rows instead of its
/// "[writtenword] ..." log lines:
/// <list type="bullet">
/// <item>Sheets and books laid on a surface (its "sheets" pile) and taken back: "Put on ground" and "Took from
/// ground", like ground storage.</item>
/// <item>Sheets pinned to a wall (an entity) and taken back, and books put on and taken off a lectern: "Put on
/// wall"/"Took off wall" (the wall sheet by its entity id) and "Put on lectern"/"Took off lectern".</item>
/// <item>A pile or lectern broken by a player: its sheets or book are the contents of the "Broke block" row. A wall
/// sheet knocked down, or anything that lost its support or was broken without a player, is a
/// <see cref="AuditActions.WrittenWordDrop"/> row, and a sheet that wore away outdoors a
/// <see cref="AuditActions.WrittenWordWear"/> row.</item>
/// <item>Writing and signing (<see cref="AuditActions.WrittenWordWrite"/>):
/// one row per save, with the written items as they are afterwards. Transcribing
/// (<see cref="AuditActions.WrittenWordTranscribe"/>): the blank used up, the copies made and the source.</item>
/// <item>A book cut into sheets in the crafting grid is the craft row; the sheets Written Word hands out beyond the
/// first stack are added to it.</item>
/// </list>
/// <para>
/// Written Word's types are never referenced at compile time: its methods are found by name and patched, so this mod
/// loads the same with or without it. Each patched method runs in a scope: Written Word's own audit lines logged in it
/// are left out (<see cref="Suppressing"/>), and a method that is not found (another Written Word version) keeps its
/// line as a "Mod audit line" row.
/// </para>
/// </summary>
internal sealed class CaptureWrittenWord : IDisposable
{
    public const string ModId = "writtenword";

    private const string SheetsType = "WrittenWord.BlockEntitySheets";
    private const string WallSheetType = "WrittenWord.EntityWallSheet";
    private const string LecternType = "WrittenWord.BlockEntityLectern";
    private const string SessionType = "WrittenWord.WritingSession";
    private const string ParchmentStackType = "WrittenWord.ItemParchmentStack";
    private const string SheetTextType = "WrittenWord.SheetText";
    private const string SheetEntryType = "WrittenWord.SheetEntry";

    /// <summary>The entity a sheet pinned to a wall is (its rows' target).</summary>
    public const string WallSheetCode = "writtenword:wallsheet";

    internal static CaptureWrittenWord? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private int patched, missing;

    // Written Word's members, read by reflection
    private FieldInfo? sheetsEntries, entryStack;
    private PropertyInfo? wallEntry, lecternBook;
    private MethodInfo? title;
    private Type? sheetsType, lecternType;

    /// <summary>A write, sign or transcription in the open scope: turned into rows when the scope ends.</summary>
    private sealed class Edit
    {
        public IPlayer Player = null!;
        public EditKind Kind;
        /// <summary>The written or signed item (live: serialized when the scope ends, so a sign after a write shows).</summary>
        public ItemStack? Stack;
        public BlockPos? At;
        public string? Sketches;
        public string? SignedAs;
        /// <summary>A transcription: the copy made (as it was handed over) and what was copied.</summary>
        public ItemStack? Copy, Source;
    }

    private enum EditKind { Write, Sign, Transcribe }

    /// <summary>One patched Written Word method and those it calls.</summary>
    private sealed class Scope
    {
        public int Depth = 1;
        /// <summary>Written Word's lines logged in it are left out: a structured row records the action.</summary>
        public bool Suppress = true;
        /// <summary>Stacks Written Word gave the player (or dropped at their feet) in it, cloned before they were given.</summary>
        public readonly List<ItemStack> Given = new();
        public readonly List<Edit> Edits = new();
        /// <summary>Entities spawned in it (the wall sheet placed).</summary>
        public List<Entity>? Spawned;
        /// <summary>A book cut into sheets: what is given goes to the craft row.</summary>
        public bool Cutting;
    }

    /// <summary>What a patch keeps from its prefix to its postfix and finalizer.</summary>
    public sealed class State
    {
        public bool Began;
        public ItemStack? Stack;
        public bool Flag;
        public int GivenFrom;
        /// <summary>A pile's entries before the method (live objects).</summary>
        public List<object>? Entries;
    }

    [ThreadStatic] private static Scope? scope;

    /// <summary>True while a patched Written Word method runs on this thread: its audit lines are recorded as rows.</summary>
    internal static bool Suppressing => scope?.Suppress == true;

    /// <summary>One of Written Word's methods is running: what it writes gets its own row.</summary>
    internal static bool InScope => scope != null;

    public static bool Present(ICoreAPI api) => api.ModLoader.IsModEnabled(ModId);

    public CaptureWrittenWord(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;

        sheetsType = AccessTools.TypeByName(SheetsType);
        lecternType = AccessTools.TypeByName(LecternType);
        Type? wall = AccessTools.TypeByName(WallSheetType);
        Type? session = AccessTools.TypeByName(SessionType);
        Type? parchment = AccessTools.TypeByName(ParchmentStackType);
        Type? entry = AccessTools.TypeByName(SheetEntryType);
        if (sheetsType != null) sheetsEntries = AccessTools.Field(sheetsType, "entries");
        if (entry != null) entryStack = AccessTools.Field(entry, "Stack");
        if (wall != null) wallEntry = AccessTools.Property(wall, "Entry");
        if (lecternType != null) lecternBook = AccessTools.Property(lecternType, "Book");
        Type? text = AccessTools.TypeByName(SheetTextType);
        if (text != null) title = AccessTools.Method(text, "Title", new[] { typeof(ItemStack) });

        sapi.Event.OnEntitySpawn += OnEntitySpawn;

        // Sheets laid on a surface
        Patch(harmony, Method(sheetsType, "TryAdd", ("player", typeof(IPlayer)), ("slot", typeof(ItemSlot))),
            nameof(SheetsAddPrefix), nameof(SheetsAddPostfix), "laying sheets down");
        Patch(harmony, Method(sheetsType, "TryTake", ("player", typeof(IPlayer)), ("wholePile", typeof(bool))),
            nameof(BeginPrefix), nameof(SheetsTakePostfix), "taking sheets back");
        Patch(harmony, Method(sheetsType, "OnBlockBroken", ("byPlayer", typeof(IPlayer))),
            nameof(BlockBrokenPrefix), null, "breaking sheet piles");
        // Called by itself only when the pile lost its support (taking and breaking are patched above)
        Patch(harmony, Method(sheetsType, "AuditRemoved", ("action", typeof(string)), ("removed", null)),
            nameof(SheetsRemovedPrefix), null, "sheets falling off");
        Patch(harmony, Method(sheetsType, "RemoveWornOut"), nameof(SheetsWearPrefix), nameof(SheetsWearPostfix), "sheets wearing away");

        // Sheets pinned to a wall
        Patch(harmony, Method(wall, "TryPlace", ("world", typeof(IWorldAccessor)), ("player", typeof(IPlayer)), ("slot", typeof(ItemSlot)), ("cell", typeof(BlockPos))),
            nameof(WallPlacePrefix), nameof(WallPlacePostfix), "pinning sheets to walls");
        Patch(harmony, Method(wall, "TryTake", ("player", typeof(IPlayer))), nameof(BeginPrefix), nameof(WallTakePostfix), "taking sheets off walls");
        Patch(harmony, Method(wall, "OnHit", ("player", typeof(IPlayer))), nameof(WallHitPrefix), nameof(WallHitPostfix), "knocking sheets off walls");
        // Called by itself only when the wall sheet lost its support (taking and knocking off are patched above)
        Patch(harmony, Method(wall, "AuditRemoved", ("action", typeof(string))), nameof(WallRemovedPrefix), null, "wall sheets falling off");
        Patch(harmony, Method(wall, "WearAway", ("stack", typeof(ItemStack))), nameof(WallWearPrefix), null, "wall sheets wearing away");

        // Lecterns
        Patch(harmony, Method(lecternType, "TryPut", ("player", typeof(IPlayer)), ("slot", typeof(ItemSlot))),
            nameof(LecternPutPrefix), nameof(LecternPutPostfix), "putting books on lecterns");
        Patch(harmony, Method(lecternType, "TryTake", ("player", typeof(IPlayer))), nameof(BeginPrefix), nameof(LecternTakePostfix), "taking books off lecterns");
        Patch(harmony, Method(lecternType, "OnBlockBroken", ("byPlayer", typeof(IPlayer))), nameof(BlockBrokenPrefix), null, "breaking lecterns");

        // Writing, signing and transcribing: one save is one row
        foreach (string outer in new[] { "ApplySheet", "ApplySheets", "ApplyBook", "CoSign", "Transcribe", "TranscribeBook" })
        {
            foreach (var m in session == null ? Enumerable.Empty<MethodInfo>() : AccessTools.GetDeclaredMethods(session).Where(m => m.Name == outer))
            {
                Patch(harmony, m, nameof(BeginPrefix), null, "writing (" + outer + ")");
            }
        }
        Patch(harmony, Method(session, "AuditWrite", ("player", typeof(IPlayer)), ("stack", typeof(ItemStack)), ("at", typeof(BlockPos)), ("sketches", typeof(string))),
            nameof(WritePrefix), null, "writing");
        Patch(harmony, Method(session, "SignAndAudit", ("player", typeof(IPlayer)), ("stack", typeof(ItemStack)), ("at", typeof(BlockPos))),
            nameof(BeginPrefix), nameof(SignPostfix), "signing");
        Patch(harmony, Method(session, "Deliver", ("player", typeof(IPlayer)), ("copy", typeof(ItemStack)), ("source", typeof(ItemStack))),
            nameof(BeginPrefix), nameof(DeliverPostfix), "transcribing");
        // What Written Word hands the player
        Patch(harmony, Method(session, "GiveOrDrop", ("player", typeof(IPlayer)), ("stack", typeof(ItemStack))), nameof(GivePrefix), null, "giving items", finalizer: null);

        // A book cut into sheets in the crafting grid
        Patch(harmony, Method(parchment, "ConsumeCraftingIngredients", ("slots", typeof(ItemSlot[])), ("outputSlot", typeof(ItemSlot))),
            nameof(CutPrefix), null, "cutting books into sheets");

        sapi.Logger.Debug("[auditmanager] Recording Written Word natively: {0} of {1} methods patched.", patched, patched + missing);
    }

    #region Setup

    private static MethodInfo? Method(Type? type, string name, params (string Name, Type? Type)[] wanted)
    {
        if (type == null) return null;
        return AccessTools.GetDeclaredMethods(type).Where(m => m.Name == name && HasParams(m, wanted))
            .OrderByDescending(m => m.GetParameters().Length).FirstOrDefault();
    }

    private static bool HasParams(MethodInfo m, params (string Name, Type? Type)[] wanted)
    {
        var ps = m.GetParameters();
        return wanted.All(w => ps.Any(p => p.Name == w.Name && (w.Type == null || p.ParameterType == w.Type)));
    }

    private void Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string what, string? finalizer = nameof(Finalizer))
    {
        if (target == null)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Written Word is installed but its method for {0} was not found (another Written Word version?); "
                + "that action is recorded from Written Word's log line only.", what);
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureWrittenWord), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(CaptureWrittenWord), postfix),
                finalizer: prefix == null || finalizer == null ? null : new HarmonyMethod(typeof(CaptureWrittenWord), finalizer));
            patched++;
        }
        catch (Exception e)
        {
            missing++;
            sapi.Logger.Warning("[auditmanager] Could not patch Written Word for {0}: {1}", what, e.Message);
        }
    }

    #endregion

    #region Scopes

    private static bool On => Instance is { } self && self.config.CaptureWrittenWord;

    /// <summary>Opens a scope (or goes one deeper into the open one). Only on the server: in singleplayer the client runs the same code.</summary>
    private static State Begin(bool server)
    {
        var state = new State();
        if (!server || !On) return state;
        if (scope != null) scope.Depth++;
        else scope = new Scope();
        state.Began = true;
        state.GivenFrom = scope.Given.Count;
        return state;
    }

    public static void Finalizer(State __state)
    {
        if (__state?.Began != true || scope is not { } s || --s.Depth > 0) return;
        scope = null;
        try
        {
            Instance?.Flush(s);
        }
        catch (Exception e)
        {
            Instance?.sapi.Logger.Debug("[auditmanager] Written Word record failed: {0}", e.Message);
        }
    }

    private static bool IsServer(ICoreAPI? api) => api?.Side == EnumAppSide.Server;

    /// <summary>The stacks given to the player since the patch began.</summary>
    private static List<ItemStack> GivenSince(State state)
        => scope is { } s && state.Began ? s.Given.Skip(state.GivenFrom).ToList() : new List<ItemStack>();

    private void OnEntitySpawn(Entity entity)
    {
        if (scope?.Spawned is { } spawned && entity is not EntityItem) spawned.Add(entity);
    }

    #endregion

    #region Patches

    /// <summary>A capture that failed: logged, and Written Word's action goes on as if it weren't recorded.</summary>
    private static void Fail(Exception e) => Instance?.sapi.Logger.Debug("[auditmanager] Written Word capture failed: {0}", e.Message);

    /// <summary>A scope around a method whose rows its postfix (or the methods it calls) records.</summary>
    public static void BeginPrefix(object __instance, out State __state)
    {
        __state = Begin(ServerSide(__instance));
    }

    /// <summary>The method runs on the server: a block entity's or entity's api, or (for the writing session) always, as only the server audits.</summary>
    private static bool ServerSide(object? instance) => instance switch
    {
        BlockEntity be => IsServer(be.Api),
        Entity e => IsServer(e.Api),
        _ => Instance?.sapi != null,
    };

    public static void SheetsAddPrefix(BlockEntity __instance, ItemSlot slot, out State __state)
    {
        __state = Begin(IsServer(__instance.Api));
        try
        {
            if (!__state.Began) return;
            __state.Stack = One(slot?.Itemstack);
            __state.Flag = Instance!.Entries(__instance).Count == 0;
        }
        catch (Exception e) { Fail(e); }
    }

    public static void SheetsAddPostfix(BlockEntity __instance, IPlayer player, bool __result, State __state)
    {
        try
        {
            if (!__result || !__state.Began || __state.Stack == null || Instance is not { } self) return;
            var rec = AuditRecord.Create(AuditActions.GroundPut).By(player).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString())
                .Stack(AuditStackRole.Put, __state.Stack).Qty(1);
            if (__state.Flag) rec.WithData("new", "true");
            self.Title(rec, __state.Stack);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void SheetsTakePostfix(BlockEntity __instance, IPlayer player, bool __result, State __state)
    {
        try
        {
            if (!__result || !__state.Began || Instance is not { } self) return;
            var given = GivenSince(__state);
            if (given.Count == 0) return;
            var rec = AuditRecord.Create(AuditActions.GroundTake).By(player).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString());
            foreach (var s in given) rec.Stack(AuditStackRole.Taken, s);
            rec.Qty(given.Sum(s => s.StackSize));
            if (self.Entries(__instance).Count == 0) rec.WithData("became", "game:air");
            if (given.Count == 1) self.Title(rec, given[0]);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>
    /// A pile or lectern broken: by a player, its "Broke block" row lists what it held (<see cref="AddHeld"/>);
    /// otherwise what it held dropped, on a row of its own.
    /// </summary>
    public static void BlockBrokenPrefix(BlockEntity __instance, IPlayer? byPlayer, out State __state)
    {
        __state = Begin(IsServer(__instance.Api));
        try
        {
            if (!__state.Began || Instance is not { } self) return;
            if (byPlayer != null && self.config.CaptureBlocks) return;
            var held = self.Held(__instance);
            if (held.Count == 0) return;
            var rec = AuditRecord.Create(AuditActions.WrittenWordDrop).By(byPlayer).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString())
                .WithData("cause", "broken");
            foreach (var s in held) rec.Stack(AuditStackRole.Contents, s);
            if (held.Count == 1) self.Title(rec, held[0]);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>Outside a take or break: the pile lost its support and its sheets fell.</summary>
    public static void SheetsRemovedPrefix(BlockEntity __instance, IEnumerable removed, out State __state)
    {
        __state = new State();
        try
        {
            if (scope != null || !IsServer(__instance.Api) || !On || Instance is not { } self) return;
            var stacks = removed.Cast<object>().Select(self.StackOf).OfType<ItemStack>().Select(s => s.Clone()).ToList();
            if (stacks.Count == 0) return;
            // Its line is logged in this method: this row replaces it
            __state = Begin(true);
            var rec = AuditRecord.Create(AuditActions.WrittenWordDrop).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString())
                .WithData("cause", "support");
            foreach (var s in stacks) rec.Stack(AuditStackRole.Contents, s);
            if (stacks.Count == 1) self.Title(rec, stacks[0]);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void SheetsWearPrefix(BlockEntity __instance, out State __state)
    {
        __state = Begin(IsServer(__instance.Api));
        try
        {
            if (!__state.Began || Instance is not { } self) return;
            // Which sheets wore away is only known after: keep the live entries
            __state.Entries = self.Entries(__instance);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void SheetsWearPostfix(BlockEntity __instance, bool __result, State __state)
    {
        try
        {
            if (!__result || !__state.Began || __state.Entries is not { } before || Instance is not { } self) return;
            var now = new HashSet<object>(self.Entries(__instance), ReferenceEqualityComparer.Instance);
            var gone = before.Where(e => !now.Contains(e)).Select(self.StackOf).OfType<ItemStack>().ToList();
            if (gone.Count == 0) return;
            var rec = AuditRecord.Create(AuditActions.WrittenWordWear).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString());
            foreach (var s in gone) rec.Stack(AuditStackRole.Consumed, s);
            if (gone.Count == 1) self.Title(rec, gone[0]);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void WallPlacePrefix(IWorldAccessor world, ItemSlot slot, out State __state)
    {
        __state = Begin(world?.Side == EnumAppSide.Server);
        try
        {
            if (!__state.Began) return;
            __state.Stack = One(slot?.Itemstack);
            scope!.Spawned ??= new List<Entity>();
        }
        catch (Exception e) { Fail(e); }
    }

    public static void WallPlacePostfix(IPlayer player, BlockPos cell, bool __result, State __state)
    {
        try
        {
            if (!__result || !__state.Began || __state.Stack == null || Instance is not { } self) return;
            var rec = AuditRecord.Create(AuditActions.WrittenWordWallPut).By(player).At(cell).WithTarget(WallSheetCode)
                .Stack(AuditStackRole.Put, __state.Stack).Qty(1);
            if (scope?.Spawned?.LastOrDefault(e => e.Code?.ToString() == WallSheetCode) is { } entity)
            {
                rec.WithData("entityid", entity.EntityId);
            }
            self.Title(rec, __state.Stack);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void WallTakePostfix(Entity __instance, IPlayer player, State __state)
    {
        try
        {
            if (!__state.Began || Instance is not { } self) return;
            var given = GivenSince(__state);
            if (given.Count == 0) return;
            var rec = AuditRecord.Create(AuditActions.WrittenWordWallTake).By(player).At(Cell(__instance)).WithTarget(WallSheetCode)
                .WithData("entityid", __instance.EntityId).WithData("became", "game:air");
            foreach (var s in given) rec.Stack(AuditStackRole.Taken, s);
            rec.Qty(given.Sum(s => s.StackSize));
            if (given.Count == 1) self.Title(rec, given[0]);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void WallHitPrefix(Entity __instance, out State __state)
    {
        __state = Begin(IsServer(__instance.Api));
        try
        {
            if (!__state.Began || Instance is not { } self) return;
            __state.Stack = self.WallStack(__instance)?.Clone();
            __state.Flag = __instance.Alive;
        }
        catch (Exception e) { Fail(e); }
    }

    public static void WallHitPostfix(Entity __instance, IPlayer player, State __state)
    {
        try
        {
            // Knocked off on the fourth hit: the entity is gone and the sheet dropped
            if (!__state.Began || !__state.Flag || __instance.Alive || __state.Stack == null || Instance is not { } self) return;
            var rec = AuditRecord.Create(AuditActions.WrittenWordDrop).By(player).At(Cell(__instance)).WithTarget(WallSheetCode)
                .WithData("entityid", __instance.EntityId).WithData("cause", "broken")
                .Stack(AuditStackRole.Contents, __state.Stack);
            self.Title(rec, __state.Stack);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    /// <summary>Outside a take or a knock-off: the wall sheet lost its support and fell.</summary>
    public static void WallRemovedPrefix(Entity __instance, out State __state)
    {
        __state = new State();
        try
        {
            if (scope != null || !IsServer(__instance.Api) || !On || Instance is not { } self) return;
            if (self.WallStack(__instance) is not { } stack) return;
            __state = Begin(true);
            var rec = AuditRecord.Create(AuditActions.WrittenWordDrop).At(Cell(__instance)).WithTarget(WallSheetCode)
                .WithData("entityid", __instance.EntityId).WithData("cause", "support")
                .Stack(AuditStackRole.Contents, stack);
            self.Title(rec, stack);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void WallWearPrefix(Entity __instance, ItemStack stack, out State __state)
    {
        __state = Begin(IsServer(__instance.Api));
        try
        {
            if (!__state.Began || stack == null || Instance is not { } self) return;
            var rec = AuditRecord.Create(AuditActions.WrittenWordWear).At(Cell(__instance)).WithTarget(WallSheetCode)
                .WithData("entityid", __instance.EntityId).Stack(AuditStackRole.Consumed, stack);
            self.Title(rec, stack);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void LecternPutPrefix(BlockEntity __instance, ItemSlot slot, out State __state)
    {
        __state = Begin(IsServer(__instance.Api));
        try
        {
            if (__state.Began) __state.Stack = One(slot?.Itemstack);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void LecternPutPostfix(BlockEntity __instance, IPlayer player, bool __result, State __state)
    {
        try
        {
            if (!__result || !__state.Began || __state.Stack == null || Instance is not { } self) return;
            var rec = AuditRecord.Create(AuditActions.InventoryPut).By(player).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString())
                .Stack(AuditStackRole.Put, __state.Stack).Qty(1);
            self.AddContainer(rec, __instance);
            self.Title(rec, __state.Stack);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void LecternTakePostfix(BlockEntity __instance, IPlayer player, bool __result, State __state)
    {
        try
        {
            if (!__result || !__state.Began || Instance is not { } self) return;
            var given = GivenSince(__state);
            if (given.Count == 0) return;
            var rec = AuditRecord.Create(AuditActions.InventoryTake).By(player).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString());
            foreach (var s in given) rec.Stack(AuditStackRole.Taken, s);
            rec.Qty(given.Sum(s => s.StackSize));
            self.AddContainer(rec, __instance);
            if (given.Count == 1) self.Title(rec, given[0]);
            self.Record(rec);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void WritePrefix(IPlayer player, ItemStack stack, BlockPos? at, string sketches, out State __state)
    {
        __state = Begin(player is IServerPlayer);
        try
        {
            if (!__state.Began || stack == null) return;
            scope!.Edits.Add(new Edit { Player = player, Kind = EditKind.Write, Stack = stack, At = at?.Copy(), Sketches = sketches });
        }
        catch (Exception e) { Fail(e); }
    }

    public static void SignPostfix(IPlayer player, ItemStack stack, BlockPos? at, bool __result, State __state)
    {
        try
        {
            if (!__result || !__state.Began || stack == null || scope is not { } s) return;
            string? signedBy = stack.Attributes?.GetString("signedby");
            string? last = signedBy?.Split(", ").LastOrDefault();
            s.Edits.Add(new Edit { Player = player, Kind = EditKind.Sign, Stack = stack, At = at?.Copy(), SignedAs = last });
        }
        catch (Exception e) { Fail(e); }
    }

    public static void DeliverPostfix(IPlayer player, ItemStack source, State __state)
    {
        try
        {
            if (!__state.Began || player is not IServerPlayer || scope is not { } s) return;
            // The copy as it was handed over: it is marked as transcribed (and signed) in the method, so only then is it the player's item
            if (GivenSince(__state).FirstOrDefault() is not { } copy) return;
            s.Edits.Add(new Edit { Player = player, Kind = EditKind.Transcribe, Copy = copy, Source = source?.Clone() });
        }
        catch (Exception e) { Fail(e); }
    }

    public static void GivePrefix(ItemStack stack)
    {
        try
        {
            if (scope is not { } s || stack == null || stack.StackSize <= 0) return;
            var copy = stack.Clone();
            s.Given.Add(copy);
            // Sheets beyond the first parchment stack of a cut book: made by the same craft
            if (s.Cutting) CaptureCrafting.NoteCreated(copy);
        }
        catch (Exception e) { Fail(e); }
    }

    public static void CutPrefix(ItemSlot outputSlot, out State __state)
    {
        __state = Begin(IsServer((outputSlot?.Inventory as InventoryBase)?.Api));
        try
        {
            if (!__state.Began || scope!.Depth > 1) return;
            // The craft row records the cut: its line goes only when there is one
            scope.Cutting = CaptureCrafting.InCraft;
            scope.Suppress = scope.Cutting;
        }
        catch (Exception e) { Fail(e); }
    }

    #endregion

    #region Rows

    private void Record(AuditRecord rec)
    {
        try { log.Record(rec); }
        catch (Exception e) { sapi.Logger.Debug("[auditmanager] Written Word record failed: {0}", e.Message); }
    }

    /// <summary>The scope's writes, signs and transcriptions: one row per player.</summary>
    private void Flush(Scope s)
    {
        foreach (var group in s.Edits.GroupBy(e => e.Player))
        {
            var player = group.Key;
            var edits = group.ToList();
            var at = edits.Select(e => e.At).FirstOrDefault(p => p != null);

            var transcribed = edits.Where(e => e.Kind == EditKind.Transcribe).ToList();
            if (transcribed.Count > 0)
            {
                var first = transcribed[0];
                var rec = AuditRecord.Create(AuditActions.WrittenWordTranscribe).By(player);
                if (at != null) rec.At(at); else rec.At(player.Entity);
                rec.WithTarget(first.Copy!.Collectible?.Code?.ToString());
                foreach (var t in transcribed)
                {
                    rec.Stack(AuditStackRole.Created, t.Copy);
                    // The blank it was written on (blank paper has no attributes)
                    if (t.Copy!.Collectible != null) rec.Stack(AuditStackRole.Consumed, new ItemStack(t.Copy.Collectible));
                }
                rec.Stack(AuditStackRole.Other, first.Source, 1);
                rec.Qty(transcribed.Count);
                if (first.Source != null) Title(rec, first.Source);
                Record(rec);
            }

            var written = edits.Where(e => e.Kind != EditKind.Transcribe && e.Stack != null).ToList();
            if (written.Count == 0) continue;
            bool wrote = written.Any(e => e.Kind == EditKind.Write);
            var stacks = written.Select(e => e.Stack!).Distinct(ReferenceEqualityComparer.Instance).Cast<ItemStack>().ToList();
            var row = AuditRecord.Create(AuditActions.WrittenWordWrite).By(player);
            if (at != null) row.At(at); else row.At(player.Entity);
            row.WithTarget(stacks[0].Collectible?.Code?.ToString());
            foreach (var st in stacks) row.Stack(AuditStackRole.After, st, 1);
            if (stacks.Count > 1) row.Qty(stacks.Count);
            Title(row, stacks[0]);
            if (written.Count(e => e.Kind == EditKind.Write) == 1 && written.First(e => e.Kind == EditKind.Write).Sketches is { } sk
                && sk != "unchanged" && sk != "front none, back none") row.WithData("sketches", sk);
            if (written.LastOrDefault(e => e.Kind == EditKind.Sign)?.SignedAs is { Length: > 0 } signed) row.WithData("signed", signed);
            else if (!wrote) row.WithData("signed", "true");
            Record(row);
        }
    }

    private void Title(AuditRecord rec, ItemStack? stack)
    {
        if (stack == null || title == null) return;
        try
        {
            if (title.Invoke(null, new object[] { stack }) is string t && t.Length > 0) rec.WithData("title", t);
        }
        catch { /* untitled */ }
    }

    private void AddContainer(AuditRecord rec, BlockEntity be)
    {
        var block = be.Block;
        if (block == null || block.Id == 0) return;
        // Not its pick block: a lectern's is the book on it
        rec.Stack(AuditStackRole.Container, new ItemStack(block), 1);
    }

    private static ItemStack? One(ItemStack? stack)
    {
        if (stack == null || stack.StackSize <= 0) return null;
        var one = stack.Clone();
        one.StackSize = 1;
        return one;
    }

    private static BlockPos Cell(Entity entity) => entity.Pos.AsBlockPos;

    #endregion

    #region Written Word's data

    /// <summary>The sheet entries of a pile (live objects).</summary>
    private List<object> Entries(BlockEntity be)
    {
        if (sheetsEntries == null || sheetsType == null || !sheetsType.IsInstanceOfType(be)) return new List<object>();
        try { return (sheetsEntries.GetValue(be) as IEnumerable)?.Cast<object>().ToList() ?? new List<object>(); }
        catch { return new List<object>(); }
    }

    private ItemStack? StackOf(object entry)
    {
        try { return entryStack?.GetValue(entry) as ItemStack; }
        catch { return null; }
    }

    private ItemStack? WallStack(Entity entity)
    {
        try { return wallEntry?.GetValue(entity) is { } entry ? StackOf(entry) : null; }
        catch { return null; }
    }

    /// <summary>What a pile or lectern holds: its sheets or book, cloned.</summary>
    private List<ItemStack> Held(BlockEntity be)
    {
        if (lecternType != null && lecternType.IsInstanceOfType(be))
        {
            try { return lecternBook?.GetValue(be) is ItemStack book ? new List<ItemStack> { book.Clone() } : new List<ItemStack>(); }
            catch { return new List<ItemStack>(); }
        }
        return Entries(be).Select(StackOf).OfType<ItemStack>().Select(s => s.Clone()).ToList();
    }

    /// <summary>
    /// A Written Word pile or lectern. Picking one gives what it holds, not the block, so rows about the block itself
    /// must not take its pick block.
    /// </summary>
    internal static bool IsHolder(BlockEntity? be)
        => be != null && Instance is { } self && (self.sheetsType?.IsInstanceOfType(be) == true || self.lecternType?.IsInstanceOfType(be) == true);

    /// <summary>
    /// Adds what a Written Word pile or lectern holds to its "Broke block" row (as the contents a broken container
    /// drops), so the sheets go on from there.
    /// </summary>
    internal static void AddHeld(BlockEntity be, AuditRecord record)
    {
        if (Instance is not { } self || !self.config.CaptureWrittenWord) return;
        if (!IsHolder(be)) return;
        foreach (var s in self.Held(be)) record.Stack(AuditStackRole.Contents, s);
    }

    #endregion

    public void Dispose()
    {
        sapi.Event.OnEntitySpawn -= OnEntitySpawn;
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}

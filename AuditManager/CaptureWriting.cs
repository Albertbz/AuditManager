using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Text players write: on signs, signposts, labelled chests and entities' plaques, the names they give chiselled blocks, and
/// vanilla's books. Only saves that changed the text. The Written Word mod's own writing is in <see cref="CaptureWrittenWord"/>;
/// while one of its methods runs, the books here are left to it.
/// </summary>
internal sealed class CaptureWriting : IDisposable
{
    internal static CaptureWriting? Instance;

    // The packets that save a text: a block entity's, and an entity's writing surface's
    private const int SaveBlockText = 1002, SaveEntityText = 12312;

    private static readonly FieldInfo? ChestText = AccessTools.Field(typeof(BlockEntityLabeledChest), "text");

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;

    public CaptureWriting(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;
        foreach (var type in new[] { typeof(BlockEntitySign), typeof(BlockEntityLabeledChest), typeof(BlockEntitySignPost), typeof(BlockEntityChisel) })
        {
            Patch(harmony, AccessTools.DeclaredMethod(type, "OnReceivedClientPacket"), nameof(BlockTextPrefix), nameof(BlockTextPostfix), "text on " + type.Name);
        }
        Patch(harmony, AccessTools.DeclaredMethod(typeof(EntityBehaviorWritingSurface), "OnReceivedClientPacket"),
            nameof(EntityTextPrefix), nameof(EntityTextPostfix), "text on entities");
        Patch(harmony, AccessTools.Method(typeof(ModSystemEditableBook), "EndEdit"), nameof(BookPrefix), nameof(BookPostfix), "writing in books");
        Patch(harmony, AccessTools.Method(typeof(ModSystemEditableBook), "Transcribe"), nameof(CopyPrefix), nameof(CopyPostfix), "copying book pages");
    }

    private void Patch(Harmony harmony, MethodInfo? target, string prefix, string postfix, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CaptureWriting), prefix), postfix: new HarmonyMethod(typeof(CaptureWriting), postfix));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch for {0}; it won't be audited: {1}", what, e.Message);
        }
    }

    private void Fail(Exception e) => sapi.Logger.Debug("[auditmanager] writing capture failed: {0}", e.Message);

    #region Signs, labels, names

    private static string TextOf(BlockEntity be) => be switch
    {
        BlockEntitySign sign => sign.text,
        BlockEntityLabeledChest => ChestText?.GetValue(be) as string,
        BlockEntitySignPost post => PostText(post.textByCardinalDirection),
        BlockEntityChisel chisel => chisel.BlockName,
        _ => null,
    } ?? "";

    /// <summary>A signpost's signs that say something: "n: Village, se: Mine".</summary>
    internal static string PostText(IReadOnlyList<string?> signs)
        => string.Join(", ", signs.Take(Cardinal.ALL.Length).Select((text, i) => string.IsNullOrEmpty(text) ? null : Cardinal.ALL[i].Initial + ": " + text)
            .Where(s => s != null));

    /// <summary>The new text and what it replaced, on the row; false when the text is the same.</summary>
    internal static bool AddText(AuditRecord row, string? before, string? after)
    {
        before ??= "";
        after ??= "";
        if (before == after) return false;
        if (after.Length > 0) row.WithText(after);
        else row.WithData("erased", true);
        if (before.Length > 0) row.WithData("was", before);
        return true;
    }

    public static void BlockTextPrefix(BlockEntity __instance, IPlayer __0, int __1, out string? __state)
    {
        __state = null;
        if (__1 != SaveBlockText || __0 is not IServerPlayer || Instance is not { } self || !self.config.CaptureWriting) return;
        try { __state = TextOf(__instance); }
        catch (Exception e) { self.Fail(e); }
    }

    public static void BlockTextPostfix(BlockEntity __instance, IPlayer __0, string? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            var row = AuditRecord.Create(AuditActions.TextWrite).By(__0).At(__instance.Pos).WithTarget(__instance.Block?.Code?.ToString());
            if (!AddText(row, __state, TextOf(__instance))) return;
            self.log.Record(row.Stack(AuditStackRole.Container, self.blocks.BlockStack(__instance.Pos), 1));
        }
        catch (Exception e) { self.Fail(e); }
    }

    public static void EntityTextPrefix(EntityBehaviorWritingSurface __instance, IServerPlayer __0, int __1, out string? __state)
    {
        __state = null;
        if (__1 != SaveEntityText || __0 == null || Instance is not { } self || !self.config.CaptureWriting) return;
        try { __state = __instance.Text ?? ""; }
        catch (Exception e) { self.Fail(e); }
    }

    public static void EntityTextPostfix(EntityBehaviorWritingSurface __instance, IServerPlayer __0, string? __state)
    {
        if (__state == null || Instance is not { } self) return;
        try
        {
            Entity entity = __instance.entity;
            var row = AuditRecord.Create(AuditActions.TextWrite).By(__0).At(entity).WithTarget(entity.Code?.ToString()).WithData("entityid", entity.EntityId);
            if (AddText(row, __state, __instance.Text)) self.log.Record(row);
        }
        catch (Exception e) { self.Fail(e); }
    }

    #endregion

    #region Books

    /// <summary>A book about to be written in or copied from.</summary>
    public sealed class Book
    {
        public ItemSlot Slot = null!;
        public ItemStack Before = null!;
        /// <summary>For a copied page: the slot of the blank it goes on, one blank, and how many there were.</summary>
        public ItemSlot? Blank;
        public ItemStack? BlankStack;
        public int BlankSize;
    }

    private static string Read(ItemStack stack, string key) => stack.Attributes.GetString(key) ?? "";

    private static bool Active(IPlayer player) => player is IServerPlayer && Instance?.config.CaptureWriting == true && !CaptureWrittenWord.InScope;

    public static void BookPrefix(IPlayer __0, Dictionary<string, ItemSlot> ___nowEditing, out Book? __state)
    {
        __state = null;
        try
        {
            if (!Active(__0) || ___nowEditing == null || !___nowEditing.TryGetValue(__0.PlayerUID, out var slot) || slot?.Itemstack == null) return;
            __state = new Book { Slot = slot, Before = slot.Itemstack.Clone() };
        }
        catch (Exception e) { Instance?.Fail(e); }
    }

    public static void BookPostfix(IPlayer __0, Book? __state)
    {
        if (__state?.Slot.Itemstack is not { } now || Instance is not { } self) return;
        try
        {
            if (BookRow(__state.Before, now) is { } row) self.log.Record(row.By(__0).At(__0.Entity));
        }
        catch (Exception e) { self.Fail(e); }
    }

    /// <summary>The row of an edit of a book, or null when nothing in it changed.</summary>
    internal static AuditRecord? BookRow(ItemStack before, ItemStack now)
    {
        bool text = Read(before, "text") != Read(now, "text"), signed = Read(before, "signedby") != Read(now, "signedby");
        if (!text && !signed && Read(before, "title") == Read(now, "title")) return null;
        var row = AuditRecord.Create(AuditActions.BookWrite).WithTarget(now.Collectible?.Code?.ToString()).Stack(AuditStackRole.After, now, 1);
        // What was written over, so it can be handed out again
        if (text && Read(before, "text").Length > 0) row.Stack(AuditStackRole.Before, before, 1);
        if (Read(now, "title") is { Length: > 0 } title) row.WithData("title", title);
        if (signed) row.WithData("signed", Read(now, "signedby"));
        return row;
    }

    public static void CopyPrefix(IPlayer player, ItemSlot bookSlot, out Book? __state)
    {
        __state = null;
        try
        {
            if (!Active(player) || bookSlot?.Itemstack == null) return;
            // The blank the game is about to take, found the way it does
            ItemSlot? blank = null;
            player.Entity!.WalkInventory(slot =>
            {
                if (slot.Empty || slot.Itemstack.Collectible.Attributes?["canTranscribeOn"].AsBool() != true || slot.Itemstack.Attributes.HasAttribute("text")) return true;
                blank = slot;
                return false;
            });
            if (blank == null) return;
            var one = blank.Itemstack.Clone();
            one.StackSize = 1;
            __state = new Book { Slot = bookSlot, Before = bookSlot.Itemstack.Clone(), Blank = blank, BlankStack = one, BlankSize = blank.Itemstack.StackSize };
        }
        catch (Exception e) { Instance?.Fail(e); }
    }

    public static void CopyPostfix(IPlayer player, string pageText, string bookTitle, int pageNumber, Book? __state)
    {
        if (__state?.Blank == null || Instance is not { } self) return;
        try
        {
            // No ink: nothing was taken. (The copy can land in the slot its blank came from.)
            if (__state.Blank.Itemstack is { } left && left.StackSize >= __state.BlankSize && !left.Attributes.HasAttribute("text")) return;
            // The copy as the game writes it
            var copy = __state.BlankStack!.Clone();
            copy.Attributes.SetString("text", pageText);
            copy.Attributes.SetString("title", bookTitle);
            copy.Attributes.SetInt("pageNumber", pageNumber);
            copy.Attributes.SetString("signedby", __state.Before.Attributes.GetString("signedby"));
            copy.Attributes.SetString("signedbyuid", __state.Before.Attributes.GetString("signedbyuid"));
            copy.Attributes.SetString("transcribedby", player.PlayerName);
            copy.Attributes.SetString("transcribedbyuid", player.PlayerUID);
            var row = AuditRecord.Create(AuditActions.BookTranscribe).By(player).At(player.Entity).WithTarget(copy.Collectible?.Code?.ToString()).Qty(1)
                .Stack(AuditStackRole.Created, copy).Stack(AuditStackRole.Consumed, __state.BlankStack).Stack(AuditStackRole.Other, __state.Before, 1);
            if (!string.IsNullOrEmpty(bookTitle)) row.WithData("title", bookTitle);
            self.log.Record(row.WithData("page", pageNumber));
        }
        catch (Exception e) { self.Fail(e); }
    }

    #endregion

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

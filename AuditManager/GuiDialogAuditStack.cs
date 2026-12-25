using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// All items of one entry in a slot grid (hover for the normal tooltip, click to select), with the selected item's
/// details below: the items stored inside it (backpack contents...), its raw attributes and "Give to me". The give
/// request only names the entry, stack index and content path; the server copies the stack from its own database.
/// The container (or entity) the row happened in has a slot of its own above the items, and its Follow shows what
/// went in and out of it. "Add to search" puts the selected item in the browser's item filter.
/// </summary>
public sealed class GuiDialogAuditStack : GuiDialogGeneric
{
    private const int Columns = 10;
    private const int MaxVisibleRows = 4;
    private const int MaxVisibleContentRows = 2;
    private const double AttrHeight = 200;
    private const double AttrHeightWithContents = 150;

    private readonly Action<GiveStackRequest> sendGive;
    private AuditEntryView? view;
    // Grid slot index -> the stack shown there (only stacks that exist in this world can be shown)
    private readonly List<StackView> shown = new();
    // The entry's stacks this dialog lists (shown or not), for the counts
    private List<StackView> listed = new();
    // Items stored inside the selected stack, with their attribute path
    private readonly List<(string Path, ItemStack Stack)> contents = new();
    private DummyInventory? inventory;
    private DummyInventory? contentInventory;
    // The container the row happened in, apart from the items, and how to follow it (null: it can't be)
    private StackView? container;
    private Action? followContainer;
    private DummyInventory? containerInventory;
    private bool containerSelected;
    private int selected;
    private int selectedContent = -1;
    private int quantity;
    private float gridScroll;
    private float contentScroll;
    private ElementBounds? gridBounds;
    private ElementBounds? contentBounds;
    private GuiElementRichtext? attrText;

    public override string? ToggleKeyCombinationCode => null;
    public override bool PrefersUngrabbedMouse => true;
    // Hidden while the peek key is held, and the mouse goes past it (see AuditPeek)
    public override bool ShouldReceiveMouseEvents() => base.ShouldReceiveMouseEvents() && !AuditPeek.IsActive(capi);

    public override void OnRenderGUI(float deltaTime)
    {
        if (AuditPeek.IsActive(capi)) return;
        AuditOpacity.Draw(() => base.OnRenderGUI(deltaTime));
    }

    public override double DrawOrder => 0.21;

    private readonly Action<AuditEntryView, StackView> follow;
    private readonly Action<string> addToSearch;

    /// <param name="addToSearch">Adds an item's code to the browser's item filter.</param>
    public GuiDialogAuditStack(ICoreClientAPI capi, Action<GiveStackRequest> sendGive, Action<AuditEntryView, StackView> follow, Action<string> addToSearch)
        : base(Lang.Get("auditmanager:stack-title"), capi)
    {
        this.sendGive = sendGive;
        this.follow = follow;
        this.addToSearch = addToSearch;
    }

    private StackView? Selected => containerSelected ? container : selected >= 0 && selected < shown.Count ? shown[selected] : null;

    /// <summary>The stack the details are about: a selected content item, else the selected logged stack.</summary>
    private ItemStack? Current => selectedContent >= 0 && selectedContent < contents.Count ? contents[selectedContent].Stack : Selected?.Stack;

    /// <summary>
    /// The code the item filter finds the selected item by. Null when nothing is selected, or for an icon that only
    /// stands for an entity: it was never logged as an item, so searching for it would find nothing.
    /// </summary>
    private string? SearchCode
    {
        get
        {
            if (selectedContent >= 0 && selectedContent < contents.Count) return contents[selectedContent].Stack.Collectible.Code.ToString();
            var sel = Selected;
            if (sel == null || string.IsNullOrEmpty(sel.Dto.Code)) return null;
            return containerSelected && sel.Dto.Index < 0 && IsAboutEntity ? null : sel.Dto.Code;
        }
    }

    /// <summary>The container slot shows the entity the row is about, not a container.</summary>
    private bool IsAboutEntity => view != null && (view.EntityId != 0 || AuditActions.IsFight(view.Entry.Action));

    private static double Pitch => GuiElementPassiveItemSlot.unscaledSlotSize + GuiElementItemSlotGridBase.unscaledSlotPadding;

    /// <param name="followContainer">Follows the row's container or entity; null when it can't be followed.</param>
    public void Show(AuditEntryView entryView, StackView stackView, Action? followContainer = null)
    {
        view = entryView;
        shown.Clear();
        // The container a take/put happened in (or the entity of a kill) is where it happened, not what moved: it gets
        // its own slot, and the grid lists just the items
        var c = entryView.Container;
        container = c != null && (followContainer != null || c.Dto.Role == (int)AuditStackRole.Container) ? c : null;
        this.followContainer = container != null ? followContainer : null;
        listed = entryView.Stacks.Where(s => !ReferenceEquals(s, container) && s.Dto.Role != (int)AuditStackRole.Container).ToList();
        if (listed.Count == 0 && container == null) listed = entryView.Stacks.ToList();
        shown.AddRange(listed.Where(s => s.Stack != null));
        inventory = new DummyInventory(capi, Math.Max(1, shown.Count));
        for (int i = 0; i < shown.Count; i++) inventory[i].Itemstack = shown[i].Stack!.Clone();
        containerInventory = new DummyInventory(capi, 1);
        if (container?.Stack != null) containerInventory[0].Itemstack = container.Stack.Clone();

        int index = shown.IndexOf(stackView);
        gridScroll = 0;
        // The container was clicked, or there are no items to show
        if (container != null && (ReferenceEquals(stackView, container) || shown.Count == 0)) Select(0, scrollIntoView: false, onContainer: true);
        else Select(index < 0 ? 0 : index, scrollIntoView: true);
        if (!IsOpened()) TryOpen();
    }

    private void Select(int index, bool scrollIntoView, bool onContainer = false)
    {
        containerSelected = onContainer && container != null;
        if (!containerSelected) selected = index;
        selectedContent = -1;
        contentScroll = 0;
        contents.Clear();
        foreach (var c in StackAttributes.Contents(Selected?.Stack))
        {
            if (c.Stack.Collectible != null) contents.Add(c);
        }
        contentInventory = new DummyInventory(capi, Math.Max(1, contents.Count));
        for (int i = 0; i < contents.Count; i++) contentInventory[i].Itemstack = contents[i].Stack.Clone();

        quantity = Selected?.Dto.Quantity ?? 0;
        if (scrollIntoView)
        {
            int rows = (shown.Count + Columns - 1) / Columns;
            int row = Math.Max(0, index) / Columns;
            if (rows > MaxVisibleRows) gridScroll = (float)(Math.Clamp(row - 1, 0, rows - MaxVisibleRows) * Pitch);
        }
        Compose();
    }

    private void SelectContent(int index)
    {
        // Clicking the selected content item again goes back to the stack it is in
        selectedContent = index == selectedContent ? -1 : index;
        quantity = selectedContent >= 0 ? contents[selectedContent].Stack.StackSize : Selected?.Dto.Quantity ?? 0;
        Compose();
    }

    private void Compose()
    {
        if (view == null || inventory == null) return;
        var font = CairoFont.WhiteSmallText();
        var e = view.Entry;

        double pitch = Pitch;
        int rows = Math.Max(1, (shown.Count + Columns - 1) / Columns);
        double gridWidth = Columns * pitch;
        double width = gridWidth + 24;

        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.RightMiddle).WithFixedAlignmentOffset(-20, 0);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        int unknown = listed.Count - shown.Count;
        string header = $"{view.ActionName}, {e.ActorName ?? "-"}, {DateTimeOffset.FromUnixTimeMilliseconds(e.TimestampMs).ToLocalTime():yyyy-MM-dd HH:mm:ss}   "
            + Lang.Get("auditmanager:stack-count", listed.Count) + (unknown > 0 ? "  " + Lang.Get("auditmanager:stack-unknown", unknown) : "");
        // Where an imported entry came from: the row only shows that it was imported
        if (view.Source != null) header += "\n" + Lang.Get("auditmanager:stack-source", view.Source);

        double y = GuiStyle.TitleBarHeight + 5;
        // As tall as the header wraps to (an imported entry's source, a long name...)
        var headerFont = CairoFont.WhiteDetailText();
        double headerHeight = TextHeight(headerFont, header, width);
        var headerBounds = ElementBounds.Fixed(0, y, width, headerHeight);
        y += headerHeight + 4;

        // The container's own slot, framed apart from the items and named beside it
        ElementBounds? containerBounds = null, containerInset = null, containerText = null, itemsLabel = null;
        if (container != null)
        {
            containerInset = ElementBounds.Fixed(0, y, width, pitch + 12);
            containerBounds = ElementStdBounds.SlotGrid(EnumDialogArea.None, 6, y + 4, 1, 1);
            containerText = ElementBounds.Fixed(pitch + 20, y + (pitch + 12 - 40) / 2, width - pitch - 30, 40);
            y += pitch + 22;
            if (shown.Count > 0)
            {
                itemsLabel = ElementBounds.Fixed(0, y, width, 20);
                y += 22;
            }
        }
        bool showGrid = container == null || shown.Count > 0;

        double visibleRows = Math.Min(rows, MaxVisibleRows);
        gridBounds = ElementStdBounds.SlotGrid(EnumDialogArea.None, 0, y, Columns, rows);
        // The grid scrolls inside this parent, which only shows the visible rows
        var gridClip = gridBounds.ForkBoundingParent();
        gridClip.fixedHeight = visibleRows * pitch + 2 * gridBounds.fixedPaddingY + 4;
        var gridScrollBounds = ElementBounds.Fixed(gridWidth + 8, y, 16, visibleRows * pitch);
        if (showGrid) y += visibleRows * pitch + 14;

        var sel = Selected;
        var current = Current;
        bool inContent = selectedContent >= 0 && current != null;
        string info;
        if (current == null && containerSelected) info = $"{sel!.Name ?? "?"}\n{sel.Dto.Code}\n{ContainerLabel()}";
        else if (current == null) info = Lang.Get("auditmanager:stack-none");
        else if (inContent)
        {
            info = $"{current.GetName()}\n{current.Collectible.Code}\n{Lang.Get("auditmanager:stack-quantity", current.StackSize)}   "
                + Lang.Get("auditmanager:stack-inside", sel?.Stack?.GetName() ?? "-");
        }
        else if (containerSelected)
        {
            info = $"{sel!.Name ?? current.GetName()}\n{sel.Dto.Code}\n{ContainerLabel()}";
        }
        else
        {
            string role = RoleName((AuditStackRole)sel!.Dto.Role);
            info = $"{current.GetName()}\n{sel.Dto.Code}\n{Lang.Get("auditmanager:stack-quantity", sel.Dto.Quantity)}{(role.Length > 0 ? "   " + role : "")}";
        }
        double infoHeight = Math.Max(66, TextHeight(font, info, width));
        var infoBounds = ElementBounds.Fixed(0, y, width, infoHeight);
        y += infoHeight + 4;

        // Items stored inside the selected stack
        int contentRows = Math.Max(1, (contents.Count + Columns - 1) / Columns);
        double visibleContentRows = Math.Min(contentRows, MaxVisibleContentRows);
        ElementBounds? contentLabel = null, contentClip = null, contentScrollBounds = null;
        contentBounds = null;
        if (contents.Count > 0)
        {
            contentLabel = ElementBounds.Fixed(0, y, width, 20);
            y += 22;
            contentBounds = ElementStdBounds.SlotGrid(EnumDialogArea.None, 0, y, Columns, contentRows);
            contentClip = contentBounds.ForkBoundingParent();
            contentClip.fixedHeight = visibleContentRows * pitch + 2 * contentBounds.fixedPaddingY + 4;
            contentScrollBounds = ElementBounds.Fixed(gridWidth + 8, y, 16, visibleContentRows * pitch);
            y += visibleContentRows * pitch + 14;
        }

        double attrHeight = contents.Count > 0 ? AttrHeightWithContents : AttrHeight;
        var attrLabel = ElementBounds.Fixed(0, y + 4, width - 110, 20);
        var copyBounds = ElementBounds.Fixed(width - 100, y, 100, 24);
        y += 30;
        var attrBounds = ElementBounds.Fixed(0, y, width - 24, attrHeight);
        var attrClip = attrBounds.ForkBoundingParent();
        var attrInset = attrBounds.FlatCopy().FixedGrow(6).WithFixedOffset(-3, -3);
        var attrScroll = attrInset.CopyOffsetedSibling(attrInset.fixedWidth + 2).WithFixedWidth(16);
        y += attrHeight + 14;

        var qtyLabel = ElementBounds.Fixed(0, y + 4, 80, 24);
        var qtyBounds = ElementBounds.Fixed(85, y, 80, 28);
        var giveBounds = ElementBounds.Fixed(width - 120, y, 120, 28);
        // Follow is about a logged stack: the items inside one were never logged on their own
        var followBounds = ElementBounds.Fixed(width - 220, y, 90, 28);
        var searchBounds = ElementBounds.Fixed(width - 370, y, 140, 28);
        // The container's Follow follows the container itself (placed, broken, carried, placed again); it is only
        // given back if it was logged itself
        bool canFollow = containerSelected ? !inContent && followContainer != null : sel != null && !inContent && sel.Dto.Index >= 0;
        // The player the row is about, while their icon is selected. Such an icon can't be searched for, so that button's place is free
        string? playerUid = containerSelected && !inContent && SearchCode == null && InventoryManagerLink.CanOpen(capi, view.PlayerUid) ? view.PlayerUid : null;
        bool canGive = current != null && (!containerSelected || inContent || sel!.Dto.Index >= 0);


        SingleComposer?.Dispose();
        var composer = capi.Gui.CreateCompo("auditmanager-stack", dialogBounds)
            .AddShadedDialogBG(bgBounds)
            .AddDialogTitleBar(DialogTitle, () => TryClose())
            .BeginChildElements(bgBounds)
                .AddStaticText(header, headerFont, headerBounds);

        if (container != null && containerInventory != null)
        {
            string name = container.DisplayName ?? container.Dto.Code;
            composer
                .AddInset(containerInset!, 2, 0.6f)
                .AddItemSlotGrid(containerInventory, _ => { }, 1, containerBounds!, "container")
                .AddStaticText($"{ContainerLabel()}\n{name}", CairoFont.WhiteSmallText().WithWeight(Cairo.FontWeight.Bold), containerText!);
            if (itemsLabel != null) composer.AddStaticText(Lang.Get("auditmanager:stack-items"), font, itemsLabel);
        }

        if (showGrid)
        {
            composer
                .AddIf(rows > MaxVisibleRows)
                    .AddAreaScrollbar(OnGridScroll, gridScrollBounds, gridClip, "gridscroll")
                .EndIf()
                .BeginClip(gridClip)
                    .AddItemSlotGrid(inventory, _ => { }, Columns, gridBounds, "slots")
                .EndClip();
        }
        composer.AddStaticText(info, font, infoBounds);

        if (contents.Count > 0 && contentInventory != null)
        {
            composer
                .AddStaticText(Lang.Get("auditmanager:stack-contents", contents.Count), font, contentLabel!)
                .AddIf(contentRows > MaxVisibleContentRows)
                    .AddAreaScrollbar(OnContentScroll, contentScrollBounds!, contentClip!, "contentscroll")
                .EndIf()
                .BeginClip(contentClip!)
                    .AddItemSlotGrid(contentInventory, _ => { }, Columns, contentBounds!, "contents")
                .EndClip();
        }

        composer
                .AddStaticText(Lang.Get("auditmanager:stack-attributes"), font, attrLabel)
                .AddSmallButton(Lang.Get("auditmanager:button-copy"), OnCopy, copyBounds, EnumButtonStyle.Small, "copy")
                .AddInset(attrInset, 3)
                .BeginClip(attrClip)
                    .AddRichtext(new RichTextComponentBase[] { new RichTextComponent(capi, AttributesText(), CairoFont.WhiteDetailText().WithFontSize(13)) }, attrBounds, "attrs")
                .EndClip()
                .AddAreaScrollbar(OnAttrScroll, attrScroll, attrClip, "attrscroll")
                .AddIf(canGive)
                    .AddStaticText(Lang.Get("auditmanager:stack-givequantity"), font, qtyLabel)
                    .AddNumberInput(qtyBounds, v => { if (int.TryParse(v, out int q)) quantity = q; }, font, "qty")
                    .AddSmallButton(Lang.Get("auditmanager:button-give"), OnGive, giveBounds, EnumButtonStyle.Normal, "give")
                .EndIf()
                .AddIf(canFollow)
                    .AddSmallButton(Lang.Get("auditmanager:button-follow"), OnFollow, followBounds, EnumButtonStyle.Normal, "follow")
                .EndIf()
                .AddIf(playerUid != null)
                    .AddSmallButton(Lang.Get("auditmanager:button-openinventory"), () => OnOpenInventory(playerUid!), searchBounds, EnumButtonStyle.Normal, "openinventory")
                .EndIf()
                .AddIf(SearchCode != null)
                    .AddSmallButton(Lang.Get("auditmanager:button-addtosearch"), OnAddToSearch, searchBounds, EnumButtonStyle.Normal, "addtosearch")
                .EndIf()
            .EndChildElements();
        SingleComposer = composer.Compose(focusFirstElement: false);

        // Display only: a click selects the item and must never move it into the cursor
        if (showGrid)
        {
            var grid = SingleComposer.GetSlotGrid("slots");
            grid.CanClickSlot = slot =>
            {
                if ((slot != selected || selectedContent >= 0 || containerSelected) && slot >= 0 && slot < shown.Count)
                    capi.Event.EnqueueMainThreadTask(() => Select(slot, false), "auditmanager-select");
                return false;
            };
            grid.highlightSlotId = selectedContent >= 0 || containerSelected ? -1 : selected;
        }
        if (container != null)
        {
            var containerGrid = SingleComposer.GetSlotGrid("container");
            containerGrid.CanClickSlot = _ =>
            {
                if (!containerSelected || selectedContent >= 0)
                    capi.Event.EnqueueMainThreadTask(() => Select(selected, false, onContainer: true), "auditmanager-selectcontainer");
                return false;
            };
            containerGrid.highlightSlotId = containerSelected && selectedContent < 0 ? 0 : -1;
        }

        if (contents.Count > 0)
        {
            var contentGrid = SingleComposer.GetSlotGrid("contents");
            contentGrid.CanClickSlot = slot =>
            {
                if (slot >= 0 && slot < contents.Count)
                    capi.Event.EnqueueMainThreadTask(() => SelectContent(slot), "auditmanager-selectcontent");
                return false;
            };
            contentGrid.highlightSlotId = selectedContent;
            if (contentRows > MaxVisibleContentRows)
            {
                var bar = SingleComposer.GetScrollbar("contentscroll");
                bar.SetHeights((float)(visibleContentRows * pitch), (float)(contentRows * pitch));
                if (contentScroll > 0)
                {
                    bar.CurrentYPosition = contentScroll;
                    bar.TriggerChanged();
                }
            }
        }

        if (rows > MaxVisibleRows)
        {
            var scrollbar = SingleComposer.GetScrollbar("gridscroll");
            scrollbar.SetHeights((float)(visibleRows * pitch), (float)(rows * pitch));
            if (gridScroll > 0)
            {
                scrollbar.CurrentYPosition = gridScroll;
                scrollbar.TriggerChanged();
            }
        }

        if (canGive) SingleComposer.GetNumberInput("qty").SetValue(quantity.ToString());

        attrText = SingleComposer.GetRichtext("attrs");
        attrText.BeforeCalcBounds();
        attrBounds.fixedHeight = Math.Max(attrHeight, attrText.TotalHeight / RuntimeEnv.GUIScale);
        attrBounds.CalcWorldBounds();
        SingleComposer.GetScrollbar("attrscroll").SetHeights((float)attrHeight, (float)attrBounds.fixedHeight);
    }

    /// <summary>What the container slot is: the entity a row is about, or the container it happened in.</summary>
    private string ContainerLabel() => Lang.Get(IsAboutEntity ? "auditmanager:stack-entity" : "auditmanager:stack-containerslot");

    /// <summary>The unscaled height <paramref name="text"/> wraps to in a box <paramref name="width"/> wide.</summary>
    private double TextHeight(CairoFont font, string text, double width)
        => Math.Ceiling(capi.Gui.Text.GetMultilineTextHeight(font, text, GuiElement.scaled(width)) / RuntimeEnv.GUIScale) + 2;

    private static string RoleName(AuditStackRole role)
    {
        string key = "auditmanager:role-" + role.ToString().ToLowerInvariant();
        return Lang.HasTranslation(key, true, false) ? Lang.Get(key) : "";
    }

    private string AttributesText()
    {
        var attrs = Current?.Attributes;
        if (attrs == null || attrs.Count == 0) return Lang.Get("auditmanager:stack-noattributes");
        try
        {
            return StackAttributes.ToJson(attrs).ToString(Formatting.Indented);
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private void OnGridScroll(float value)
    {
        gridScroll = value;
        if (gridBounds == null) return;
        gridBounds.fixedY = -value;
        gridBounds.CalcWorldBounds();
    }

    private void OnContentScroll(float value)
    {
        contentScroll = value;
        if (contentBounds == null) return;
        contentBounds.fixedY = -value;
        contentBounds.CalcWorldBounds();
    }

    private void OnAttrScroll(float value)
    {
        if (attrText == null) return;
        attrText.Bounds.fixedY = -value;
        attrText.Bounds.CalcWorldBounds();
    }

    private bool OnCopy()
    {
        capi.Forms.SetClipboardText(AttributesText());
        capi.ShowChatMessage(Lang.Get("auditmanager:stack-copied"));
        return true;
    }

    private bool OnFollow()
    {
        var sel = Selected;
        if (view == null || sel == null) return true;
        var v = view;
        if (containerSelected)
        {
            var followIt = followContainer;
            TryClose();
            followIt?.Invoke();
            return true;
        }
        TryClose();
        follow(v, sel);
        return true;
    }

    private bool OnOpenInventory(string playerUid)
    {
        InventoryManagerLink.Open(capi, playerUid);
        return true;
    }

    /// <summary>The window stays open, so more of the entry's items can be added.</summary>
    private bool OnAddToSearch()
    {
        if (SearchCode is { } code) addToSearch(code);
        return true;
    }

    private bool OnGive()
    {
        var sel = Selected;
        if (view == null || sel == null) return true;
        string? path = selectedContent >= 0 && selectedContent < contents.Count ? contents[selectedContent].Path : null;
        sendGive(new GiveStackRequest { EntryId = view.Entry.Id, StackIndex = sel.Dto.Index, Quantity = Math.Max(0, quantity), ContentPath = path });
        return true;
    }
}

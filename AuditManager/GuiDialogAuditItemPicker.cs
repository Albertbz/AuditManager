using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// The item filter's menu, like the creative inventory: search every block and item by name or code, click items to
/// select them (exact codes), or add the search text as a pattern that matches every code containing it (all variants
/// at once, also items no longer in the game). Changes apply to the browser right away.
///
/// Cheap to use however many items the game has: the catalogue is built once per session, a search is ranked over
/// plain strings, and the grids are fixed in size (<see cref="MaxResults"/> results), filled in place instead of
/// being composed again on every keystroke or click.
/// </summary>
public sealed class GuiDialogAuditItemPicker : GuiDialogGeneric
{
    private const int Columns = 12;
    private const int VisibleRows = 7;
    private const int SelectedVisibleRows = 2;
    /// <summary>Most results shown at once; a broader search says to narrow it down.</summary>
    private const int MaxResults = 480;
    private const int SearchDelayMs = 150;
    /// <summary>While the catalogue is built, the results refresh at most this often.</summary>
    private const long BuildRefreshMs = 250;
    /// <summary>Background of a selected item's slot.</summary>
    private const string SelectedColor = "#3f6b2f";

    private readonly AuditItemCatalog catalog;
    // The browser's filter, changed in place; onChanged tells it to query again
    private HashSet<string> codes = new();
    private List<string> patterns = new();
    private Action? onChanged;

    private string search = "";
    private bool loggedOnly;
    private string note = "";
    private long searchCallbackId;
    private long lastBuildRefreshMs;

    private readonly DummyInventory resultInventory;
    private readonly DummyInventory selectedInventory;
    // Grid slot -> catalogue index, and selected slot -> code
    private readonly List<int> results = new();
    private int totalResults;
    private readonly List<string> selectedShown = new();
    private ElementBounds? resultBounds;
    private ElementBounds? resultClip;
    private ElementBounds? selectedBounds;
    private ElementBounds? selectedClip;

    public override string? ToggleKeyCombinationCode => null;
    public override bool PrefersUngrabbedMouse => true;
    // Hidden while the peek key is held, and the mouse goes past it (see AuditPeek)
    public override bool ShouldReceiveMouseEvents() => base.ShouldReceiveMouseEvents() && !AuditPeek.IsActive(capi);

    public override void OnRenderGUI(float deltaTime)
    {
        if (AuditPeek.IsActive(capi)) return;
        AuditOpacity.Draw(() => base.OnRenderGUI(deltaTime));
    }

    public override double DrawOrder => 0.22;

    private static double Pitch => GuiElementPassiveItemSlot.unscaledSlotSize + GuiElementItemSlotGridBase.unscaledSlotPadding;

    public GuiDialogAuditItemPicker(ICoreClientAPI capi, AuditItemCatalog catalog)
        : base(Lang.Get("auditmanager:items-title"), capi)
    {
        this.catalog = catalog;
        resultInventory = new DummyInventory(capi, MaxResults);
        selectedInventory = new DummyInventory(capi, AuditQueryRequest.MaxItemCodes);
    }

    /// <summary>Opens the menu on the browser's item filter, which it changes in place.</summary>
    public void Show(HashSet<string> selectedCodes, List<string> selectedPatterns, Action changed)
    {
        codes = selectedCodes;
        patterns = selectedPatterns;
        onChanged = changed;
        note = "";
        catalog.Changed -= OnCatalogChanged;
        catalog.Changed += OnCatalogChanged;
        catalog.Prepare();
        Compose();
        if (!IsOpened()) TryOpen();
        // Type straight away, like the creative inventory's search
        var input = SingleComposer.GetTextInput("search");
        SingleComposer.FocusElement(input.TabIndex);
    }

    public override void OnGuiClosed()
    {
        catalog.Changed -= OnCatalogChanged;
        if (searchCallbackId != 0) capi.Event.UnregisterCallback(searchCallbackId);
        searchCallbackId = 0;
        onChanged = null;
        base.OnGuiClosed();
    }

    // ---- Layout ----

    private void Compose()
    {
        var font = CairoFont.WhiteSmallText();
        double pitch = Pitch;
        double gridWidth = Columns * pitch;
        double width = gridWidth + 24;

        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        double y = GuiStyle.TitleBarHeight + 5;
        // Search, then the logged-only switch on the right
        var searchBounds = ElementBounds.Fixed(0, y, width - 200, 30);
        var loggedSwitch = ElementBounds.Fixed(width - 190, y + 2, 26, 26);
        var loggedLabel = ElementBounds.Fixed(width - 158, y + 6, 158, 22);
        y += 36;
        var statusBounds = ElementBounds.Fixed(0, y, width, 20);
        y += 24;

        // The results, a fixed number of slots filled in place; only VisibleRows of them show at a time
        int resultRows = (MaxResults + Columns - 1) / Columns;
        resultBounds = ElementStdBounds.SlotGrid(EnumDialogArea.None, 0, y, Columns, resultRows);
        resultClip = resultBounds.ForkBoundingParent();
        resultClip.fixedHeight = VisibleRows * pitch + 2 * resultBounds.fixedPaddingY + 4;
        var resultScroll = ElementBounds.Fixed(gridWidth + 8, y, 16, VisibleRows * pitch);
        y += VisibleRows * pitch + 12;

        var patternButton = ElementBounds.Fixed(0, y, 200, 26);
        var allButton = ElementBounds.Fixed(210, y, 200, 26);
        y += 34;

        // What is selected: the items, then the patterns as buttons that remove them
        var selectedLabel = ElementBounds.Fixed(0, y, width, 20);
        y += 22;
        int selectedRows = (AuditQueryRequest.MaxItemCodes + Columns - 1) / Columns;
        selectedBounds = ElementStdBounds.SlotGrid(EnumDialogArea.None, 0, y, Columns, selectedRows);
        selectedClip = selectedBounds.ForkBoundingParent();
        selectedClip.fixedHeight = SelectedVisibleRows * pitch + 2 * selectedBounds.fixedPaddingY + 4;
        var selectedScroll = ElementBounds.Fixed(gridWidth + 8, y, 16, SelectedVisibleRows * pitch);
        y += SelectedVisibleRows * pitch + 10;

        var patternsLabel = ElementBounds.Fixed(0, y + 4, 80, 20);
        var noPatterns = ElementBounds.Fixed(84, y + 5, width - 84, 20);
        var chips = new List<(string Pattern, ElementBounds Bounds)>();
        var chipFont = CairoFont.WhiteSmallText();
        double cx = 84, cy = y;
        foreach (string p in patterns)
        {
            double w = Math.Min(width - 84, GuiElementButtonLabel.WidthFor(p, chipFont));
            if (cx + w > width && cx > 84)
            {
                cx = 84;
                cy += 30;
            }
            chips.Add((p, ElementBounds.Fixed(cx, cy, w, 26)));
            cx += w + 6;
        }
        // Two lines of patterns fit; the most a query uses is MaxItemPatterns
        y = Math.Max(y + 60, cy + 34);

        var clearButton = ElementBounds.Fixed(0, y, 140, 28);
        var doneButton = ElementBounds.Fixed(width - 140, y, 140, 28);

        SingleComposer?.Dispose();
        var composer = capi.Gui.CreateCompo("auditmanager-itempicker", dialogBounds)
            .AddShadedDialogBG(bgBounds)
            .AddDialogTitleBar(DialogTitle, () => TryClose())
            .BeginChildElements(bgBounds)
                .AddTextInput(searchBounds, OnSearchChanged, font, "search")
                .AddSwitch(OnLoggedOnly, loggedSwitch, "loggedonly", 26)
                .AddStaticText(Lang.Get("auditmanager:items-loggedonly"), font, loggedLabel)
                .AddDynamicText("", CairoFont.WhiteDetailText(), statusBounds, "status")
                .AddInset(resultClip.FlatCopy().FixedGrow(4).WithFixedOffset(-2, -2), 2)
                .BeginClip(resultClip)
                    .AddItemSlotGrid(resultInventory, _ => { }, Columns, resultBounds, "results")
                .EndClip()
                .AddAreaScrollbar(OnResultScroll, resultScroll, resultClip, "resultscroll")
                .AddSmallButton(Lang.Get("auditmanager:items-addpattern"), OnAddPattern, patternButton, EnumButtonStyle.Small, "addpattern")
                .AddSmallButton(Lang.Get("auditmanager:items-selectall"), OnSelectAll, allButton, EnumButtonStyle.Small, "selectall")
                .AddDynamicText("", font, selectedLabel, "selectedlabel")
                .AddInset(selectedClip.FlatCopy().FixedGrow(4).WithFixedOffset(-2, -2), 2)
                .BeginClip(selectedClip)
                    .AddItemSlotGrid(selectedInventory, _ => { }, Columns, selectedBounds, "selected")
                .EndClip()
                .AddAreaScrollbar(OnSelectedScroll, selectedScroll, selectedClip, "selectedscroll")
                .AddStaticText(Lang.Get("auditmanager:items-patterns"), font, patternsLabel);
        for (int i = 0; i < chips.Count; i++)
        {
            string p = chips[i].Pattern;
            composer.AddRemoveChip(p, chipFont, () => RemovePattern(p), chips[i].Bounds, "pattern" + i);
        }
        if (chips.Count == 0)
        {
            composer.AddStaticText(Lang.Get("auditmanager:items-nopatterns"), CairoFont.WhiteDetailText(), noPatterns);
        }
        composer
                .AddSmallButton(Lang.Get("auditmanager:items-clear"), OnClearAll, clearButton, EnumButtonStyle.Small, "clear")
                .AddSmallButton(Lang.Get("auditmanager:items-done"), () => TryClose(), doneButton, EnumButtonStyle.Normal, "done")
            .EndChildElements();
        SingleComposer = composer.Compose(focusFirstElement: false);

        SingleComposer.GetTextInput("search").SetPlaceHolderText(Lang.Get("auditmanager:items-search"));
        SingleComposer.GetTextInput("search").SetValue(search, false);
        SingleComposer.GetSwitch("loggedonly").SetValue(loggedOnly);

        // Display only: a click selects or removes the item and never moves it into the cursor
        SingleComposer.GetSlotGrid("results").CanClickSlot = slot =>
        {
            capi.Event.EnqueueMainThreadTask(() => OnResultClicked(slot), "auditmanager-itempick");
            return false;
        };
        SingleComposer.GetSlotGrid("selected").CanClickSlot = slot =>
        {
            capi.Event.EnqueueMainThreadTask(() => OnSelectedClicked(slot), "auditmanager-itemunpick");
            return false;
        };

        RefreshResults(resetScroll: true);
        RefreshSelected();
    }

    // ---- Results ----

    private void OnSearchChanged(string value)
    {
        if (value == search) return;
        search = value;
        if (searchCallbackId != 0) capi.Event.UnregisterCallback(searchCallbackId);
        searchCallbackId = capi.Event.RegisterCallback(_ =>
        {
            searchCallbackId = 0;
            note = "";
            if (IsOpened()) RefreshResults(resetScroll: true);
        }, SearchDelayMs);
    }

    private void OnLoggedOnly(bool on)
    {
        loggedOnly = on;
        RefreshResults(resetScroll: true);
    }

    private void OnCatalogChanged()
    {
        if (!IsOpened() || SingleComposer == null) return;
        // While building this fires every frame: refresh a few times a second, and once more when done
        long now = Environment.TickCount64;
        if (!catalog.IsBuilt && now - lastBuildRefreshMs < BuildRefreshMs) return;
        lastBuildRefreshMs = now;
        RefreshResults(resetScroll: false);
        RefreshSelected();
    }

    /// <summary>Runs the search and fills the result slots, the selected ones on a green background.</summary>
    private void RefreshResults(bool resetScroll)
    {
        if (SingleComposer == null) return;
        var (found, total) = catalog.Search(search, loggedOnly, MaxResults);
        results.Clear();
        results.AddRange(found);
        totalResults = total;
        FillResultSlots();

        var grid = SingleComposer.GetSlotGrid("results");
        grid.FilterItemsBySearchText("");
        UpdateGridHeight(grid, resultBounds!);
        var bar = SingleComposer.GetScrollbar("resultscroll");
        bar.SetHeights((float)(VisibleRows * Pitch), (float)Math.Max(VisibleRows * Pitch, RowsOf(results.Count) * Pitch));
        if (resetScroll || bar.CurrentYPosition > RowsOf(results.Count) * Pitch)
        {
            bar.CurrentYPosition = 0;
            OnResultScroll(0);
        }
        UpdateStatus();
    }

    private void FillResultSlots()
    {
        for (int i = 0; i < MaxResults; i++)
        {
            var slot = resultInventory[i];
            if (i < results.Count)
            {
                slot.Itemstack = catalog.StackAt(results[i]);
                slot.HexBackgroundColor = codes.Contains(catalog.CodeAt(results[i])) ? SelectedColor : null;
            }
            else
            {
                slot.Itemstack = null;
                slot.HexBackgroundColor = null;
            }
        }
    }

    /// <summary>Only the backgrounds changed (a selection). The grid reads them as it draws, so nothing is rebuilt.</summary>
    private void RefreshResultBackgrounds()
    {
        for (int i = 0; i < results.Count; i++)
        {
            resultInventory[i].HexBackgroundColor = codes.Contains(catalog.CodeAt(results[i])) ? SelectedColor : null;
        }
    }

    private void OnResultClicked(int renderedIndex)
    {
        var grid = SingleComposer?.GetSlotGrid("results");
        if (grid == null || renderedIndex < 0 || renderedIndex >= grid.renderedSlots.Count) return;
        int slot = grid.renderedSlots.GetKeyAtIndex(renderedIndex);
        if (slot < 0 || slot >= results.Count) return;
        string code = catalog.CodeAt(results[slot]);
        if (!codes.Remove(code))
        {
            if (codes.Count >= AuditQueryRequest.MaxItemCodes)
            {
                note = Lang.Get("auditmanager:items-toomany", AuditQueryRequest.MaxItemCodes);
                UpdateStatus();
                return;
            }
            codes.Add(code);
        }
        note = "";
        SelectionChanged();
    }

    private bool OnSelectAll()
    {
        int added = 0;
        bool full = false;
        foreach (int i in catalog.AllMatches(search, loggedOnly))
        {
            if (codes.Count >= AuditQueryRequest.MaxItemCodes)
            {
                full = true;
                break;
            }
            if (codes.Add(catalog.CodeAt(i))) added++;
        }
        note = full ? Lang.Get("auditmanager:items-toomany", AuditQueryRequest.MaxItemCodes) : Lang.Get("auditmanager:items-added", added);
        SelectionChanged();
        return true;
    }

    // ---- Selection ----

    private void RefreshSelected()
    {
        if (SingleComposer == null) return;
        selectedShown.Clear();
        int unknown = 0;
        // Shown in the order they were picked is not kept by the set: sort by name so the strip is easy to scan
        var shown = new List<(string Code, ItemStack Stack)>();
        foreach (string code in codes)
        {
            var stack = catalog.StackOf(code);
            if (stack == null) unknown++;
            else shown.Add((code, stack));
        }
        shown.Sort((a, b) => string.Compare(a.Stack.GetName(), b.Stack.GetName(), StringComparison.CurrentCultureIgnoreCase));
        for (int i = 0; i < selectedInventory.Count; i++)
        {
            if (i < shown.Count)
            {
                selectedInventory[i].Itemstack = shown[i].Stack;
                selectedShown.Add(shown[i].Code);
            }
            else selectedInventory[i].Itemstack = null;
        }

        var grid = SingleComposer.GetSlotGrid("selected");
        grid.FilterItemsBySearchText("");
        UpdateGridHeight(grid, selectedBounds!);
        var bar = SingleComposer.GetScrollbar("selectedscroll");
        float visible = (float)(SelectedVisibleRows * Pitch);
        float total = (float)Math.Max(visible, RowsOf(shown.Count) * Pitch);
        bar.SetHeights(visible, total);
        if (bar.CurrentYPosition > total - visible)
        {
            bar.CurrentYPosition = Math.Max(0, total - visible);
        }
        OnSelectedScroll(bar.CurrentYPosition);

        string label = codes.Count == 0 ? Lang.Get("auditmanager:items-noneselected") : Lang.Get("auditmanager:items-selected", codes.Count);
        if (unknown > 0) label += "  " + Lang.Get("auditmanager:items-unknown", unknown);
        SingleComposer.GetDynamicText("selectedlabel").SetNewText(label);
    }

    private void OnSelectedClicked(int renderedIndex)
    {
        var grid = SingleComposer?.GetSlotGrid("selected");
        if (grid == null || renderedIndex < 0 || renderedIndex >= grid.renderedSlots.Count) return;
        int slot = grid.renderedSlots.GetKeyAtIndex(renderedIndex);
        if (slot < 0 || slot >= selectedShown.Count) return;
        codes.Remove(selectedShown[slot]);
        note = "";
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        RefreshSelection();
        onChanged?.Invoke();
    }

    /// <summary>Shows the filter's items as they are now, after they changed here or elsewhere while the menu is open.</summary>
    public void RefreshSelection()
    {
        if (!IsOpened()) return;
        RefreshResultBackgrounds();
        RefreshSelected();
        UpdateStatus();
    }

    // ---- Patterns ----

    private bool OnAddPattern()
    {
        string p = search.Trim();
        if (p.Length == 0)
        {
            note = Lang.Get("auditmanager:items-typefirst");
        }
        else if (patterns.Count >= AuditQueryRequest.MaxItemPatterns)
        {
            note = Lang.Get("auditmanager:items-toomanypatterns", AuditQueryRequest.MaxItemPatterns);
        }
        else if (!patterns.Contains(p, StringComparer.OrdinalIgnoreCase))
        {
            patterns.Add(p);
            note = "";
            onChanged?.Invoke();
            RecomposeLater();
            return true;
        }
        UpdateStatus();
        return true;
    }

    private bool RemovePattern(string p)
    {
        patterns.Remove(p);
        onChanged?.Invoke();
        RecomposeLater();
        return true;
    }

    private bool OnClearAll()
    {
        codes.Clear();
        patterns.Clear();
        note = "";
        onChanged?.Invoke();
        RecomposeLater();
        return true;
    }

    /// <summary>The pattern buttons are part of the layout. The click is still being handled: rebuild after it returns.</summary>
    private void RecomposeLater()
    {
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (!IsOpened()) return;
            float scroll = SingleComposer?.GetScrollbar("resultscroll")?.CurrentYPosition ?? 0;
            Compose();
            var bar = SingleComposer!.GetScrollbar("resultscroll");
            bar.CurrentYPosition = Math.Min(scroll, Math.Max(0, (float)((RowsOf(results.Count) - VisibleRows) * Pitch)));
            OnResultScroll(bar.CurrentYPosition);
        }, "auditmanager-itempicker");
    }

    // ---- Helpers ----

    private void UpdateStatus()
    {
        if (SingleComposer == null) return;
        string text;
        if (!catalog.IsBuilt) text = Lang.Get("auditmanager:items-loading", (int)(catalog.Progress * 100));
        else if (totalResults == 0) text = Lang.Get(loggedOnly && !catalog.HasLoggedCodes ? "auditmanager:items-waitlogged" : "auditmanager:items-noresults");
        else if (totalResults > results.Count) text = Lang.Get("auditmanager:items-capped", results.Count, totalResults);
        else text = Lang.Get("auditmanager:items-results", totalResults);
        // The pattern this search would add, so it's clear what "Add as pattern" does
        string p = search.Trim();
        if (p.Length > 0 && note.Length == 0) text += "  " + Lang.Get("auditmanager:items-patternhint", p);
        if (note.Length > 0) text += "  " + note;
        SingleComposer.GetDynamicText("status").SetNewText(text);
    }

    private static int RowsOf(int count) => (count + Columns - 1) / Columns;

    /// <summary>The grid is as tall as the rows it shows, so clicks and the clip match what is drawn.</summary>
    private static void UpdateGridHeight(GuiElementItemSlotGrid grid, ElementBounds bounds)
    {
        int rows = Math.Max(1, RowsOf(grid.renderedSlots.Count));
        bounds.fixedHeight = ElementStdBounds.SlotGrid(EnumDialogArea.None, 0, 0, Columns, rows).fixedHeight;
        bounds.CalcWorldBounds();
    }

    private void OnResultScroll(float value)
    {
        if (resultBounds == null) return;
        resultBounds.fixedY = -value;
        resultBounds.CalcWorldBounds();
    }

    private void OnSelectedScroll(float value)
    {
        if (selectedBounds == null) return;
        selectedBounds.fixedY = -value;
        selectedBounds.CalcWorldBounds();
    }
}

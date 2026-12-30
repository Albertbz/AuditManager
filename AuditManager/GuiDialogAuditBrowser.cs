using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AuditManager;

/// <summary>
/// The admin audit browser. All filtering happens on the server, page by page (keyset paging), so the dialog
/// only ever holds a few pages and browsing never loads the whole log.
/// </summary>
public sealed class GuiDialogAuditBrowser : GuiDialogGeneric, IAuditCellHost, IActionPanelHost
{
    private const double ListWidth = 900;
    // An open actions panel on the left is this wide
    private const double SideWidth = 220;
    // An open filters panel on the right is this wide
    private const double FiltersWidth = 240;
    // A shut panel is only a strip this wide, with its Show button and the number of filters it holds
    private const double StripWidth = 36;
    /// <summary>The square « and » buttons that open and shut the side panels.</summary>
    private const double ToggleSize = 26;
    private const double PanelGap = 20;
    /// <summary>The side panels' frames are a shade lighter than the list's (vanilla's default inset is 0.85), so the log stands out.</summary>
    private const float PanelBrightness = 0.93f;
    /// <summary>How far an open panel's arrow button sits inside the panel's frame (from the frame's outer edge, 7 past its bevel).
    /// A shut strip's arrow is in the same place on screen.</summary>
    private const double ToggleInset = 8;
    /// <summary>The right edge of the open Filters frame, from filtersX: it starts 3 left of filtersX.</summary>
    private const double FiltersFrameRight = FiltersWidth - 3;
    /// <summary>The right edge of the shut Filters strip, from filtersX: the strip is centred under its arrow, which sits at
    /// ToggleInset - 1.</summary>
    private const double FiltersStripRight = ToggleInset - 1 + ToggleSize / 2 + StripWidth / 2;
    // The list is the same height whichever panels are open
    private const double ListHeight = 510;
    private const int FilterDelayMs = 400;
    // Most rows the list shows (a stack is one row); when exceeded, the newest are dropped from the top
    private const int MaxRows = 1000;
    // Most entries kept client side, however few rows they stack into
    private const int MaxEntries = 10000;

    /// <summary>-1 = anywhere, 0 = exactly the location block, otherwise the blocks within that distance of the location (a ball).
    /// The radius slider steps through these in order, so its index is an index into this array.
    /// Each step is about 1.5x the last (1 block apart at the small end), so there is a stop halfway between each doubling.</summary>
    internal static readonly int[] RadiusPresets = { -1, 0, 1, 2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 256, 384, 512 };
    private const int RadiusAnyIndex = 0;
    private const int RadiusExactIndex = 1;

    private readonly Action<AuditQueryRequest> sendQuery;
    private readonly Action<GiveStackRequest> sendGive;
    private readonly Action<TeleportRequest> sendTeleport;
    private readonly DummyInventory dummyInventory;
    private List<ActionInfoDto> actions = new();
    private int pageSize = 50;

    private readonly List<AuditEntryView> rows = new();
    /// <summary>The rows the list shows: <see cref="rows"/> with similar ones stacked (see <see cref="RowStacking"/>), and the members of open stacks under them.</summary>
    private readonly List<AuditEntryView> displayRows = new();
    /// <summary>The indices into <see cref="rows"/> behind each shown row, newest first (one each when nothing stacks).</summary>
    private readonly List<List<int>> displayGroups = new();
    /// <summary>The rows at the top and bottom of the list saying there are more entries to load that way (see <see cref="AuditEdgeCell"/>).</summary>
    private readonly AuditEntryView newerEdge = new() { Entry = new AuditEntryDto(), Edge = -1 };
    private readonly AuditEntryView olderEdge = new() { Entry = new AuditEntryDto(), Edge = 1 };
    /// <summary>Open stacks, by the id of their newest entry, so loading more or redrawing keeps them open.</summary>
    private readonly HashSet<long> expandedStacks = new();
    /// <summary>The rows on screen are a trail: its hops are never stacked.</summary>
    private bool showingTrail;
    private int serial;
    private bool loading;
    private long nextBeforeId;
    /// <summary>The newest entry still loaded after newer ones were dropped from the top, so scrolling up loads them back; 0 when the top is the newest.</summary>
    private long newerAfterId;
    /// <summary>The page on its way is one of newer entries (see <see cref="LoadNewer"/>).</summary>
    private bool loadingNewer;
    /// <summary>The page on its way continues the list downwards (see <see cref="LoadMore"/>).</summary>
    private bool loadingOlder;
    private string status = "";

    // Filters
    private string playerFilter = "";
    private string textFilter = "";
    /// <summary>The item filter: exact codes picked in the item menu, and patterns matching every code containing them.</summary>
    private readonly HashSet<string> selectedItemCodes = new(StringComparer.Ordinal);
    private readonly List<string> itemPatterns = new();
    /// <summary>Time bounds in local time, as the calendar picker writes them (see <see cref="AuditTimeInput"/>). Empty means open.</summary>
    private string fromFilter = "";
    private string toFilter = "";
    /// <summary>Selected action codes; empty means all actions.</summary>
    private readonly HashSet<string> selectedActions = new();
    private int radiusIndex = RadiusAnyIndex;
    /// <summary>Centre of the area filter (absolute coordinates); null means around the admin.</summary>
    private BlockPos? location;
    private long filterCallbackId;

    // Follow (see FollowModes): one stack's trail or every stack like it, from (followEntryId, followStackIndex), or an entity
    private int followMode;
    private long followEntryId;
    private int followStackIndex;
    private long followEntityId;
    /// <summary>The player followed, when the entity is one.</summary>
    private string? followPlayerUid;
    private string followName = "";
    /// <summary>The ways chosen at a trail's forks (see <see cref="AuditQueryRequest.TrailChoices"/>).</summary>
    private readonly List<long> trailChoices = new();
    /// <summary>The newest row of what is followed: where it was last seen, for the bar's text and its Go there button.</summary>
    private AuditEntryDto? lastSeenEntry;
    private string lastSeenText = "";
    /// <summary>The bar above the list while following: what is followed, where it was last seen, and its buttons.</summary>
    private const double FollowBarHeight = 58;

    // Back and forward (see ViewHistory): the views left for another, with their rows and where the list was scrolled to
    private const int HistorySize = 20;
    private readonly ViewHistory<ViewSnapshot> history = new(HistorySize);
    /// <summary>The filters the rows on screen were queried with; null until the first answer.</summary>
    private ViewFilters? shownFilters;
    /// <summary>The filters of the fresh query on its way.</summary>
    private ViewFilters? pendingFilters;
    /// <summary>
    /// Where the view on screen is scrolled to: set when the admin scrolls or the rows change, and not when the dialog is
    /// rebuilt. A rebuild starts the list at the top, and many changes rebuild before their query is answered (an action
    /// picked from a row, following, a time picked) or reopen the browser, so the scrollbar no longer says where the view was.
    /// </summary>
    private float shownScroll;

    // The per-client settings, and the Settings dialog that changes them
    private readonly AuditClientSettings settings;
    private GuiDialogAuditSettings? settingsDialog;
    // A block was picked or inspected for the next opening, so the location stays when the filters are cleared
    private bool keepLocationOnOpen;

    // Waiting for the admin to click a block in the world
    private bool picking;

    private GuiElementCellList<AuditEntryView>? listElem;
    private ElementBounds? clipBounds;
    private GuiDialogAuditStack? stackDialog;
    private GuiDialogAuditTimePicker? timePicker;
    private readonly AuditItemCatalog itemCatalog;
    private GuiDialogAuditItemPicker? itemPicker;
    // The menu a row's coordinates open: teleport there or set them as the location
    private GuiDialogAuditRowMenu? rowMenu;

    // World outlines (client only): the area a chosen location searches, and the block of the row under the mouse
    private readonly AuditOutline outline;
    private AuditEntryView? hoveredRow;

    public override string ToggleKeyCombinationCode => AuditManagerModSystem.HotkeyCode;
    public override bool PrefersUngrabbedMouse => true;
    // Hidden while the peek key is held, and the mouse goes past it (see AuditPeek)
    public override bool ShouldReceiveMouseEvents() => base.ShouldReceiveMouseEvents() && !AuditPeek.IsActive(capi);

    /// <summary>How long the mouse must be off the browser before it fades, so passing between it and a popup doesn't flicker.</summary>
    private const long FadeDelayMs = 300;
    private long mouseLastOverMs;

    public override void OnRenderGUI(float deltaTime)
    {
        if (AuditPeek.IsActive(capi)) return;
        // Drawn before its popups (they are above it), so they all draw with the opacity worked out here
        AuditOpacity.Update(TargetOpacity(), deltaTime);
        AuditOpacity.Draw(() => base.OnRenderGUI(deltaTime));
    }

    /// <summary>The opacity from Settings, or faded further while the mouse is away from the browser and its popups, if Settings says so.</summary>
    private float TargetOpacity()
    {
        float chosen = settings.Opacity / 100f;
        if (!settings.FadeWhenMouseAway) return chosen;
        long now = capi.ElapsedMilliseconds;
        // A held button is a drag (a slider, the scrollbar) that may have left the dialog: stay as it is until it lets go
        if (MouseOverAny() || capi.Input.MouseButton.Left || capi.Input.MouseButton.Right) mouseLastOverMs = now;
        return now - mouseLastOverMs > FadeDelayMs ? Math.Min(chosen, AuditOpacity.AwayOpacity) : chosen;
    }

    /// <summary>Whether the mouse is on the browser or one of its open popups.</summary>
    private bool MouseOverAny()
    {
        int x = capi.Input.MouseX, y = capi.Input.MouseY;
        return Over(this) || Over(stackDialog) || Over(timePicker) || Over(itemPicker) || Over(settingsDialog) || Over(rowMenu);

        bool Over(GuiDialog? dialog) => dialog?.IsOpened() == true && dialog.SingleComposer?.Bounds.PointInside(x, y) == true;
    }

    public override double DrawOrder => 0.2;

    /// <summary>
    /// Depth this dialog takes before the next one is drawn over it. Its rows draw item counts at z 300 and the
    /// sticky day header at z 602, so the default 150 let those show through popups opened on top.
    /// </summary>
    public override float ZSize => 700f;

    public object? PressedCell { get; set; }

    public bool InputBlocked
    {
        get
        {
            if (SingleComposer == null) return false;
            // Mouse moves go to the topmost dialog under the mouse and stop there. If the last one we were given isn't
            // where the mouse is now, another dialog (e.g. the logged items popup) is on top of us at that spot.
            return capi.Input.MouseX != lastMouseX || capi.Input.MouseY != lastMouseY;
        }
    }

    private int lastMouseX = int.MinValue;
    private int lastMouseY = int.MinValue;

    public override void OnMouseMove(MouseEvent args)
    {
        lastMouseX = args.X;
        lastMouseY = args.Y;
        base.OnMouseMove(args);
    }

    public GuiDialogAuditBrowser(ICoreClientAPI capi, Action<AuditQueryRequest> sendQuery, Action<GiveStackRequest> sendGive, Action<TeleportRequest> sendTeleport,
        AuditItemCatalog itemCatalog)
        : base(Lang.Get("auditmanager:title"), capi)
    {
        this.itemCatalog = itemCatalog;
        this.sendQuery = sendQuery;
        this.sendGive = sendGive;
        this.sendTeleport = sendTeleport;
        dummyInventory = new DummyInventory(capi, 1);
        outline = new AuditOutline(capi);
        settings = new AuditClientSettings(capi);
        capi.Event.MouseDown += OnWorldMouseDown;
    }

    public void SetActions(List<ActionInfoDto> list, int serverPageSize)
    {
        actions = list ?? new List<ActionInfoDto>();
        if (serverPageSize > 0) pageSize = serverPageSize;
    }

    /// <summary>Shows what happened at exactly this block (absolute position). Applied on the next open/query.</summary>
    public void InspectBlock(BlockPos pos)
    {
        location = pos.Copy();
        radiusIndex = RadiusExactIndex;
        UpdateSearchOutline();
        if (IsOpened())
        {
            Compose();
            RunQuery(true);
        }
        else
        {
            // The browser opens after this (a server answer may come first): keep the block through that opening
            keepLocationOnOpen = true;
        }
    }

    public override void OnGuiOpened()
    {
        picking = false;
        if (settings.ClearFiltersOnOpen) ClearFilters(keepLocation: keepLocationOnOpen);
        keepLocationOnOpen = false;
        // Opens solid at the chosen opacity, wherever the mouse is
        mouseLastOverMs = capi.ElapsedMilliseconds;
        AuditOpacity.Snap(settings.Opacity / 100f);
        Compose();
        RunQuery(fresh: true);
        base.OnGuiOpened();
        UpdateSearchOutline();
    }

    /// <summary>Empties the filters. The location goes too, unless a block was just picked or inspected for this opening.</summary>
    private void ClearFilters(bool keepLocation)
    {
        playerFilter = "";
        textFilter = "";
        selectedItemCodes.Clear();
        itemPatterns.Clear();
        fromFilter = "";
        toFilter = "";
        selectedActions.Clear();
        ResetFollow();
        if (keepLocation) return;
        location = null;
        radiusIndex = RadiusAnyIndex;
    }

    public override void OnGuiClosed()
    {
        ClearHovers();
        UpdateSearchOutline();
        // Shown again by the query the next opening runs
        outline.SetTrail(null);
        PressedCell = null;
        stackDialog?.TryClose();
        timePicker?.TryClose();
        itemPicker?.TryClose();
        settingsDialog?.TryClose();
        rowMenu?.TryClose();
        base.OnGuiClosed();
    }

    public override void OnMouseDown(MouseEvent args)
    {
        // A new press: forget the row of the previous one, the row under the mouse claims it again if it gets the press
        PressedCell = null;
        // A press elsewhere in the browser dismisses the row menu (another row's coordinates or player open it again)
        if (rowMenu?.IsOpened() == true && !rowMenu.IsInside(args.X, args.Y)) rowMenu.TryClose();
        // The mouse's side buttons go back and forward, as in a web browser
        if (args.Button is EnumMouseButton.Button4 or EnumMouseButton.Button5 && SingleComposer?.Bounds.PointInside(args.X, args.Y) == true)
        {
            args.Handled = true;
            Navigate(back: args.Button == EnumMouseButton.Button4);
            return;
        }
        base.OnMouseDown(args);
    }

    // ---- Layout ----

    private void Compose()
    {
        ClearHovers();
        PressedCell = null;
        var font = CairoFont.WhiteSmallText();
        bool actionsOpen = settings.ActionsPanelOpen;
        bool filtersOpen = settings.FiltersPanelOpen;
        // The dialog is centred on the screen, so a wider frame would push the list sideways. Shifting it by half the difference
        // in the panels' widths keeps the list where it is with both panels shut, and an open panel grows the frame outwards.
        // The dialog is as wide as its furthest right edge (left of 0 doesn't count), so on the right this is the real edge of the
        // Filters frame or strip, measured from filtersX; on the left it is how far the list sits from the dialog's left edge
        double shift = ((filtersOpen ? FiltersFrameRight : FiltersStripRight) - (actionsOpen ? SideWidth : StripWidth)) / 2;
        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle).WithFixedAlignmentOffset(shift, 0);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        double top = GuiStyle.TitleBarHeight + 5;
        double y = top;
        // The list starts right of the actions column. A shut panel is only a strip, so the list moves left and the dialog narrows
        double mainX = (actionsOpen ? SideWidth : StripWidth) + PanelGap;
        // The list stays put on screen, so the dialog grows to the left by as much as the list sits further right than with the
        // Actions panel shut. The background texture tiles from the dialog's left edge: move it right by that much so it stays still
        double backgroundShift = mainX - (StripWidth + PanelGap);
        // The scrollbar hangs off the clip, so it doesn't count towards the dialog's size: keep it inside the buttons' edge
        // While following, the bar takes the top of the list's space, so the frames around it keep their height
        bool following = followMode != FollowModes.None;
        double bar = following ? FollowBarHeight : 0;
        var followTitle = ElementBounds.Fixed(mainX, y + 4, ListWidth - 290, 20);
        var followSeen = ElementBounds.Fixed(mainX, y + 30, ListWidth - 140, 20);
        var followModeBounds = ElementBounds.Fixed(mainX + ListWidth - 280, y, 160, 24);
        var followStopBounds = ElementBounds.Fixed(mainX + ListWidth - 110, y, 110, 24);
        var followGoBounds = ElementBounds.Fixed(mainX + ListWidth - 110, y + 28, 110, 24);
        y += bar;
        var listBounds = ElementBounds.Fixed(mainX, y, ListWidth - 24, ListHeight - bar);
        clipBounds = listBounds.ForkBoundingParent();
        var insetBounds = listBounds.FlatCopy().FixedGrow(6).WithFixedOffset(-3, -3);
        var scrollbarBounds = insetBounds.CopyOffsetedSibling(insetBounds.fixedWidth + 2).WithFixedWidth(16);
        y += ListHeight - bar + 12;

        // The footer under the list: Settings, Back and Forward, then the status centred in the gap up to Refresh, then Refresh.
        // The gap is 10 from each button, so the longest message (an error) still fits on its line
        var settingsBounds = ElementBounds.Fixed(mainX, y, 120, 26);
        var backBounds = ElementBounds.Fixed(mainX + 126, y, 32, 26);
        var forwardBounds = ElementBounds.Fixed(mainX + 162, y, 32, 26);
        var statusBounds = ElementBounds.Fixed(mainX + 204, y + 4, ListWidth - 334, 24);
        var refreshBounds = ElementBounds.Fixed(mainX + ListWidth - 120, y, 120, 26);
        // The side panels are frames as tall as the list's frame: their header (title, hint and arrow) is inside at the top,
        // above a divider, and their contents below it
        double panelsTop = top - 3;
        double panelsBottom = top + ListHeight + 3;
        double headerDividerY = top + 47;
        double panelTop = top + 53;
        // The contents stop this far above the frame's bottom edge
        double panelBottom = panelsBottom - 6;

        // Each arrow button sits on the strip's or panel's side next to the list, in the same place on screen open or shut
        // (the list never moves), so clicking it again undoes the click. Open, it sits inside the panel's frame, 7 in from its edge.
        // Shut, the strip's count and name are centred under it
        double stripButtonX = (StripWidth - ToggleSize) / 2 - ToggleInset;
        double stripX = -ToggleInset;

        // Actions panel on the left. The frame spans -3 to SideWidth - 3, so it is as far from the list as the Filters frame.
        // Its header has the arrow next to the list and the title and hint centred over the frame. Clear sits at the bottom
        // of the frame, under the actions, as Anywhere ends the Filters panel
        double actionsToggleX = SideWidth - StripWidth + stripButtonX;
        var actionsToggle = ElementBounds.Fixed(actionsToggleX, top, ToggleSize, ToggleSize);
        var actionsLabel = ElementBounds.Fixed(-3, top + 2, SideWidth, 20);
        var actionsHint = ElementBounds.Fixed(-3, top + 24, SideWidth, 18);
        var panelInset = ElementBounds.Fixed(-3, panelsTop, SideWidth, panelsBottom - panelsTop);
        var actionsDivider = ElementBounds.Fixed(1, headerDividerY, SideWidth - 8, 2);
        var actionsClear = ElementBounds.Fixed(3, panelBottom - 26, SideWidth - 12, 26);
        // The actions list stops above Clear. Its scrollbar is only as tall as the list, with a gap between the two
        double actionsListHeight = panelBottom - 26 - 6 - panelTop;
        var panelBounds = ElementBounds.Fixed(3, panelTop, SideWidth - 34, actionsListHeight);
        var panelClipBounds = panelBounds.ForkBoundingParent();
        panelClip = actionsOpen ? panelClipBounds : null;
        var panelScroll = ElementBounds.Fixed(SideWidth - 25, panelTop, 16, actionsListHeight);
        // Shut, the panel is a strip: its arrow button at the top, the number of selected actions under it, then its name on its side
        var actionsStripToggle = ElementBounds.Fixed(stripButtonX, top, ToggleSize, ToggleSize);
        var actionsStripCount = ElementBounds.Fixed(stripX, top + ToggleSize + 4, StripWidth, 18);
        var actionsStripLabel = ElementBounds.Fixed(stripX, top + ToggleSize + 28, StripWidth, 120);

        // Filters panel on the right, the mirror of the actions panel. The frame starts 3 left of filtersX, so it is as far from the list
        double filtersX = mainX + ListWidth + PanelGap;
        double filtersToggleX = filtersX + ToggleInset - 1;
        var filtersToggle = ElementBounds.Fixed(filtersToggleX, top, ToggleSize, ToggleSize);
        var filtersLabel = ElementBounds.Fixed(filtersX - 3, top + 2, FiltersWidth, 20);
        var filtersHint = ElementBounds.Fixed(filtersX - 3, top + 24, FiltersWidth, 18);
        var filtersInset = ElementBounds.Fixed(filtersX - 3, panelsTop, FiltersWidth, panelsBottom - panelsTop);
        var filtersDivider = ElementBounds.Fixed(filtersX + 1, headerDividerY, FiltersWidth - 8, 2);
        // Shut, the panel is a strip like the actions one, with the number of set filters under its arrow and then its name
        var filtersStripToggle = ElementBounds.Fixed(filtersToggleX, top, ToggleSize, ToggleSize);
        double filtersStripX = filtersToggleX + ToggleSize / 2 - StripWidth / 2;
        var filtersStripCount = ElementBounds.Fixed(filtersStripX, top + ToggleSize + 4, StripWidth, 18);
        var filtersStripLabel = ElementBounds.Fixed(filtersStripX, top + ToggleSize + 28, StripWidth, 120);
        // 8 inside the frame on both sides
        double cx = filtersX + 5, cw = FiltersWidth - 16;
        double fy = panelTop + 8;

        // Each filter is a small label with its box right under it. A divider separates the groups: text, items, time, location
        var playerLabel = ElementBounds.Fixed(cx, fy, cw, 18);
        var playerBounds = ElementBounds.Fixed(cx, fy + 20, cw, 28);
        fy += 62;
        var textLabel = ElementBounds.Fixed(cx, fy, cw, 18);
        var textBounds = ElementBounds.Fixed(cx, fy + 20, cw, 28);
        var textDivider = ElementBounds.Fixed(cx, fy + 58, cw, 2);
        fy += 68;
        // The item filter's summary, then the button that opens the item menu and one that clears the filter
        var itemLabel = ElementBounds.Fixed(cx, fy, cw, 18);
        var itemBounds = ElementBounds.Fixed(cx, fy + 20, cw - 34, 28);
        var itemClearBounds = ElementBounds.Fixed(cx + cw - 28, fy + 20, 28, 28);
        var itemDivider = ElementBounds.Fixed(cx, fy + 58, cw, 2);
        fy += 68;

        // Time range: the hint first, then each box, which opens a calendar for picking its time (local). The hint is narrower
        // than the panel so its two lines break evenly, and the From and To labels are centred on their boxes
        var rangeHint = ElementBounds.Fixed(cx, fy - 2, cw - 44, 32);
        fy += 32;
        var fromLabel = ElementBounds.Fixed(cx, fy + 7, 40, 18);
        var fromBounds = ElementBounds.Fixed(cx + 44, fy, cw - 44, 28);
        fy += 34;
        var toLabel = ElementBounds.Fixed(cx, fy + 7, 40, 18);
        var toBounds = ElementBounds.Fixed(cx + 44, fy, cw - 44, 28);
        var timeDivider = ElementBounds.Fixed(cx, fy + 39, cw, 2);
        fy += 50;

        // Location: the text (up to two lines), then the radius it covers, then where to centre it
        var locationText = ElementBounds.Fixed(cx, fy, cw, 36);
        fy += 38;
        var radiusLabel = ElementBounds.Fixed(cx, fy, cw, 18);
        // A slider's handle is taller than its track and is centred on it, so the track sits a little lower
        var radiusBounds = ElementBounds.Fixed(cx, fy + 24, cw, 20);
        fy += 60;
        // Pick block, My position and Anywhere share a row, each as wide as its name needs
        const double LocationGap = 4;
        double pickWidth = 68, hereWidth = 82;
        double clearWidth = cw - pickWidth - hereWidth - 2 * LocationGap;
        var pickBounds = ElementBounds.Fixed(cx, fy, pickWidth, 26);
        var hereBounds = ElementBounds.Fixed(cx + pickWidth + LocationGap, fy, hereWidth, 26);
        var clearBounds = ElementBounds.Fixed(cx + cw - clearWidth, fy, clearWidth, 26);

        SingleComposer?.Dispose();
        // Each panel has an arrow button next to the list. A shut strip's arrow points outwards, to where the panel opens to,
        // and an open panel's arrow points inwards. The strip also names its panel on its side, the letters' tops facing out of the dialog
        var headerFont = CairoFont.WhiteSmallText().WithWeight(Cairo.FontWeight.Bold);
        // An open panel's title and hint are centred over it
        var titleFont = CairoFont.WhiteSmallText().WithWeight(Cairo.FontWeight.Bold).WithOrientation(EnumTextOrientation.Center);
        var hintFont = CairoFont.WhiteDetailText().WithFontSize(12).WithOrientation(EnumTextOrientation.Center);
        // A filter's label is smaller than what is typed or picked in its box
        var labelFont = CairoFont.WhiteDetailText();
        // The three location buttons share a row, so their names are a little smaller than other buttons'
        var rowButtonFont = CairoFont.SmallButtonText(EnumButtonStyle.Small).WithFontSize(13);
        SingleComposer = capi.Gui.CreateCompo("auditmanager-browser", dialogBounds)
            .AddShiftedDialogBG(bgBounds, backgroundShift)
            // The title also says how to see the world behind the browser
            .AddDialogTitleBar(Lang.Get("auditmanager:title-peek", DialogTitle, AuditPeek.KeyName(capi)), () => TryClose())
            .BeginChildElements(bgBounds)
                // Actions column: the panel when open, otherwise the strip
                .AddIf(actionsOpen)
                    .AddInset(panelInset, 3, PanelBrightness)
                    .AddDivider(actionsDivider)
                    .AddStaticText(Lang.Get("auditmanager:filter-actions"), titleFont, actionsLabel)
                    .AddStaticText(Lang.Get("auditmanager:filter-actions-hint"), hintFont, actionsHint)
                    .AddSmallButton(Lang.Get("auditmanager:button-clearactions"), OnClearActions, actionsClear, EnumButtonStyle.Small, "clearactions")
                    .AddSmallButton("»", OnToggleActionsPanel, actionsToggle, EnumButtonStyle.Small, "actionstoggle")
                    .BeginClip(panelClipBounds)
                        .AddCellList(panelBounds, CreateActionCell, BuildActionItems(), "actions")
                    .EndClip()
                    .AddAreaScrollbar(OnActionPanelScroll, panelScroll, panelClipBounds, "actionscroll")
                .EndIf()
                .AddIf(!actionsOpen)
                    .AddSmallButton("«", OnToggleActionsPanel, actionsStripToggle, EnumButtonStyle.Small, "actionstoggle")
                    .AddDynamicText("", CairoFont.WhiteSmallText().WithOrientation(EnumTextOrientation.Center), actionsStripCount, "actionscount")
                    .AddVerticalLabel(Lang.Get("auditmanager:filter-actions"), headerFont, true, () => OnToggleActionsPanel(), actionsStripLabel)
                .EndIf()
                // Filters column: the panel when open, otherwise the strip
                .AddIf(filtersOpen)
                    .AddInset(filtersInset, 3, PanelBrightness)
                    .AddDivider(filtersDivider)
                    .AddDivider(textDivider)
                    .AddDivider(itemDivider)
                    .AddDivider(timeDivider)
                    .AddStaticText(Lang.Get("auditmanager:filters-title"), titleFont, filtersLabel)
                    .AddStaticText(Lang.Get("auditmanager:filters-hint"), hintFont, filtersHint)
                    .AddStaticText(Lang.Get("auditmanager:filter-player"), labelFont, playerLabel)
                    .AddStaticText(Lang.Get("auditmanager:filter-text"), labelFont, textLabel)
                    .AddDynamicText("", labelFont, itemLabel, "itemlabel")
                    .AddStaticText(Lang.Get("auditmanager:filter-radius"), labelFont, radiusLabel)
                    .AddStaticText(Lang.Get("auditmanager:filter-from"), labelFont, fromLabel)
                    .AddStaticText(Lang.Get("auditmanager:filter-to"), labelFont, toLabel)
                    .AddStaticText(Lang.Get("auditmanager:range-hint"), CairoFont.WhiteDetailText().WithFontSize(12), rangeHint)
                    .AddSlider(OnRadiusSlider, radiusBounds, "radius")
                    .AddTextInput(playerBounds, v => OnTextFilterChanged(ref playerFilter, v), font, "player")
                    .AddTextInput(textBounds, v => OnTextFilterChanged(ref textFilter, v), font, "text")
                    .AddSmallButton(Lang.Get("auditmanager:button-chooseitems"), OnChooseItems, itemBounds, EnumButtonStyle.Small, "items")
                    .AddCrossButton(OnClearItems, itemClearBounds, "itemsclear")
                    .AddSmallButton(TimeBoxText(fromFilter), () => { OpenTimePicker(isEnd: false); return true; }, fromBounds, EnumButtonStyle.Small, "from")
                    .AddSmallButton(TimeBoxText(toFilter), () => { OpenTimePicker(isEnd: true); return true; }, toBounds, EnumButtonStyle.Small, "to")
                    .AddDynamicText("", labelFont, locationText, "location")
                    .AddButton(Lang.Get("auditmanager:button-pick"), OnPickBlock, pickBounds, rowButtonFont, EnumButtonStyle.Small, "pick")
                    .AddButton(Lang.Get("auditmanager:button-here"), OnUseMyPosition, hereBounds, rowButtonFont, EnumButtonStyle.Small, "here")
                    .AddButton(Lang.Get("auditmanager:button-clearlocation"), OnClearLocation, clearBounds, rowButtonFont, EnumButtonStyle.Small, "clearlocation")
                    .AddSmallButton("«", OnToggleFiltersPanel, filtersToggle, EnumButtonStyle.Small, "filterstoggle")
                .EndIf()
                .AddIf(!filtersOpen)
                    .AddSmallButton("»", OnToggleFiltersPanel, filtersStripToggle, EnumButtonStyle.Small, "filterstoggle")
                    .AddDynamicText("", CairoFont.WhiteSmallText().WithOrientation(EnumTextOrientation.Center), filtersStripCount, "filterscount")
                    .AddVerticalLabel(Lang.Get("auditmanager:filters-title"), headerFont, false, () => OnToggleFiltersPanel(), filtersStripLabel)
                .EndIf()
                .AddIf(following)
                    .AddDynamicText("", CairoFont.WhiteSmallText().WithWeight(Cairo.FontWeight.Bold), followTitle, "followtitle")
                    .AddDynamicText("", CairoFont.WhiteDetailText(), followSeen, "followseen")
                    .AddSmallButton(Lang.Get("auditmanager:button-unfollow"), OnStopFollow, followStopBounds, EnumButtonStyle.Small, "unfollow")
                    .AddSmallButton(Lang.Get("auditmanager:button-followgo"), OnGoToLastSeen, followGoBounds, EnumButtonStyle.Small, "followgo")
                .EndIf()
                // A container followed from a row stored without its stack has no item to find others like
                .AddIf(followMode is FollowModes.Trail or FollowModes.Similar && followStackIndex >= 0)
                    .AddSmallButton(Lang.Get(followMode == FollowModes.Trail ? "auditmanager:button-followsimilar" : "auditmanager:button-followtrail"),
                        OnToggleFollowMode, followModeBounds, EnumButtonStyle.Small, "followmode")
                .EndIf()
                // The list, its status and the footer buttons
                .AddInset(insetBounds, 3)
                .BeginClip(clipBounds)
                    .AddCellList(listBounds, CreateCell, displayRows, "list")
                .EndClip()
                // The top row's day, kept at the top of the list while scrolling
                .AddInteractiveElement(stickyDay = new StickyDayHeader(capi, ElementBounds.Fixed(0, 0, 0, 0),
                    () => listElem?.elementCells ?? Enumerable.Empty<IGuiElementCell>(), () => clipBounds), "stickyday")
                .AddAreaScrollbar(OnScroll, scrollbarBounds, clipBounds, "scrollbar")
                .AddDynamicText(status, CairoFont.WhiteSmallText().WithOrientation(EnumTextOrientation.Center), statusBounds, "status")
                .AddSmallButton(Lang.Get("auditmanager:button-refresh"), () => { RunQuery(true); return true; }, refreshBounds, EnumButtonStyle.Small, "refresh")
                .AddSmallButton(Lang.Get("auditmanager:button-settings"), OnOpenSettings, settingsBounds, EnumButtonStyle.Small, "settings")
                .AddSmallButton("←", () => { Navigate(back: true); return true; }, backBounds, EnumButtonStyle.Small, "back")
                .AddSmallButton("→", () => { Navigate(back: false); return true; }, forwardBounds, EnumButtonStyle.Small, "forward")
                .AddHoverText(Lang.Get("auditmanager:button-back-hint"), CairoFont.WhiteDetailText(), 260, backBounds.FlatCopy(), "backhint")
                .AddHoverText(Lang.Get("auditmanager:button-forward-hint"), CairoFont.WhiteDetailText(), 260, forwardBounds.FlatCopy(), "forwardhint")
                // Outside the list's clip, so the list can't cut it off
                .AddInteractiveElement(cutTextTooltip = new GuiElementCutTextTooltip(capi, ElementBounds.Fixed(0, 0, 0, 0)), "cuttext")
            .EndChildElements();

        listElem = SingleComposer.GetCellList<AuditEntryView>("list");
        // Set the spacing before BeforeCalcBounds: that is when the cells are made, and each cell keeps the padding the list
        // had then. Rows made by a later ReloadCells must get the same padding, or a recompose (a panel shown or shut) makes them taller
        listElem.UnscaledCellVerPadding = 0;
        listElem.unscaledCellSpacing = 3;
        listElem.BeforeCalcBounds();
        // Null while the actions panel is shut: its list isn't composed then
        actionsList = SingleComposer.GetCellList<ActionPanelItem>("actions");
        if (actionsList != null)
        {
            actionsList.UnscaledCellVerPadding = 0;
            actionsList.UnscaledCellHorPadding = 4;
            actionsList.unscaledCellSpacing = 2;
            actionsList.BeforeCalcBounds();
        }
        SingleComposer.Compose(focusFirstElement: false); // nothing takes focus when the dialog opens, so no element lights up

        if (filtersOpen)
        {
            // The handle is drawn from the value, so set it after composing; the tooltip shows the radius while dragging
            SingleComposer.GetSlider("radius").OnSliderTooltip = index => RadiusName(RadiusPresets[Math.Clamp(index, 0, RadiusPresets.Length - 1)]);
            SyncRadiusSlider();

            SingleComposer.GetTextInput("player").SetValue(playerFilter, false);
            SingleComposer.GetTextInput("text").SetValue(textFilter, false);
            SingleComposer.GetTextInput("player").SetPlaceHolderText(Lang.Get("auditmanager:placeholder-player"));
            SingleComposer.GetTextInput("text").SetPlaceHolderText(Lang.Get("auditmanager:placeholder-text"));
        }
        UpdateScrollbar();
        UpdateStatus();
        UpdateLocationText();
        UpdateItemText();
        UpdatePanelCounts();
        UpdateFollowBar();
        UpdateHistoryButtons();

        if (actionsList != null)
        {
            var actionScroll = SingleComposer.GetScrollbar("actionscroll");
            actionScroll.Bounds.CalcWorldBounds();
            actionScroll.SetHeights((float)panelClipBounds.fixedHeight, (float)actionsList.Bounds.fixedHeight);
        }
    }

    /// <summary>
    /// A text filter box changed. Vanilla's SetValue fires this too, so filling the boxes in <see cref="Compose"/> (the
    /// Filters panel shown, or the dialog rebuilt) calls it with the value they already hold. That changes nothing and
    /// mustn't query: a fresh query would drop the loaded pages and scroll the list back to the top.
    /// </summary>
    private void OnTextFilterChanged(ref string filter, string value)
    {
        if (value == filter) return;
        filter = value;
        ScheduleQuery();
    }

    // ---- Shutting and showing the panels ----

    private bool OnToggleActionsPanel()
    {
        settings.ActionsPanelOpen = !settings.ActionsPanelOpen;
        RecomposeAfterToggle();
        return true;
    }

    private bool OnToggleFiltersPanel()
    {
        settings.FiltersPanelOpen = !settings.FiltersPanelOpen;
        RecomposeAfterToggle();
        return true;
    }

    /// <summary>
    /// Rebuilds the dialog after a panel was shown or shut. The toggle's click is still being handled by the composer, so the
    /// rebuild waits until it returns. The lists keep their scroll position: they are the same height either way.
    /// </summary>
    private void RecomposeAfterToggle()
    {
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (SingleComposer == null || !IsOpened()) return;
            float listScroll = SingleComposer.GetScrollbar("scrollbar")?.CurrentYPosition ?? 0;
            float actionsScroll = SingleComposer.GetScrollbar("actionscroll")?.CurrentYPosition ?? 0;
            Compose();
            // Compose starts the lists at the top: move them back to where they were
            if (listElem != null && clipBounds != null)
            {
                SingleComposer.GetScrollbar("scrollbar").CurrentYPosition = listScroll;
                listElem.Bounds.fixedY = -listScroll;
                listElem.Bounds.CalcWorldBounds();
            }
            if (actionsList != null)
            {
                SingleComposer.GetScrollbar("actionscroll").CurrentYPosition = actionsScroll;
                OnActionPanelScroll(actionsScroll);
            }
        }, "auditmanager-panels");
    }

    /// <summary>How many filters in the Filters panel are set. The radius counts while it is on: around the admin, or a chosen block.</summary>
    private int ActiveFilterCount
    {
        get
        {
            // A trail ignores the other filters, so it is the only one then
            if (followMode == FollowModes.Trail) return 1;
            int count = Radius >= 0 ? 1 : 0;
            if (followMode != FollowModes.None) count++;
            if (selectedItemCodes.Count > 0 || itemPatterns.Count > 0) count++;
            foreach (string value in new[] { playerFilter, textFilter, fromFilter, toFilter })
            {
                if (!string.IsNullOrWhiteSpace(value)) count++;
            }
            return count;
        }
    }

    /// <summary>Writes how many filters each shut panel holds on its strip, so a filter that is out of sight still shows.</summary>
    private void UpdatePanelCounts()
    {
        if (SingleComposer == null || !IsOpened()) return;
        SingleComposer.GetDynamicText("actionscount")?.SetNewText(CountText(selectedActions.Count));
        SingleComposer.GetDynamicText("filterscount")?.SetNewText(CountText(ActiveFilterCount));
    }

    private static string CountText(int count) => count > 0 ? count.ToString() : "";

    // ---- Actions panel ----

    private ElementBounds? panelClip;
    private GuiElementCellList<ActionPanelItem>? actionsList;

    /// <summary>Section headers followed by their actions: the categories, then each supported mod, then Other.</summary>
    private List<ActionPanelItem> BuildActionItems()
    {
        // Selected codes that aren't registered (e.g. picked from a row) still get a line
        var all = actions.ToList();
        foreach (string code in selectedActions)
        {
            if (!all.Any(a => a.Code == code)) all.Add(new ActionInfoDto { Code = code, Category = (int)AuditCategory.Other });
        }

        var items = new List<ActionPanelItem>();
        // Selected actions the server isn't recording go first, so it's clear why nothing new shows up for them
        foreach (var a in all.Where(a => a.DisabledBy != null && selectedActions.Contains(a.Code)).OrderBy(a => ActionName(a.Code)))
        {
            items.Add(new ActionPanelItem { IsNotice = true, Label = Lang.Get("auditmanager:action-disabled", ActionName(a.Code), a.DisabledBy) });
        }
        // "Other" (actions nobody registered) goes last
        // A supported mod's actions are in its own section, whatever their category
        var sections = all.GroupBy(a => (Mod: a.ModName, Category: a.ModName == null ? a.Category : 0))
            .OrderBy(g => g.Key.Mod != null ? 1 : g.Key.Category == (int)AuditCategory.Other ? 2 : 0)
            .ThenBy(g => g.Key.Category).ThenBy(g => g.Key.Mod, StringComparer.CurrentCultureIgnoreCase);
        foreach (var group in sections)
        {
            items.Add(new ActionPanelItem
            {
                Label = group.Key.Mod ?? CategoryName((AuditCategory)group.Key.Category),
                SectionCodes = group.Select(a => a.Code).ToList(),
                SpaceAbove = items.Count > 0,
            });
            foreach (var a in group.OrderBy(a => ActionName(a.Code)))
            {
                items.Add(new ActionPanelItem { Code = a.Code, Label = ActionName(a.Code), DisabledBy = a.DisabledBy });
            }
        }
        return items;
    }

    /// <summary>Rebuilds the panel after the selection changed (the notices at the top depend on it).</summary>
    private void RefreshActionPanel()
    {
        // Toggles arrive from inside the cell list's mouse handling: rebuild its cells after that returns
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (actionsList == null || SingleComposer == null || !IsOpened()) return;
            PressedCell = null;
            actionsList.ReloadCells(BuildActionItems());
            var scroll = SingleComposer.GetScrollbar("actionscroll");
            if (scroll == null || panelClip == null) return;
            scroll.SetHeights((float)panelClip.fixedHeight, (float)actionsList.Bounds.fixedHeight);
            OnActionPanelScroll(scroll.CurrentYPosition);
        }, "auditmanager-actions");
    }

    private IGuiElementCell CreateActionCell(ActionPanelItem item, ElementBounds bounds) => new ActionToggleCell(capi, bounds, item, this);

    private static string CategoryName(AuditCategory c)
    {
        string key = "auditmanager:category-" + c.ToString().ToLowerInvariant();
        return Lang.HasTranslation(key, true, false) ? Lang.Get(key) : c.ToString();
    }

    public bool IsSelected(string code) => selectedActions.Contains(code);

    public void Toggle(string code)
    {
        if (!selectedActions.Remove(code)) selectedActions.Add(code);
        if (actions.Any(a => a.Code == code && a.DisabledBy != null)) RefreshActionPanel();
        // Several actions are often toggled in a row: query once they settle
        ScheduleQuery();
    }

    /// <summary>Selects every action of a section, or clears them when all are selected already.</summary>
    public void ToggleSection(IReadOnlyCollection<string> codes)
    {
        if (codes.All(selectedActions.Contains)) selectedActions.ExceptWith(codes);
        else selectedActions.UnionWith(codes);
        if (actions.Any(a => a.DisabledBy != null && codes.Contains(a.Code))) RefreshActionPanel();
        ScheduleQuery();
    }

    private bool OnClearActions()
    {
        selectedActions.Clear();
        RefreshActionPanel();
        RunQuery(true);
        return true;
    }

    private void OnActionPanelScroll(float value)
    {
        if (actionsList == null) return;
        actionsList.Bounds.fixedY = -value;
        actionsList.Bounds.CalcWorldBounds();
    }

    private IGuiElementCell CreateCell(AuditEntryView view, ElementBounds bounds) => view.Edge != 0
        ? new AuditEdgeCell(capi, bounds, view, this, () => EdgeText(view.Edge < 0), () => { if (view.Edge < 0) LoadNewer(); else LoadMore(); })
        : new AuditCellEntry(capi, bounds, view, this);

    private StickyDayHeader? stickyDay;

    private GuiElementCutTextTooltip? cutTextTooltip;

    public void ShowCutText(string text) => cutTextTooltip?.Show(text);

    public bool CoversPoint(int x, int y) => stickyDay?.Covers(x, y) == true;

    /// <summary>The text of the row at the top (<paramref name="newer"/>) or bottom of the list saying there are more entries that way.</summary>
    private string EdgeText(bool newer) => Lang.Get(newer
        ? loading && loadingNewer ? "auditmanager:edge-loading-newer" : "auditmanager:edge-newer"
        : loading && loadingOlder ? "auditmanager:edge-loading-older" : "auditmanager:edge-older");

    /// <summary>True while <see cref="UpdateScrollbar"/> runs: vanilla's SetHeights fires the scroll callback, which isn't the admin scrolling.</summary>
    private bool settingScrollHeights;

    private void UpdateScrollbar()
    {
        if (listElem == null || clipBounds == null) return;
        var scrollbar = SingleComposer.GetScrollbar("scrollbar");
        scrollbar.Bounds.CalcWorldBounds();
        settingScrollHeights = true;
        try { scrollbar.SetHeights((float)clipBounds.fixedHeight, (float)listElem.Bounds.fixedHeight); }
        finally { settingScrollHeights = false; }
    }

    private void OnScroll(float value)
    {
        if (listElem == null || clipBounds == null) return;
        listElem.Bounds.fixedY = -value;
        listElem.Bounds.CalcWorldBounds();
        if (!settingScrollHeights) shownScroll = value;

        // Reaching the bottom loads the next page, the top loads back the rows dropped from it. Not when the list's height
        // was set: a rebuild (a panel shown or shut) fires this at the top before the scroll is put back, which would load
        // the rows above. Those who set it look for an edge themselves once the list is where it belongs.
        if (!settingScrollHeights) LoadMoreIfEdgeShown(byUser: true);
    }

    private void ClearHovers()
    {
        hoveredRow = null;
        UpdateBlockOutline();
        if (listElem == null) return;
        foreach (var cell in listElem.elementCells) (cell as AuditCellEntry)?.ClearHover();
    }

    // ---- Location ----

    private int Radius => RadiusPresets[Math.Clamp(radiusIndex, 0, RadiusPresets.Length - 1)];

    internal static string RadiusName(int radius) => radius switch
    {
        -1 => Lang.Get("auditmanager:radius-any"),
        0 => Lang.Get("auditmanager:radius-exact"),
        1 => Lang.Get("auditmanager:radius-one"),
        _ => Lang.Get("auditmanager:radius-n", radius),
    };

    private bool OnRadiusSlider(int index)
    {
        radiusIndex = index;
        UpdateLocationText();
        UpdateSearchOutline();
        // Dragging changes the value many times: query once it settles
        ScheduleQuery();
        return true;
    }

    /// <summary>Moves the slider handle to the current radius. Changing the value on its own doesn't redraw the handle.</summary>
    private void SyncRadiusSlider() => SingleComposer?.GetSlider("radius")?.SetValues(radiusIndex, 0, RadiusPresets.Length - 1, 1);

    private void UpdateLocationText()
    {
        if (SingleComposer == null) return;
        string text;
        if (Radius < 0) text = Lang.Get("auditmanager:location-anywhere");
        else
        {
            string where = location == null ? Lang.Get("auditmanager:location-you") : FormatPos(location.X, location.Y, location.Z, location.dimension);
            text = Radius == 0 ? Lang.Get("auditmanager:location-exact", where) : Lang.Get("auditmanager:location-around", RadiusName(Radius), where);
        }
        SingleComposer.GetDynamicText("location")?.SetNewText(text);
    }

    private void SetLocation(BlockPos? pos, int radiusPresetIndex)
    {
        location = pos?.Copy();
        radiusIndex = radiusPresetIndex;
        SyncRadiusSlider();
        UpdateLocationText();
        UpdateSearchOutline();
        RunQuery(true);
    }

    /// <summary>
    /// The search area: the blocks within the radius of the chosen location, or of the admin when none is chosen.
    /// Null when the search covers anywhere, or there is no position to centre on.
    /// </summary>
    private (BlockPos Center, int Radius)? SearchArea()
    {
        int radius = Radius;
        BlockPos? center = location ?? capi.World.Player?.Entity?.Pos.AsBlockPos;
        if (radius < 0 || center == null) return null;
        return (center, radius);
    }

    /// <summary>Outlines the area the search covers in the world, while the browser is open. It is the area the query sends.</summary>
    private void UpdateSearchOutline()
    {
        var area = IsOpened() ? SearchArea() : null;
        outline.SetArea(area?.Center, area?.Radius ?? 0);
    }

    /// <summary>Outlines the block of the row under the mouse in the world, while the browser is open.</summary>
    private void UpdateBlockOutline()
    {
        if (!IsOpened() || hoveredRow == null)
        {
            outline.SetBlocks(null);
            return;
        }
        // A stacked row outlines every place its rows were at, a row of its own just its block
        var entries = hoveredRow.Members?.Select(m => m.Entry) ?? new[] { hoveredRow.Entry };
        outline.SetBlocks(entries.Where(e => e.HasPosition).Select(e => (e.X, e.Y, e.Z, e.Dimension)).Distinct()
            .Select(p => new BlockPos(p.X, p.Y, p.Z, p.Dimension)).ToList());
    }

    private bool OnPickBlock()
    {
        picking = true;
        TryClose();
        capi.ShowChatMessage(Lang.Get("auditmanager:pick-hint"));
        return true;
    }

    private bool OnUseMyPosition()
    {
        var pos = capi.World.Player?.Entity?.Pos.AsBlockPos;
        if (pos == null) return true;
        // Keep a chosen radius, otherwise start with the default radius from Settings around the admin
        SetLocation(pos, Radius < 0 ? Array.IndexOf(RadiusPresets, settings.MyPositionRadius) : radiusIndex);
        return true;
    }

    private bool OnClearLocation()
    {
        SetLocation(null, RadiusAnyIndex);
        return true;
    }

    /// <summary>While picking, the next left click on a block selects it instead of breaking it.</summary>
    private void OnWorldMouseDown(MouseEvent args)
    {
        if (!picking || IsOpened()) return;
        if (args.Button == EnumMouseButton.Left)
        {
            var sel = capi.World.Player?.CurrentBlockSelection;
            if (sel?.Position == null) return;
            args.Handled = true;
            picking = false;
            location = LargeBlocks.MainPos(capi.World, sel.Position).Copy();
            radiusIndex = RadiusExactIndex;
            keepLocationOnOpen = true;
            TryOpen();
        }
        else if (args.Button == EnumMouseButton.Right)
        {
            args.Handled = true;
            picking = false;
            TryOpen();
        }
    }

    // ---- Row links (IAuditCellHost) ----

    public void OnPlayerClicked(AuditEntryView view)
    {
        var e = view.Entry;
        if (e.ActorName is not { } name) return;
        if (!InventoryManagerLink.CanOpen(capi, e.ActorUid))
        {
            FilterByPlayer(name);
            return;
        }
        rowMenu ??= new GuiDialogAuditRowMenu(capi);
        rowMenu.Show(name, new List<(string, Action)>
        {
            (Lang.Get("auditmanager:button-filterplayer"), () => FilterByPlayer(name)),
            (Lang.Get("auditmanager:button-openinventory"), () => InventoryManagerLink.Open(capi, e.ActorUid!)),
        });
    }

    private void FilterByPlayer(string name)
    {
        if (!IsOpened()) return;
        playerFilter = name;
        // The text box isn't composed while the Filters panel is shut: the value is kept and shows when it opens
        SingleComposer?.GetTextInput("player")?.SetValue(playerFilter, false);
        RunQuery(true);
    }

    public void FilterByAction(AuditEntryView view)
    {
        // Show only this action; unregistered ones (e.g. from a mod that never registered it) get a switch too
        selectedActions.Clear();
        selectedActions.Add(view.Entry.Action);
        Compose();
        RunQuery(true);
    }

    public void OnPositionClicked(AuditEntryView view)
    {
        var e = view.Entry;
        if (!e.HasPosition) return;
        rowMenu ??= new GuiDialogAuditRowMenu(capi);
        var buttons = new List<(string, Action)>
        {
            (Lang.Get("auditmanager:button-teleport"), () => sendTeleport(new TeleportRequest { X = e.X, Y = e.Y, Z = e.Z, Dimension = e.Dimension })),
            (Lang.Get("auditmanager:button-setlocation"), () =>
            {
                if (!IsOpened()) return;
                SetLocation(new BlockPos(e.X, e.Y, e.Z, e.Dimension), RadiusExactIndex);
            }),
        };
        // A row whose container has an icon follows it from the logged items window instead, and an entity always has one (see EntityIcon)
        if (view.EntityId == 0 && view.Container == null && view.Members?.Any(m => m.EntityId != 0) != true && ContainerFollowOf(view) is { } follow)
        {
            buttons.Add((Lang.Get("auditmanager:button-followcontainer"), follow));
        }
        rowMenu.Show(view.Position, buttons);
    }

    public void SetRowHovered(AuditEntryView view, bool hovered)
    {
        if (hovered) hoveredRow = view;
        else if (ReferenceEquals(hoveredRow, view)) hoveredRow = null;
        UpdateBlockOutline();
    }

    public void OnStackClicked(AuditEntryView view, StackView stack)
    {
        stackDialog ??= new GuiDialogAuditStack(capi, sendGive, FollowStack, AddItemToSearch);
        // A stacked row's items are sums: open the entry the item came from, which can be given or followed
        if (view.Members != null)
        {
            bool container = ReferenceEquals(stack, view.Container);
            if (stack.OwnerView != null && stack.OwnerStack != null) (view, stack) = (stack.OwnerView, stack.OwnerStack);
            else view = view.Members[0];
            if (container && view.Container != null) stack = view.Container;
        }
        stackDialog.Show(view, stack, ContainerFollowOf(view));
    }

    /// <summary>
    /// How to follow what a row happened in: the entity it is about (an entity's storage is followed as the entity), or
    /// a block container's take or put. Null when there is nothing to follow.
    /// </summary>
    private Action? ContainerFollowOf(AuditEntryView view)
    {
        var e = view.Entry;
        if (view.EntityId != 0) return () => FollowEntity(view);
        if (e.HasPosition && (e.Action is AuditActions.InventoryTake or AuditActions.InventoryPut or AuditActions.GroundTake or AuditActions.GroundPut
            || view.Container?.Dto.Role == (int)AuditStackRole.Container))
        {
            return () => FollowContainer(view);
        }
        return null;
    }

    // ---- Follow ----

    /// <summary>Follows a logged stack along its trail.</summary>
    private void FollowStack(AuditEntryView view, StackView stack)
    {
        if (!IsOpened()) return;
        ResetFollow();
        followMode = FollowModes.Trail;
        followEntryId = view.Entry.Id;
        followStackIndex = stack.Dto.Index;
        followName = stack.Stack?.GetName() ?? stack.Dto.Code;
        Compose();
        RunQuery(true);
    }

    /// <summary>Follows the entity a row is about: every row of it, newest first, with the other filters.</summary>
    private void FollowEntity(AuditEntryView view)
    {
        if (!IsOpened() || view.EntityId == 0) return;
        ResetFollow();
        followMode = FollowModes.Entity;
        followEntityId = view.EntityId;
        followPlayerUid = view.PlayerUid;
        string? target = view.Entry.Target;
        string name = target == null ? "?"
            : view.AttachedSpot != null ? EntityNameOf(target) ?? target
            : view.Container?.DisplayName ?? NameOf(target) ?? EntityNameOf(target) ?? target;
        // A corpse by whose it is: its id is only a hash, and a death row's target is the killer
        followName = view.PlayerUid != null ? view.PlayerName ?? "?" : view.CorpseOwner is { } owner ? Lang.Get("auditmanager:corpse-of", owner) : $"{name} #{view.EntityId}";
        Compose();
        RunQuery(true);
    }

    /// <summary>
    /// Follows a block container itself, not what is in it or what else stood at its spot: the server finds the
    /// placement and removal of the block the row happened at and walks on from them like any stack's trail (see
    /// <see cref="AuditTrail"/>). Items piled on the ground are no block: their spot is shown instead.
    /// </summary>
    private void FollowContainer(AuditEntryView view)
    {
        if (!IsOpened()) return;
        var e = view.Entry;
        if (!AuditActions.IsOnGround(e.Target) && view.Container is { } c && c.Dto.Role == (int)AuditStackRole.Container)
        {
            ResetFollow();
            followMode = FollowModes.Trail;
            followEntryId = e.Id;
            // −1: a row stored without its container's stack; the server finds the block by the row's position
            followStackIndex = c.Dto.Index;
            followName = c.Stack?.GetName() ?? NameOf(e.Target) ?? e.Target ?? "?";
            Compose();
            RunQuery(true);
            return;
        }
        // Everything at the pile's spot: clear the other filters so none of it is hidden
        ClearFilters(keepLocation: false);
        foreach (string code in new[] { AuditActions.GroundPut, AuditActions.GroundTake })
        {
            selectedActions.Add(code);
        }
        location = new BlockPos(e.X, e.Y, e.Z, e.Dimension);
        radiusIndex = RadiusExactIndex;
        UpdateSearchOutline();
        Compose();
        RunQuery(true);
    }

    private void ResetFollow()
    {
        followMode = FollowModes.None;
        followEntryId = 0;
        followStackIndex = 0;
        followEntityId = 0;
        followPlayerUid = null;
        followName = "";
        trailChoices.Clear();
        lastSeenEntry = null;
        lastSeenText = "";
        outline.SetTrail(null);
    }

    private bool OnStopFollow()
    {
        ResetFollow();
        RecomposeAndQuery();
        return true;
    }

    private bool OnToggleFollowMode()
    {
        followMode = followMode == FollowModes.Trail ? FollowModes.Similar : FollowModes.Trail;
        lastSeenEntry = null;
        lastSeenText = "";
        outline.SetTrail(null);
        RecomposeAndQuery();
        return true;
    }

    /// <summary>A bar button's click is still being handled by the composer: rebuild once it returns.</summary>
    private void RecomposeAndQuery()
    {
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (!IsOpened()) return;
            Compose();
            RunQuery(true);
        }, "auditmanager-follow");
    }

    private bool OnGoToLastSeen()
    {
        var e = lastSeenEntry;
        if (e is { HasPosition: true }) sendTeleport(new TeleportRequest { X = e.X, Y = e.Y, Z = e.Z, Dimension = e.Dimension });
        return true;
    }

    private void UpdateFollowBar()
    {
        if (SingleComposer == null || followMode == FollowModes.None) return;
        string key = followMode switch
        {
            FollowModes.Trail => "auditmanager:follow-trail",
            FollowModes.Similar => "auditmanager:follow-similar",
            _ when followPlayerUid != null => "auditmanager:follow-player",
            _ => "auditmanager:follow-entity",
        };
        SingleComposer.GetDynamicText("followtitle")?.SetNewText(Lang.Get(key, followName));
        SingleComposer.GetDynamicText("followseen")?.SetNewText(lastSeenText);
    }

    /// <summary>Who or what holds the stack before (or after) a trail row, by name.</summary>
    private string HolderName(AuditTrail.Kind kind, AuditEntryView view) => kind switch
    {
        AuditTrail.Kind.Player => view.Entry.ActorName ?? "?",
        AuditTrail.Kind.Container when AuditActions.IsOnGround(view.Entry.Target) => Lang.Get("auditmanager:holder-ground"),
        AuditTrail.Kind.Container => view.Container?.DisplayName ?? NameOf(view.Entry.Target)
            ?? (view.Entry.Target is { } t ? EntityNameOf(t) ?? t : Lang.Get("auditmanager:holder-container")),
        AuditTrail.Kind.Ground => Lang.Get("auditmanager:holder-ground"),
        AuditTrail.Kind.Block => Lang.Get("auditmanager:holder-block"),
        AuditTrail.Kind.Trader => Lang.Get("auditmanager:holder-trader"),
        AuditTrail.Kind.Origin => Lang.Get("auditmanager:holder-origin"),
        _ => "?",
    };

    private static bool IsStallTrade(AuditEntryView view) => AuditActions.IsStallTrade(view.Entry.Action, view.EntityId, view.Entry.HasPosition);

    /// <summary>The register, with its position, that a purchase at a stall names under this key of its data. Null when it names none.</summary>
    private string? RegisterName(AuditEntryView view, string? key)
    {
        if (key == null || string.IsNullOrEmpty(view.Entry.DataJson)) return null;
        try
        {
            return JsonConvert.DeserializeObject<Dictionary<string, string>>(view.Entry.DataJson)?.GetValueOrDefault(key) is { } pos
                ? Lang.Get("auditmanager:holder-register", PosOf(pos) ?? pos) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Who or what the row took the stack from, by name.</summary>
    private string HolderBefore(AuditStackRole role, AuditEntryView view) => IsStallTrade(view)
        ? RegisterName(view, role is AuditStackRole.Bought or AuditStackRole.Contents ? AuditActions.StockFrom : null)
            ?? HolderName(AuditTrail.StallKindBefore(role, view.Entry.DataJson), view)
        : HolderName(AuditTrail.KindBefore(role, view.Entry.Action), view);

    /// <summary>Who or what the row left the stack with, by name.</summary>
    private string HolderAfter(AuditStackRole role, AuditEntryView view) => IsStallTrade(view)
        ? RegisterName(view, role == AuditStackRole.Sold ? AuditActions.PaidTo : null) ?? HolderName(AuditTrail.StallKindAfter(role), view)
        : HolderName(AuditTrail.KindAfter(role, view.Entry.Action), view);

    /// <summary>The followed stack of a trail row, or null.</summary>
    private static StackView? TrailStackOf(AuditEntryView view) => view.Stacks.FirstOrDefault(s => s.Dto.Index == view.Entry.TrailStack);

    /// <summary>"Chest -> Alice": where the followed stack came from and went to in this row.</summary>
    private string HopText(AuditEntryView view)
    {
        var stack = TrailStackOf(view);
        if (stack == null) return "";
        var role = (AuditStackRole)stack.Dto.Role;
        // Broken in creative mode: nothing dropped, the block is gone. Placed in creative mode: a copy of the held stack
        string after = role == AuditStackRole.Broken && view.InCreative
            ? Lang.Get("auditmanager:holder-destroyed")
            : role == AuditStackRole.Broken && view.Entry.Action == AuditActions.FireBurn ? Lang.Get("auditmanager:holder-burned")
            : view.Entry.Action is AuditActions.Explosion or AuditActions.ThieveryBlast || role == AuditStackRole.Broken && view.Entry.Action == AuditActions.ExplosionBlock ? Lang.Get("auditmanager:holder-blownup")
            : view.Entry.Action == AuditActions.EntityPlace ? Lang.Get("auditmanager:holder-entity")
            : AuditTrail.ToOtherPlayer(role, view.Entry.Action) ? view.Entry.Target ?? "?"
            : HolderAfter(role, view);
        string before = (role == AuditStackRole.Placed || view.Entry.Action == AuditActions.EntityPlace) && view.InCreative && view.Entry.Action != AuditActions.Craft
            ? Lang.Get("auditmanager:holder-creativecopy")
            // Pickpocketed, or taken off for another piece: from the player the row is about, not its own
            : AuditTrail.FromOtherPlayer(role, view.Entry.Action) ? view.Entry.Target ?? "?"
            : view.Entry.Action == AuditActions.ThieveryBlast && view.Container != null ? view.Container.DisplayName
            // An entity picked up whole, as it was placed
            : role == AuditStackRole.PickedUp && view.EntityId != 0 ? Lang.Get("auditmanager:holder-entity")
            : HolderBefore(role, view);
        string text = before + " \u2192 " + after;
        if (view.Entry.TrailMade) text += " " + Lang.Get("auditmanager:follow-made");
        if (view.Branch) return Lang.Get("auditmanager:follow-branch", text);
        return view.Entry.Uncertain ? text + " " + Lang.Get("auditmanager:follow-uncertain") : text;
    }

    /// <summary>After a response: where the followed item or entity was last seen, and the trail's places outlined in the world.</summary>
    private void UpdateLastSeen(AuditQueryResponse response)
    {
        if (followMode == FollowModes.None) return;
        if (rows.Count == 0)
        {
            lastSeenEntry = null;
            lastSeenText = Lang.Get("auditmanager:follow-nothing");
            outline.SetTrail(null);
            UpdateFollowBar();
            return;
        }
        if (followMode == FollowModes.Similar)
        {
            lastSeenEntry = null;
            lastSeenText = Lang.Get("auditmanager:follow-similar-hint");
            if (response.FollowIncomplete) lastSeenText += " " + Lang.Get("auditmanager:follow-incomplete");
            UpdateFollowBar();
            return;
        }
        if (response.IsContinuation) return;

        // Trails and entity rows are both newest first. A fork's other way is not where the item was
        var newest = rows.FirstOrDefault(r => !r.Branch) ?? rows[0];
        lastSeenEntry = newest.Entry;
        string where;
        if (followMode == FollowModes.Trail && TrailStackOf(newest) is { } stack)
        {
            var role = (AuditStackRole)stack.Dto.Role;
            var kind = IsStallTrade(newest) ? AuditTrail.StallKindAfter(role) : AuditTrail.KindAfter(role, newest.Entry.Action);
            string holder = HolderAfter(role, newest);
            where = kind switch
            {
                AuditTrail.Kind.Player => Lang.Get("auditmanager:seen-player", holder),
                _ when newest.Entry.Action == AuditActions.EntityPlace => Lang.Get("auditmanager:holder-entity"),
                AuditTrail.Kind.Container => Lang.Get("auditmanager:seen-container", holder),
                AuditTrail.Kind.None => Lang.Get("auditmanager:seen-unknown"),
                _ => holder,
            };
        }
        else where = newest.ActionName;
        string when = DateTimeOffset.FromUnixTimeMilliseconds(newest.Entry.TimestampMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        lastSeenText = Lang.Get("auditmanager:follow-lastseen", where, newest.Position.Length > 0 ? newest.Position : "-", when);
        if (response.TrailCutNewest) lastSeenText += " " + Lang.Get("auditmanager:follow-cut");
        if (response.FollowIncomplete) lastSeenText += " " + Lang.Get("auditmanager:follow-incomplete");

        UpdateTrailOutline();
        UpdateFollowBar();
    }

    /// <summary>While following a trail, outlines its places in the world, joined in the order the item went through them.</summary>
    private void UpdateTrailOutline()
    {
        if (followMode != FollowModes.Trail || rows.Count == 0)
        {
            outline.SetTrail(null);
            return;
        }
        // Oldest first, so the lines between them run the way the item went. Rows without a place (the item
        // moving inside a player's inventory) leave the line to run straight to the next place.
        var places = new List<BlockPos>();
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            var e = rows[i].Entry;
            if (!e.HasPosition || rows[i].Branch) continue;
            var pos = new BlockPos(e.X, e.Y, e.Z, e.Dimension);
            if (places.Count == 0 || !places[^1].Equals(pos)) places.Add(pos);
        }
        outline.SetTrail(places);
    }

    // ---- Back and forward ----

    /// <summary>Everything that decides which rows a query returns: the filters, the actions, the location and what is followed.</summary>
    private sealed class ViewFilters
    {
        public string Player = "", Text = "", From = "", To = "", FollowName = "";
        public HashSet<string> ItemCodes = new(StringComparer.Ordinal);
        public List<string> ItemPatterns = new();
        public HashSet<string> Actions = new();
        public int RadiusIndex;
        public BlockPos? Location;
        public int FollowMode, FollowStackIndex;
        public long FollowEntryId, FollowEntityId;
        public string? FollowPlayerUid;
        public List<long> TrailChoices = new();

        public bool SameAs(ViewFilters o) => Player == o.Player && Text == o.Text && From == o.From && To == o.To
            && ItemCodes.SetEquals(o.ItemCodes) && ItemPatterns.SequenceEqual(o.ItemPatterns) && Actions.SetEquals(o.Actions)
            && RadiusIndex == o.RadiusIndex && SamePos(Location, o.Location)
            && FollowMode == o.FollowMode && FollowEntryId == o.FollowEntryId && FollowStackIndex == o.FollowStackIndex && FollowEntityId == o.FollowEntityId && FollowPlayerUid == o.FollowPlayerUid
            && TrailChoices.SequenceEqual(o.TrailChoices);

        private static bool SamePos(BlockPos? a, BlockPos? b) => a == null || b == null
            ? a == b
            : a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.dimension == b.dimension;
    }

    /// <summary>A view as it was left: its filters, the rows it had loaded, which stacks were open and where the list was scrolled to.</summary>
    private sealed class ViewSnapshot
    {
        public ViewFilters Filters = null!;
        public List<AuditEntryView> Rows = null!;
        public HashSet<long> ExpandedStacks = null!;
        public long NextBeforeId, NewerAfterId;
        public bool ShowingTrail;
        public AuditEntryDto? LastSeenEntry;
        public string LastSeenText = "";
        public float Scroll;
    }

    private ViewFilters CaptureFilters() => new()
    {
        Player = playerFilter,
        Text = textFilter,
        From = fromFilter,
        To = toFilter,
        ItemCodes = new HashSet<string>(selectedItemCodes, StringComparer.Ordinal),
        ItemPatterns = itemPatterns.ToList(),
        Actions = new HashSet<string>(selectedActions),
        RadiusIndex = radiusIndex,
        Location = location?.Copy(),
        FollowMode = followMode,
        FollowEntryId = followEntryId,
        FollowStackIndex = followStackIndex,
        FollowEntityId = followEntityId,
        FollowPlayerUid = followPlayerUid,
        FollowName = followName,
        TrailChoices = trailChoices.ToList(),
    };

    /// <summary>The rows on screen, with the filters they were queried with.</summary>
    private ViewSnapshot CaptureView(ViewFilters filters) => new()
    {
        Filters = filters,
        Rows = rows.ToList(),
        ExpandedStacks = new HashSet<long>(expandedStacks),
        NextBeforeId = nextBeforeId,
        NewerAfterId = newerAfterId,
        ShowingTrail = showingTrail,
        LastSeenEntry = lastSeenEntry,
        LastSeenText = lastSeenText,
        Scroll = shownScroll,
    };

    /// <summary>Goes back or forward a view. A button's click is still being handled by the composer: rebuild once it returns.</summary>
    private void Navigate(bool back)
    {
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (!IsOpened() || shownFilters == null) return;
            var current = CaptureView(shownFilters);
            var target = back ? history.Back(current) : history.Forward(current);
            if (target != null) RestoreView(target);
        }, "auditmanager-history");
    }

    /// <summary>
    /// Shows a view again as it was left, from the rows it had: nothing is queried, so it is where it was however far it had
    /// been scrolled. Refresh brings it up to date.
    /// </summary>
    private void RestoreView(ViewSnapshot view)
    {
        // A query still on its way (or waiting for typing to settle) belongs to the view being left
        if (filterCallbackId != 0) capi.Event.UnregisterCallback(filterCallbackId);
        filterCallbackId = 0;
        serial++;
        loading = loadingNewer = loadingOlder = false;
        // The item menu and calendar edit the filters being replaced
        itemPicker?.TryClose();
        timePicker?.TryClose();

        var f = view.Filters;
        playerFilter = f.Player;
        textFilter = f.Text;
        fromFilter = f.From;
        toFilter = f.To;
        selectedItemCodes.Clear();
        selectedItemCodes.UnionWith(f.ItemCodes);
        itemPatterns.Clear();
        itemPatterns.AddRange(f.ItemPatterns);
        selectedActions.Clear();
        selectedActions.UnionWith(f.Actions);
        radiusIndex = f.RadiusIndex;
        location = f.Location?.Copy();
        followMode = f.FollowMode;
        followEntryId = f.FollowEntryId;
        followStackIndex = f.FollowStackIndex;
        followEntityId = f.FollowEntityId;
        followPlayerUid = f.FollowPlayerUid;
        followName = f.FollowName;
        trailChoices.Clear();
        trailChoices.AddRange(f.TrailChoices);
        shownFilters = pendingFilters = f;

        rows.Clear();
        rows.AddRange(view.Rows);
        expandedStacks.Clear();
        expandedStacks.UnionWith(view.ExpandedStacks);
        nextBeforeId = view.NextBeforeId;
        newerAfterId = view.NewerAfterId;
        showingTrail = view.ShowingTrail;
        lastSeenEntry = view.LastSeenEntry;
        lastSeenText = view.LastSeenText;
        // The coordinates setting may have changed since
        ReformatPositions();
        RebuildDisplay();
        UpdateTrailOutline();

        Compose();
        SetListScroll(view.Scroll);
        SetListStatus();
        UpdateSearchOutline();
        LoadMoreIfEdgeShown(byUser: false);
    }

    /// <summary>Scrolls the list to <paramref name="y"/>, or as far as it goes.</summary>
    private void SetListScroll(float y)
    {
        if (listElem == null || clipBounds == null || SingleComposer == null) return;
        var scrollbar = SingleComposer.GetScrollbar("scrollbar");
        double max = Math.Max(0, listElem.Bounds.fixedHeight - clipBounds.fixedHeight);
        scrollbar.CurrentYPosition = (float)Math.Clamp(y, 0, max);
        shownScroll = scrollbar.CurrentYPosition;
        listElem.Bounds.fixedY = -scrollbar.CurrentYPosition;
        listElem.Bounds.CalcWorldBounds();
    }

    /// <summary>Greys out Back and Forward when there is nowhere to go that way.</summary>
    private void UpdateHistoryButtons()
    {
        if (SingleComposer == null) return;
        if (SingleComposer.GetButton("back") is { } backButton) backButton.Enabled = history.CanGoBack;
        if (SingleComposer.GetButton("forward") is { } forwardButton) forwardButton.Enabled = history.CanGoForward;
    }

    // ---- Queries ----

    private void ScheduleQuery()
    {
        UpdatePanelCounts();
        if (filterCallbackId != 0) capi.Event.UnregisterCallback(filterCallbackId);
        filterCallbackId = capi.Event.RegisterCallback(_ =>
        {
            filterCallbackId = 0;
            RunQuery(true);
        }, FilterDelayMs);
    }

    // ---- Items ----

    /// <summary>Opens the item menu on this filter. It changes the filter in place and tells us after each change.</summary>
    private bool OnChooseItems()
    {
        itemPicker ??= new GuiDialogAuditItemPicker(capi, itemCatalog);
        itemPicker.Show(selectedItemCodes, itemPatterns, OnItemsChanged);
        return true;
    }

    private bool OnClearItems()
    {
        if (selectedItemCodes.Count == 0 && itemPatterns.Count == 0) return true;
        selectedItemCodes.Clear();
        itemPatterns.Clear();
        // The menu shows the same filter: close it rather than leave it showing a stale selection
        itemPicker?.TryClose();
        OnItemsChanged();
        return true;
    }

    /// <summary>Adds an item to the item filter, next to what is already in it.</summary>
    private void AddItemToSearch(string code)
    {
        if (!IsOpened()) return;
        bool added = false;
        if (!selectedItemCodes.Contains(code))
        {
            if (selectedItemCodes.Count >= AuditQueryRequest.MaxItemCodes)
            {
                capi.ShowChatMessage(Lang.Get("auditmanager:items-toomany", AuditQueryRequest.MaxItemCodes));
                return;
            }
            selectedItemCodes.Add(code);
            itemPicker?.RefreshSelection();
            added = true;
        }
        // A trail ignores the filters: leave it, so the search shows (Back returns to the trail)
        if (followMode == FollowModes.Trail)
        {
            ResetFollow();
            RecomposeAndQuery();
        }
        else if (added) OnItemsChanged();
    }

    /// <summary>The item filter changed: update its summary and query once the clicks settle.</summary>
    private void OnItemsChanged()
    {
        UpdateItemText();
        ScheduleQuery();
    }

    /// <summary>Writes the item filter's summary over its button: any item, the one item or pattern, or how many.</summary>
    private void UpdateItemText()
    {
        var text = SingleComposer?.GetDynamicText("itemlabel");
        if (text == null) return;
        string summary;
        if (selectedItemCodes.Count == 0 && itemPatterns.Count == 0) summary = Lang.Get("auditmanager:items-any");
        else if (selectedItemCodes.Count == 1 && itemPatterns.Count == 0)
        {
            string code = selectedItemCodes.First();
            summary = itemCatalog.StackOf(code)?.GetName() ?? code;
        }
        else if (selectedItemCodes.Count == 0 && itemPatterns.Count == 1) summary = Lang.Get("auditmanager:items-onepattern", itemPatterns[0]);
        else
        {
            var parts = new List<string>();
            if (selectedItemCodes.Count > 0) parts.Add(Lang.Get("auditmanager:items-nitems", selectedItemCodes.Count));
            if (itemPatterns.Count > 0) parts.Add(Lang.Get("auditmanager:items-npatterns", itemPatterns.Count));
            summary = string.Join(", ", parts);
        }
        text.SetNewText(Lang.Get("auditmanager:filter-item", summary));
    }

    // ---- Time range ----

    /// <summary>What a From/To box shows: the chosen time, or "any time" while it is empty.</summary>
    private static string TimeBoxText(string value) => value.Length > 0 ? value : Lang.Get("auditmanager:time-any");

    /// <summary>Opens the calendar for the From or To box. The choice goes into the box and runs the query.</summary>
    private void OpenTimePicker(bool isEnd)
    {
        timePicker ??= new GuiDialogAuditTimePicker(capi);
        // An empty box starts on today: From at midnight, To at the end of the day
        DateTime today = DateTime.Today;
        DateTime fallback = isEnd ? today.AddHours(23).AddMinutes(59) : today;
        DateTime initial = AuditTimeInput.TryParseLocal(isEnd ? toFilter : fromFilter, out DateTime current) ? current : fallback;
        string label = Lang.Get(isEnd ? "auditmanager:filter-to" : "auditmanager:filter-from");
        timePicker.Show(label, initial, value =>
        {
            if (isEnd) toFilter = value;
            else fromFilter = value;
            Compose();
            RunQuery(true);
        });
    }

    /// <summary>Reads the From and To boxes; either may be empty. False when they don't make a valid range (the status says why).</summary>
    private bool TryReadTimeRange(out long fromMs, out long toMs)
    {
        fromMs = 0;
        toMs = 0;
        if (!AuditTimeInput.TryParse(fromFilter, false, out fromMs) || !AuditTimeInput.TryParse(toFilter, true, out toMs))
        {
            status = Lang.Get("auditmanager:error-time");
            return false;
        }
        if (fromMs > 0 && toMs > 0 && fromMs > toMs)
        {
            status = Lang.Get("auditmanager:error-timerange");
            return false;
        }
        return true;
    }

    private AuditQueryRequest BuildRequest(long fromMs, long toMs)
    {
        var q = new AuditQueryRequest
        {
            Serial = ++serial,
            Player = NullIfEmpty(playerFilter),
            Text = NullIfEmpty(textFilter),
            Limit = pageSize,
            FromMs = fromMs,
            ToMs = toMs,
        };
        q.Actions.AddRange(selectedActions);
        q.ItemCodes.AddRange(selectedItemCodes.Take(AuditQueryRequest.MaxItemCodes));
        q.ItemPatterns.AddRange(itemPatterns.Take(AuditQueryRequest.MaxItemPatterns));
        q.FollowMode = followMode;
        q.FollowEntryId = followEntryId;
        q.FollowStackIndex = followStackIndex;
        q.FollowEntityId = followEntityId;
        q.FollowPlayerUid = followPlayerUid;
        if (followMode == FollowModes.Trail) q.TrailChoices.AddRange(trailChoices);

        var area = SearchArea();
        if (area is { } a)
        {
            // The box bounds the scan, then the ball trims it to the radius
            var c = a.Center;
            int r = a.Radius;
            q.HasArea = true;
            q.Dimension = c.dimension;
            q.MinX = c.X - r; q.MaxX = c.X + r;
            q.MinY = c.Y - r; q.MaxY = c.Y + r;
            q.MinZ = c.Z - r; q.MaxZ = c.Z + r;
            q.HasSphere = true;
            q.CenterX = c.X; q.CenterY = c.Y; q.CenterZ = c.Z;
            q.SphereRadius = r;
        }
        return q;
    }

    private void RunQuery(bool fresh, bool newer = false)
    {
        UpdatePanelCounts();
        if (!TryReadTimeRange(out long fromMs, out long toMs))
        {
            // Rows on screen stay as they are. Bump the serial so an answer still on its way for the old filters is dropped
            serial++;
            loading = false;
            UpdateStatus();
            return;
        }
        var q = BuildRequest(fromMs, toMs);
        if (fresh && !newer) pendingFilters = CaptureFilters();
        // The outline follows the area this query searches, including where the admin stood when it was sent
        UpdateSearchOutline();
        if (newer) q.AfterId = newerAfterId;
        else if (!fresh) q.BeforeId = nextBeforeId;
        loading = true;
        loadingNewer = newer;
        loadingOlder = !fresh && !newer;
        status = Lang.Get("auditmanager:status-loading");
        UpdateStatus();
        sendQuery(q);
    }

    private void LoadMore()
    {
        if (loading || nextBeforeId == 0) return;
        RunQuery(fresh: false);
    }

    /// <summary>Loads back the page of rows just above the top, after older pages pushed them out (see <see cref="TrimRows"/>).</summary>
    private void LoadNewer()
    {
        if (loading || newerAfterId == 0) return;
        RunQuery(fresh: false, newer: true);
    }

    /// <summary>Called for every response from the server.</summary>
    public void ApplyResponse(AuditQueryResponse response)
    {
        if (response.Serial != serial) return;
        loading = false;

        if (response.Error != null)
        {
            status = Lang.Get("auditmanager:error-" + response.Error);
            UpdateStatus();
            return;
        }

        ClearHovers();
        PressedCell = null;
        // Keep the view on the rows it shows: rows come in above it (a newer page), or drop off above it (an older page
        // pushing the newest out), and either would otherwise shift it, keeping the bottom in view and paging on and on
        var anchor = response.IsNewer || response.IsContinuation ? TopAnchor() : null;
        if (!response.IsContinuation && !response.IsNewer)
        {
            // Other filters make another view: the one on screen can be gone back to. Refreshing the same one doesn't count
            if (shownFilters != null && pendingFilters != null && !shownFilters.SameAs(pendingFilters)) history.Leave(CaptureView(shownFilters));
            shownFilters = pendingFilters;
            shownScroll = 0;
            UpdateHistoryButtons();
            rows.Clear();
            expandedStacks.Clear();
            newerAfterId = 0;
        }
        showingTrail = response.IsTrail;
        var views = response.Entries.Select(e => BuildView(e, response.IsTrail)).ToList();
        if (response.IsNewer)
        {
            rows.InsertRange(0, views);
            newerAfterId = response.NextAfterId;
        }
        else
        {
            rows.AddRange(views);
            nextBeforeId = response.NextBeforeId;
        }
        RebuildDisplay();
        // Going down drops the top; going back up drops the bottom
        TrimRows(fromTop: !response.IsNewer);
        UpdateLastSeen(response);

        if (!IsOpened() || listElem == null) return;
        var scrollbar = SingleComposer.GetScrollbar("scrollbar");
        float keep = response.IsContinuation || response.IsNewer ? scrollbar.CurrentYPosition : 0;
        listElem.ReloadCells(displayRows);
        UpdateScrollbar();
        if (anchor is { } a && AnchorY(a) is double y) keep = (float)y;
        double max = Math.Max(0, listElem.Bounds.fixedHeight - clipBounds!.fixedHeight);
        scrollbar.CurrentYPosition = (float)Math.Clamp(keep, 0, max);
        shownScroll = scrollbar.CurrentYPosition;
        listElem.Bounds.fixedY = -scrollbar.CurrentYPosition;
        listElem.Bounds.CalcWorldBounds();

        SetListStatus();
        LoadMoreIfEdgeShown(byUser: false);
    }

    /// <summary>
    /// Keeps the list within <see cref="MaxRows"/> shown rows (a stack is one) and <see cref="MaxEntries"/> entries, by
    /// dropping the newest rows (<paramref name="fromTop"/>) or the oldest, and remembers where to load them back from.
    /// Counting shown rows rather than entries keeps a list of large stacks (a felled forest, a mine) from losing its top
    /// after a few pages. Only a whole run of rows is cut, so a stack across the cut is left with some of its rows; they
    /// join it again when loaded back.
    /// </summary>
    private void TrimRows(bool fromTop)
    {
        if (rows.Count == 0) return;
        if (fromTop)
        {
            // Up to the newest row of the first stack kept
            int drop = displayGroups.Count > MaxRows ? displayGroups[displayGroups.Count - MaxRows][0] : 0;
            drop = Math.Max(drop, rows.Count - MaxEntries);
            if (drop <= 0) return;
            rows.RemoveRange(0, drop);
            newerAfterId = rows[0].Entry.Id;
        }
        else
        {
            // Up to (not including) the newest row of the first stack dropped
            int keep = displayGroups.Count > MaxRows ? displayGroups[MaxRows][0] : rows.Count;
            keep = Math.Min(keep, MaxEntries);
            if (keep <= 0 || keep >= rows.Count) return;
            rows.RemoveRange(keep, rows.Count - keep);
            nextBeforeId = rows[^1].Entry.Id;
        }
        RebuildDisplay();
    }

    /// <summary>
    /// The first row in view, by its oldest entry (rows loaded above may add newer ones to its stack), and how far above
    /// its bottom edge the view starts. Measured from the bottom because the top of a row can change: the first row of a
    /// day carries the day's header, which moves up to a newer row when one of the same day is loaded above it.
    /// </summary>
    private (long Id, bool Member, double FromBottom)? TopAnchor()
    {
        if (listElem == null) return null;
        float y = SingleComposer.GetScrollbar("scrollbar")?.CurrentYPosition ?? 0;
        var cells = listElem.elementCells;
        for (int i = 0; i < cells.Count && i < displayRows.Count; i++)
        {
            double bottom = CellBottom(cells[i]);
            var v = displayRows[i];
            // The edge rows aren't entries: keep the first real row in place
            if (bottom <= y || v.Edge != 0) continue;
            return ((v.Members?[^1] ?? v).Entry.Id, v.IsMember, bottom - y);
        }
        return null;
    }

    /// <summary>A cell's bottom edge in the list's (unscaled) units, the ones its position and the scrollbar use.</summary>
    private static double CellBottom(IGuiElementCell cell) => cell.Bounds.fixedY + cell.Bounds.OuterHeight / RuntimeEnv.GUIScale;

    /// <summary>Where the view starts to show <paramref name="anchor"/> as before, or null when its row is gone.</summary>
    private double? AnchorY((long Id, bool Member, double FromBottom) anchor)
    {
        if (listElem == null) return null;
        var cells = listElem.elementCells;
        for (int i = 0; i < cells.Count && i < displayRows.Count; i++)
        {
            var v = displayRows[i];
            if (v.IsMember != anchor.Member || v.Edge != 0) continue;
            bool holds = v.Members?.Any(m => m.Entry.Id == anchor.Id) ?? v.Entry.Id == anchor.Id;
            if (holds) return CellBottom(cells[i]) - anchor.FromBottom;
        }
        return null;
    }

    /// <summary>
    /// Loads the next page while an end of the list is on screen: the bottom when the rows don't fill the list (a page of
    /// 50 entries can stack into a handful of rows, leaving nothing to scroll) or a page only grew the last stack, the top
    /// when rows were dropped from it. Without the admin scrolling, it stops once <see cref="MaxEntries"/> are loaded, so a
    /// huge stack doesn't page on by itself.
    /// </summary>
    private void LoadMoreIfEdgeShown(bool byUser)
    {
        if (loading || listElem == null || clipBounds == null || !IsOpened()) return;
        if (!byUser && rows.Count >= MaxEntries) return;
        int side = EdgeInView();
        if (side != 0) LoadEdge(side);
    }

    /// <summary>Which end of the list is in full view with more to load there: 1 the bottom, -1 the top, 0 neither.</summary>
    private int EdgeInView()
    {
        if (listElem == null || clipBounds == null) return 0;
        float scrolled = SingleComposer.GetScrollbar("scrollbar")?.CurrentYPosition ?? 0;
        if (nextBeforeId != 0 && listElem.Bounds.fixedHeight - clipBounds.fixedHeight - scrolled <= 5) return 1;
        if (newerAfterId != 0 && scrolled <= 5) return -1;
        return 0;
    }

    private void LoadEdge(int side)
    {
        if (side > 0) LoadMore();
        else LoadNewer();
    }

    /// <summary>The status line for the rows on screen.</summary>
    private void SetListStatus()
    {
        int shown = displayRows.Count(v => !v.IsMember && v.Edge == 0);
        status = rows.Count == 0 ? Lang.Get("auditmanager:status-none")
            : showingTrail ? Lang.Get("auditmanager:status-trail", rows.Count)
            : shown < rows.Count ? Lang.Get(nextBeforeId != 0 ? "auditmanager:status-more-stacked" : "auditmanager:status-all-stacked", rows.Count, shown)
            : Lang.Get(nextBeforeId != 0 ? "auditmanager:status-more" : "auditmanager:status-all", rows.Count);
        if (newerAfterId != 0 && !showingTrail && rows.Count > 0) status = Lang.Get("auditmanager:status-with-newer", status);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        SingleComposer?.GetDynamicText("status")?.SetNewText(status);
    }

    // ---- Formatting ----

    private string ActionName(string code)
    {
        string? key = actions.FirstOrDefault(a => a.Code == code)?.LangKey;
        if (key != null && Lang.HasTranslation(key, true, false)) return Lang.Get(key);
        string fallback = "auditmanager:action-" + code;
        return Lang.HasTranslation(fallback, true, false) ? Lang.Get(fallback) : code;
    }

    private AuditEntryView BuildView(AuditEntryDto e, bool inTrail = false)
    {
        var view = new AuditEntryView { Entry = e };
        foreach (var dto in e.Stacks)
        {
            var data = new AuditStackData { Bytes = dto.Bytes, Code = dto.Code, Class = (EnumItemClass)dto.Class, Quantity = dto.Quantity, Role = (AuditStackRole)dto.Role };
            ItemStack? stack = null;
            try { stack = data.Restore(capi.World); } catch { /* unknown collectible */ }
            view.Stacks.Add(new StackView { Dto = dto, Stack = stack, Slot = stack != null ? new DummySlot(stack, dummyInventory) : null });
        }

        // The thing items went into or out of: the container of a take/put, or the block itself for a break/place
        // (a broken container's contents then follow it as the items)
        int leadRole = e.Action switch
        {
            AuditActions.BlockBreak or AuditActions.FireBurn or AuditActions.ExplosionBlock => (int)AuditStackRole.Broken,
            // A fallen block that didn't land as one
            AuditActions.BlockFall when e.Stacks.Any(s => s.Role == (int)AuditStackRole.Broken) => (int)AuditStackRole.Broken,
            AuditActions.BlockPlace or AuditActions.BlockChange or AuditActions.BlockFall => (int)AuditStackRole.Placed,
            // A carried block: the block lifted, or the block set down (a drop that left no block shows it as an item)
            AuditActions.CarryPickup => (int)AuditStackRole.Carried,
            AuditActions.CarryPlace or AuditActions.CarryDrop => (int)AuditStackRole.Placed,
            _ => (int)AuditStackRole.Container,
        };
        view.Container = view.Stacks.FirstOrDefault(s => s.Dto.Role == leadRole && s.Slot != null);
        // A carry that went into or came out of an entity (a rack, a dropped carried block): the block it carried
        if (view.Container == null && AuditActions.IsCarry(e.Action))
        {
            view.Container = view.Stacks.FirstOrDefault(s => s.Slot != null && (AuditStackRole)s.Dto.Role is AuditStackRole.Put or AuditStackRole.Taken);
        }
        // Entries recorded before containers were stored only have the block code: build the icon from it
        if (view.Container == null && e.Action is AuditActions.InventoryTake or AuditActions.InventoryPut && !string.IsNullOrEmpty(e.Target)
            && ContainerFromCode(e.Target) is { } containerStack)
        {
            view.Container = new StackView
            {
                Dto = new AuditStackDto { Index = -1, Role = (int)AuditStackRole.Container, Class = (int)containerStack.Class, Code = e.Target, Quantity = 1 },
                Stack = containerStack,
                Slot = new DummySlot(containerStack, dummyInventory),
            };
        }
        // A kill or damage row leads with the entity (for damage taken, the attacker), through its creature item (the weapon follows as the item). A player
        // victim has no creature item: its name is the target.
        if (view.Container == null && AuditActions.IsFight(e.Action) && !string.IsNullOrEmpty(e.Target)
            && CreatureFromCode(e.Target) is { } creature)
        {
            // Imported kills already carry the creature item as a stack: lead with that one instead of a copy
            view.Container = view.Stacks.FirstOrDefault(s => s.Stack?.Collectible == creature.Collectible)
                ?? new StackView
                {
                    Dto = new AuditStackDto { Index = -1, Role = (int)AuditStackRole.Container, Class = (int)creature.Class, Code = creature.Collectible.Code.ToString(), Quantity = 1 },
                    Stack = creature,
                    Slot = new DummySlot(creature, dummyInventory),
                };
        }
        // A placed entity leads its row, to be followed by its id (its mounts too); the item it was made from follows as the item
        if (view.Container == null && e.Action == AuditActions.EntityPlace
            && view.Stacks.FirstOrDefault(s => s.Dto.Role == (int)AuditStackRole.Put && s.Stack != null) is { } placedAs)
        {
            view.Container = new StackView
            {
                Dto = new AuditStackDto { Index = -1, Role = (int)AuditStackRole.Container, Class = placedAs.Dto.Class, Code = placedAs.Dto.Code, Quantity = 1 },
                Stack = placedAs.Stack,
                Slot = placedAs.Slot,
            };
        }
        // A mount or dismount row leads with what was ridden (the entity, or a bed's block): it is the row's entity, which
        // is followed by its id, not an item carried along a stack trail
        if (view.Container == null && e.Action is AuditActions.EntityMount or AuditActions.EntityDismount)
        {
            view.Container = view.Stacks.FirstOrDefault(s => s.Dto.Role == (int)AuditStackRole.Other);
        }
        // A container (or block) this world doesn't know still takes its column, drawn as "?" like an unknown item
        view.Container ??= view.Stacks.FirstOrDefault(s => s.Dto.Role == leadRole);
        if (view.Container == null && e.Action is AuditActions.InventoryTake or AuditActions.InventoryPut && !string.IsNullOrEmpty(e.Target))
        {
            view.Container = new StackView
            {
                Dto = new AuditStackDto { Index = -1, Role = (int)AuditStackRole.Container, Code = e.Target, Quantity = 1 },
            };
        }

        Dictionary<string, string>? entryData = null;
        if (!string.IsNullOrEmpty(e.DataJson))
        {
            try { entryData = JsonConvert.DeserializeObject<Dictionary<string, string>>(e.DataJson); } catch { /* shown without it */ }
        }
        view.Source = entryData?.GetValueOrDefault("imported");
        if (entryData?.GetValueOrDefault("entityid") is { } eid && long.TryParse(eid, out long entityId)) view.EntityId = entityId;
        if (PlayerEntity.Of(e, entryData) is { } player) (view.PlayerUid, view.PlayerName) = player;
        view.CorpseOwner = entryData?.GetValueOrDefault(CaptureDead.OwnerKey);
        // A corpse has no item of its own: a skull stands for it, so it can be clicked and followed like any other entity
        if (entryData?.ContainsKey(CaptureDead.CorpseKey) == true)
        {
            var skull = ContainerFromCode(CorpseIcon);
            view.Container = new StackView
            {
                Dto = new AuditStackDto { Index = -1, Role = (int)AuditStackRole.Container, Class = (int)EnumItemClass.Item, Code = CaptureDead.CorpseCode, Quantity = 1 },
                Stack = skull,
                Slot = skull != null ? new DummySlot(skull, dummyInventory) : null,
                Name = Lang.Get("auditmanager:corpse-of", view.CorpseOwner ?? "?"),
            };
        }
        // Every row about an entity leads with it: its icon is what it is followed from
        if (view.EntityId != 0) view.Container ??= EntityIcon(e, view, entryData?.GetValueOrDefault("entity"));
        view.AttachedSpot = view.EntityId != 0 ? entryData?.GetValueOrDefault("slot") : null;
        view.InCreative = string.Equals(entryData?.GetValueOrDefault("creative"), "true", StringComparison.OrdinalIgnoreCase);
        view.Branch = inTrail && e.TrailBranch;
        // A changed block shows the block it replaced, then the new one
        if (e.Action == AuditActions.BlockChange && view.Container != null && entryData?.GetValueOrDefault("replaced") is { } replaced
            && ContainerFromCode(replaced) is { } oldBlock)
        {
            view.Replaced = new StackView
            {
                Dto = new AuditStackDto { Index = -1, Role = (int)AuditStackRole.Before, Class = (int)oldBlock.Class, Code = replaced, Quantity = 1 },
                Stack = oldBlock,
                Slot = new DummySlot(oldBlock, dummyInventory),
            };
        }

        var local = DateTimeOffset.FromUnixTimeMilliseconds(e.TimestampMs).ToLocalTime();
        view.Day = local.Date;
        view.Time = local.ToString("HH:mm:ss");
        view.Actor = e.ActorName ?? Lang.Get("auditmanager:actor-none");
        view.ActionName = ActionName(e.Action);
        view.Category = (AuditCategory)(actions.FirstOrDefault(a => a.Code == e.Action)?.Category ?? (int)AuditCategory.Other);
        view.Position = e.HasPosition ? FormatPos(e.X, e.Y, e.Z, e.Dimension) : "";
        view.Detail = Describe(e, view);
        // In a trail, each row first says where the followed item came from and went to
        if (inTrail && HopText(view) is { Length: > 0 } hop) view.Detail = hop + "   " + view.Detail;
        return view;
    }

    /// <summary>Gives the first row of each day its day header (rows are newest first). Rows under an open stack never get one.</summary>
    private void AssignDayHeaders()
    {
        CultureInfo culture;
        try { culture = CultureInfo.GetCultureInfo(Lang.CurrentLocale); } catch { culture = CultureInfo.InvariantCulture; }
        // The edge rows take the day of the row next to them: the top one then carries that day's header above it, so the
        // header comes first and the row saying there are newer entries sits under it, not hidden above it
        var real = displayRows.Where(v => v.Edge == 0).ToList();
        if (real.Count > 0)
        {
            newerEdge.Day = real[0].Day;
            olderEdge.Day = real[^1].Day;
        }
        DateTime? previous = null;
        foreach (var view in displayRows)
        {
            string day = view.Day.ToString("dddd d MMMM yyyy", culture);
            view.DayLabel = day.Length > 0 ? char.ToUpper(day[0], culture) + day.Substring(1) : day;
            view.DayHeader = view.Day != previous && !view.IsMember ? view.DayLabel : null;
            previous = view.Day;
        }
    }

    // ---- Stacking ----

    /// <summary>
    /// Builds <see cref="displayRows"/> from <see cref="rows"/>: similar rows stacked into one (never in a trail, nor with
    /// the setting off), each open stack followed by its members.
    /// </summary>
    private void RebuildDisplay()
    {
        displayRows.Clear();
        displayGroups.Clear();
        foreach (var view in rows) view.IsMember = false;
        // Rows dropped from the top can be loaded back: say so above the first row
        bool edges = !showingTrail && rows.Count > 0;
        if (edges && newerAfterId != 0) displayRows.Add(newerEdge);
        if (showingTrail || !settings.StackSimilarRows)
        {
            displayRows.AddRange(rows);
            for (int i = 0; i < rows.Count; i++) displayGroups.Add(new List<int> { i });
        }
        else
        {
            // Stacks never cross midnight, so each day's header stays above its own rows
            var groups = RowStacking.Group(rows.Select(v => v.Entry).ToList(),
                e => DateTimeOffset.FromUnixTimeMilliseconds(e.TimestampMs).ToLocalTime().Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            displayGroups.AddRange(groups);
            foreach (var group in groups)
            {
                if (group.Count == 1)
                {
                    displayRows.Add(rows[group[0]]);
                    continue;
                }
                var members = group.Select(i => rows[i]).ToList();
                var head = BuildStackHead(members);
                head.Expanded = expandedStacks.Contains(head.Entry.Id);
                displayRows.Add(head);
                if (!head.Expanded) continue;
                foreach (var m in members)
                {
                    m.IsMember = true;
                    displayRows.Add(m);
                }
            }
        }
        if (edges && nextBeforeId != 0) displayRows.Add(olderEdge);
        AssignDayHeaders();
    }

    /// <summary>One row standing for several: the newest one's entry, their items summed, the span of their times.</summary>
    private AuditEntryView BuildStackHead(List<AuditEntryView> members)
    {
        var newest = members[0];
        var oldest = members[^1];
        var head = new AuditEntryView
        {
            Entry = newest.Entry,
            Members = members,
            Container = newest.Container,
            Replaced = members.All(m => m.Replaced?.Dto.Code == newest.Replaced?.Dto.Code) ? newest.Replaced : null,
            Day = newest.Day,
            Time = newest.Time,
            Actor = newest.Actor,
            ActionName = newest.ActionName,
            Category = newest.Category,
            Source = members.Any(m => m.Source != null) ? newest.Source ?? members.First(m => m.Source != null).Source : null,
            EntityId = members.All(m => m.EntityId == newest.EntityId) ? newest.EntityId : 0,
        };
        if (newest.Entry.TimestampMs - oldest.Entry.TimestampMs >= 60_000) head.TimeFrom = oldest.Time;

        // A stack of different actions (break and place, take and put) is named for what they make up together
        bool mixed = members.Any(m => m.Entry.Action != newest.Entry.Action);
        string? family = RowStacking.Family(newest.Entry.Action);
        if (mixed && family != null)
        {
            bool fire = members.All(m => m.Entry.Action is AuditActions.FireSpread or AuditActions.FireBurn);
            head.ActionName = Lang.Get("auditmanager:stack-" + (fire ? "fire" : family));
        }

        // Building with more than one action or block: the blocks themselves become the items, broken ones out (−) and
        // placed ones in (+), since there is no one block to show in the container column
        bool blocksAsItems = family == RowStacking.BuildingFamily
            && (mixed || members.Any(m => m.Container?.ItemKey != newest.Container?.ItemKey || m.Replaced?.ItemKey != newest.Replaced?.ItemKey));
        if (blocksAsItems)
        {
            head.Container = null;
            head.Replaced = null;
        }
        // Explosions: the bomb leads, and every block blown up is an item
        bool explosion = family == RowStacking.ExplosionFamily;
        if (explosion) head.Container = members.FirstOrDefault(m => m.Entry.Action == AuditActions.Explosion && m.Container != null)?.Container;

        // Items summed by what they are (not just their code: two parchments can say different things) and which way they went. Each sum opens the first row it came from.
        var sums = new Dictionary<((string Code, long? Fingerprint, string? Name) Item, int Role), StackView>();
        void Add(AuditEntryView m, StackView s, int role)
        {
            var key = (s.ItemKey, role);
            int qty = s.Dto.Quantity > 0 ? s.Dto.Quantity : s.Stack?.StackSize ?? 1;
            if (sums.TryGetValue(key, out var sum))
            {
                sum.Dto.Quantity += qty;
                return;
            }
            var copy = new StackView
            {
                Dto = new AuditStackDto { Index = s.Dto.Index, Role = role, Class = s.Dto.Class, Code = s.Dto.Code, Quantity = qty, Bytes = s.Dto.Bytes },
                Stack = s.Stack,
                Slot = s.Slot,
                OwnerView = m,
                OwnerStack = s,
            };
            sums[key] = copy;
            head.Stacks.Add(copy);
        }
        foreach (var m in members)
        {
            if (blocksAsItems)
            {
                // The block a change replaced went out, like a broken one
                if (m.Replaced != null) Add(m, m.Replaced, (int)AuditStackRole.Broken);
                if (m.Container != null) Add(m, m.Container, m.Container.Dto.Role);
            }
            if (explosion && m.Entry.Action == AuditActions.ExplosionBlock && m.Container != null) Add(m, m.Container, m.Container.Dto.Role);
            foreach (var s in m.Items) Add(m, s, s.Dto.Role);
        }

        // Where: the one place they share, or how many places they span
        int places = members.Where(m => m.Entry.HasPosition).Select(m => (m.Entry.X, m.Entry.Y, m.Entry.Z, m.Entry.Dimension)).Distinct().Count();
        // (a move inside the player's own inventories, or another player's, is wherever they stood: the newest place says enough)
        head.Position = places > 1 && head.Entry.Action is not (AuditActions.InventoryShuffle or AuditActions.InventoryCreative or AuditActions.InventoryManagerTake or AuditActions.InventoryManagerPut) ? Lang.Get("auditmanager:stack-places", places) : newest.Position;
        head.Detail = explosion ? ExplosionDetail(members) : blocksAsItems ? BuildingDetail(members) : StackDetail(head, members, mixed);
        return head;
    }

    /// <summary>"2 explosions, 143 blocks blown up".</summary>
    private static string ExplosionDetail(List<AuditEntryView> members)
    {
        // An explosion's row counts its containers too, so those only count where its row isn't loaded
        int bombs = members.Count(m => m.Entry.Action == AuditActions.Explosion);
        int blocks = bombs > 0 ? members.Where(m => m.Entry.Action == AuditActions.Explosion).Sum(m => Math.Max(0, m.Entry.Quantity)) : members.Count(m => m.Entry.Action == AuditActions.ExplosionBlock);
        // Left standing, but robbed of contents or lock
        int damaged = members.Count(m => m.Entry.Action == AuditActions.ThieveryBlast);
        string text = blocks > 0 || damaged == 0 ? Lang.Get("auditmanager:stack-blownup", blocks) : "";
        if (damaged > 0) text += (text.Length > 0 ? ", " : "") + Lang.Get("auditmanager:stack-blastdamaged", damaged);
        return bombs > 1 ? Lang.Get("auditmanager:stack-explosions", bombs) + ", " + text : text;
    }

    /// <summary>What a building stack did, in counts: "12 broken, 15 placed, 2 changed".</summary>
    private static string BuildingDetail(List<AuditEntryView> members)
    {
        var parts = new List<string>();
        void Count(string action, string key)
        {
            int n = members.Count(m => m.Entry.Action == action);
            if (n > 0) parts.Add(Lang.Get("auditmanager:stack-" + key, n));
        }
        Count(AuditActions.BlockBreak, "broken");
        Count(AuditActions.BlockPlace, "placed");
        Count(AuditActions.BlockChange, "changed");
        Count(AuditActions.BlockFall, "fell");
        Count(AuditActions.FireSpread, "firespread");
        Count(AuditActions.FireBurn, "burned");
        return string.Join(", ", parts);
    }

    /// <summary>What is in a bag that was set down or taken back: shown as icons, but it isn't what the row is about.</summary>
    private static bool IsBagContents(string action, StackView s)
        => action is AuditActions.GroundPut or AuditActions.GroundTake && s.Dto.Role == (int)AuditStackRole.Contents;

    /// <summary>What a stacked row is about: the container, block or items, with the total moved. A chat or command stack shows its newest line.</summary>
    private string StackDetail(AuditEntryView head, List<AuditEntryView> members, bool mixed)
    {
        var e = head.Entry;
        if (e.Action is AuditActions.Chat or AuditActions.Command)
        {
            return Lang.Get("auditmanager:stack-more", members.Count - 1) + "   " + members[0].Detail;
        }
        var sb = new StringBuilder();
        if (head.Container is { } c && (c.Name == null ? c.Stack != null : c.Dto.Code == CaptureDead.CorpseCode)) sb.Append(c.DisplayName);
        else if (e.Action is AuditActions.GroundPut or AuditActions.GroundTake or AuditActions.ItemPickup or AuditActions.ItemDrop or AuditActions.Craft
                     or AuditActions.WrittenWordWallPut or AuditActions.WrittenWordWallTake
                     or AuditActions.InventoryShuffle or AuditActions.InventoryCreative
                 && head.Stacks.Where(s => s.Stack != null && !IsBagContents(e.Action, s)).Select(s => s.Stack!.GetName()).Distinct().ToList() is { Count: > 0 } names)
        {
            sb.Append(string.Join(", ", names.Take(3)));
            if (names.Count > 3) sb.Append(", …");
        }
        else if (!string.IsNullOrEmpty(e.Target)) sb.Append(NameOf(e.Target) ?? e.Target);
        // Items both ways (a container visit): the icons' − and + counts say it, one total would mean nothing
        int quantity = mixed ? 0 : members.Sum(m => Math.Max(0, m.Entry.Quantity));
        if (quantity > 0) sb.Append(sb.Length > 0 ? "  " : "").Append('x').Append(quantity);
        return sb.ToString();
    }

    /// <summary>
    /// Opens or shuts a stacked row, keeping the list where it is. Called from a row's click, while the cell list is still
    /// going through its cells, so the cells are rebuilt once that click has been handled.
    /// </summary>
    public void ToggleStack(AuditEntryView view)
    {
        if (view.Members == null) return;
        long id = view.Entry.Id;
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (!IsOpened()) return;
            if (!expandedStacks.Remove(id)) expandedStacks.Add(id);
            RebuildDisplay();
            ReloadList();
            if (!loading) SetListStatus();
        }, "auditmanager-togglestack");
    }

    /// <summary>
    /// Follows a trail fork's other way: the choice is kept with the trail (replacing any earlier one at that fork) and
    /// the trail is walked again. It is a view of its own, so Back returns to the way it went before.
    /// </summary>
    public void FollowBranch(AuditEntryView view)
    {
        var e = view.Entry;
        if (!view.Branch || followMode != FollowModes.Trail) return;
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (!IsOpened()) return;
            long forward = e.BranchForward ? 1 : 0;
            for (int i = 0; i + 4 < trailChoices.Count; i += 5)
            {
                if (trailChoices[i] == e.BranchFromId && trailChoices[i + 1] == e.BranchFromStack && trailChoices[i + 2] == forward)
                {
                    trailChoices.RemoveRange(i, 5);
                    break;
                }
            }
            trailChoices.AddRange(new[] { e.BranchFromId, e.BranchFromStack, forward, e.Id, e.TrailStack });
            lastSeenEntry = null;
            lastSeenText = "";
            RecomposeAndQuery();
        }, "auditmanager-followbranch");
    }

    /// <summary>Rebuilds the list's cells from <see cref="displayRows"/>, keeping the scroll position where it can.</summary>
    private void ReloadList()
    {
        if (!IsOpened() || listElem == null || clipBounds == null) return;
        ClearHovers();
        PressedCell = null;
        var scrollbar = SingleComposer.GetScrollbar("scrollbar");
        float keep = scrollbar.CurrentYPosition;
        listElem.ReloadCells(displayRows);
        UpdateScrollbar();
        double max = Math.Max(0, listElem.Bounds.fixedHeight - clipBounds.fixedHeight);
        scrollbar.CurrentYPosition = (float)Math.Clamp(keep, 0, max);
        shownScroll = scrollbar.CurrentYPosition;
        listElem.Bounds.fixedY = -scrollbar.CurrentYPosition;
        listElem.Bounds.CalcWorldBounds();
        // Closing a stack or turning stacking on can leave the list short
        LoadMoreIfEdgeShown(byUser: false);
    }

    /// <summary>
    /// The icon of an entity no logged stack stands for: its item, or a picture with its name (a "?" for a player, or a
    /// mod's entity this world doesn't know).
    /// </summary>
    private StackView EntityIcon(AuditEntryDto e, AuditEntryView view, string? entityCode)
    {
        // A player is the target by name, with the entity's code apart
        string code = entityCode ?? e.Target ?? "?";
        ItemStack? stack = null;
        try { stack = code.Contains(' ') ? null : ContainerFromCode(code) ?? CreatureFromCode(code); } catch { /* not a code */ }
        bool itself = stack != null && entityCode == null;
        string targetKey = "auditmanager:target-" + code.Replace(':', '-');
        string name = view.PlayerName != null ? view.PlayerName
            : entityCode != null && e.Target != null ? e.Target
            : Lang.HasTranslation(targetKey, true, false) ? Lang.Get(targetKey) : EntityNameOf(code) ?? code;
        // A sheet on a wall: the sheet
        if (stack == null && code == CaptureWrittenWord.WallSheetCode) stack = view.Stacks.FirstOrDefault(s => s.Stack != null)?.Stack?.Clone();
        return new StackView
        {
            Dto = new AuditStackDto { Index = -1, Role = (int)AuditStackRole.Container, Class = (int)(stack?.Class ?? EnumItemClass.Item), Code = code, Quantity = 1 },
            Stack = stack,
            Slot = stack != null ? new DummySlot(stack, dummyInventory) : null,
            Name = itself ? null : name,
        };
    }

    /// <summary>The item a corpse is drawn as.</summary>
    private const string CorpseIcon = "game:clutter-skull/humanoid";

    /// <summary>A block container, or an entity container through the item with the same code (boats, armor stands).</summary>
    private ItemStack? ContainerFromCode(string code)
    {
        var loc = new AssetLocation(code);
        if (capi.World.GetBlock(loc) is { Id: > 0 } block) return new ItemStack(block);
        if (capi.World.GetItem(loc) is { Id: > 0 } item) return new ItemStack(item);
        return null;
    }

    /// <summary>The creature item of an entity code (vanilla names them "creature-" + the entity's path), or null.</summary>
    private ItemStack? CreatureFromCode(string code)
    {
        if (code.Contains(' ')) return null;
        try
        {
            var loc = new AssetLocation(code);
            if (capi.World.GetItem(new AssetLocation(loc.Domain, "creature-" + loc.Path)) is { Id: > 0 } item) return new ItemStack(item);
        }
        catch { /* not a code */ }
        return null;
    }

    /// <summary>
    /// The name vanilla shows for a spot on an entity ("Port fore cargo storage", "Front left storage"): its selection
    /// box's lang entry, else the attachment point code.
    /// </summary>
    private static string SpotName(string entityCode, string spot)
    {
        try
        {
            string key = "creature-" + new AssetLocation(entityCode).ToShortString() + "-selectionbox-" + spot;
            string name = Lang.GetMatching(key);
            return name != key && !string.IsNullOrEmpty(name) ? name : spot;
        }
        catch { return spot; }
    }

    /// <summary>The display name of an entity code, or null when it has none.</summary>
    private static string? EntityNameOf(string code)
    {
        if (code.Contains(' ')) return null;
        try
        {
            var loc = new AssetLocation(code);
            string key = loc.Domain + ":item-creature-" + loc.Path;
            string name = Lang.GetMatching(key);
            return name != key && !string.IsNullOrEmpty(name) ? name : null;
        }
        catch { return null; }
    }

    private string FormatPos(int x, int y, int z, int dim)
    {
        // Relative is the default: the same coordinates the player sees (relative to the map middle). Absolute is the world block position.
        Vec3i shown = settings.AbsoluteCoords ? new Vec3i(x, y, z) : new BlockPos(x, y, z, dim).ToLocalPosition(capi);
        return dim != 0 ? $"{shown.X}, {shown.Y}, {shown.Z} (dim {dim})" : $"{shown.X}, {shown.Y}, {shown.Z}";
    }

    /// <summary>Opens the Settings dialog. Its coordinates and stacking switches call <see cref="RefreshPositions"/>.</summary>
    private bool OnOpenSettings()
    {
        settingsDialog ??= new GuiDialogAuditSettings(capi, settings, RefreshPositions);
        settingsDialog.Show();
        return true;
    }

    /// <summary>Rewrites the rows' positions and the location text, and stacks the rows again, after a setting changed.</summary>
    private void RefreshPositions()
    {
        ReformatPositions();
        UpdateLocationText();
        RebuildDisplay();
        // The cells build their header text when created, so they're rebuilt. The scroll position is kept.
        ReloadList();
        if (!loading) SetListStatus();
    }

    /// <summary>Writes the rows' coordinates again, in the coordinates Settings says to show.</summary>
    private void ReformatPositions()
    {
        foreach (var view in rows)
        {
            view.Position = view.Entry.HasPosition ? FormatPos(view.Entry.X, view.Entry.Y, view.Entry.Z, view.Entry.Dimension) : "";
        }
    }

    /// <summary>Data keys only kept for lookups and merging: they mean nothing to the reader.</summary>
    private static readonly HashSet<string> HiddenData = new() { "inventory", "ip", "new", "blockentity", "entityid", "decor", "stack", "imported", InteractionFrame.NoRoomKey, CaptureDead.CorpseKey, CaptureDead.OwnerKey, PlayerEntity.UidKey };

    /// <summary>Data values that are block or item codes, shown by name.</summary>
    private static readonly HashSet<string> CodeData = new() { "became", "replaced", "placed", "container", "block", "onto" };

    /// <summary>Data values that are block positions ("x,y,z,dim"), shown in the coordinates the browser uses.</summary>
    private static readonly HashSet<string> PosData = new() { "from", "to", "old from", "old to", AuditActions.PaidTo, AuditActions.StockFrom };

    private string? PosOf(string value)
    {
        var parts = value.Split(',');
        if (parts.Length != 4 || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int y)
            || !int.TryParse(parts[2], out int z) || !int.TryParse(parts[3], out int dim)) return null;
        return FormatPos(x, y, z, dim);
    }

    /// <summary>The name of a block or item code, or null when it is neither.</summary>
    private string? NameOf(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Contains(' ')) return null;
        try
        {
            var loc = new AssetLocation(code);
            if (capi.World.GetBlock(loc) is { Id: > 0 } block) return new ItemStack(block).GetName();
            if (capi.World.GetItem(loc) is { Id: > 0 } item) return new ItemStack(item).GetName();
        }
        catch { /* not a code */ }
        return null;
    }

    private string Describe(AuditEntryDto e, AuditEntryView view)
    {
        var sb = new StringBuilder();
        // Rows that are a log line: the line says it all (admin actions and auctions are read from vanilla's lines,
        // and a trade is one when the trade capture didn't record it)
        bool isTextLine = e.Action is AuditActions.VanillaAudit or AuditActions.ModAudit or AuditActions.Chat
                or AuditActions.Command or AuditActions.Auction or AuditActions.AdminKick or AuditActions.AdminBan or AuditActions.AdminUnban
                or AuditActions.AdminGameMode or AuditActions.AdminPrivilege or AuditActions.AdminConfig
            || (e.Action == AuditActions.Trade && e.Stacks.Count == 0 && !string.IsNullOrEmpty(e.Text));
        // A move between the player's own slots
        string? move = e.Action == AuditActions.InventoryShuffle && e.Target != null && e.Target.Contains(" -> ") ? MoveText.Readable(e.Target) : null;
        var swap = MoveText.Swap(move, view.Stacks.Count);
        // A container shows as an icon, so name it instead of printing its code
        // (an entity drawn by a picture is named by the target below)
        if (view.Container is { } c && (c.Name == null ? c.Stack != null : c.Dto.Code == CaptureDead.CorpseCode)
            // A death row's target is the killer: the corpse's name before it would read as theirs
            && e.Action != AuditActions.PlayerDeath) sb.Append(c.DisplayName);
        // A container attached to an entity: which entity, and which spot on it
        if (view.AttachedSpot != null && !string.IsNullOrEmpty(e.Target))
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(Lang.Get("auditmanager:attached-on", EntityNameOf(e.Target) ?? e.Target, SpotName(e.Target, view.AttachedSpot)));
        }
        else if (!isTextLine && e.Action is AuditActions.GroundPut or AuditActions.GroundTake or AuditActions.ItemPickup or AuditActions.ItemDrop
                     or AuditActions.WrittenWordWallPut or AuditActions.WrittenWordWallTake
                 && view.Stacks.Where(s => s.Stack != null && !IsBagContents(e.Action, s)).Select(s => s.Stack!.GetName()).Distinct().ToList() is { Count: > 0 } names)
        {
            // Items to or from the ground or the player: name what moved (the ground storage code adds nothing)
            sb.Append(string.Join(", ", names.Take(3)));
            if (names.Count > 3) sb.Append(", …");
        }
        else if (swap != null)
        {
            // Two items that traded places: where each one went, with its own count
            for (int i = 0; i < swap.Length; i++)
            {
                var s = view.Stacks[i];
                sb.Append(i > 0 ? ",  " : "").Append(s.Stack?.GetName() ?? s.Dto.Code);
                if (s.Dto.Quantity > 1) sb.Append(" x").Append(s.Dto.Quantity);
                sb.Append(": ").Append(MoveText.Target(swap[i].From, swap[i].To));
            }
        }
        else if (move != null) sb.Append(move);
        else if (!isTextLine && !string.IsNullOrEmpty(e.Target) && e.Action is not (AuditActions.GroundPut or AuditActions.GroundTake))
        {
            string? name = e.Target == CaptureDead.CorpseCode && view.CorpseOwner is { } owner ? Lang.Get("auditmanager:corpse-of", owner) : NameOf(e.Target);
            // An entity without a creature item: its name, not its code
            if (name == null && (AuditActions.IsFight(e.Action) || e.Action is AuditActions.EntityPlace or AuditActions.EntityMount or AuditActions.EntityDismount or AuditActions.ContainerOpen
                or AuditActions.DownedDown or AuditActions.TextWrite or AuditActions.PlayerHealStart or AuditActions.PlayerHeal)) name = EntityNameOf(e.Target);
            // A holder that is neither an item nor a block (a Written Word sheet on a wall)
            // (no colon in the key: the game would take what is before it as the domain)
            string targetKey = "auditmanager:target-" + e.Target.Replace(':', '-');
            if (name == null && Lang.HasTranslation(targetKey, true, false)) name = Lang.Get(targetKey);
            // The block the row leads with is already named
            string shown = name ?? e.Target;
            if (sb.ToString() != shown) sb.Append(sb.Length > 0 ? " " : "").Append(shown);
        }
        if (e.Quantity > 0 && !isTextLine && swap == null) sb.Append(sb.Length > 0 ? "  " : "").Append('x').Append(e.Quantity);
        if (!string.IsNullOrEmpty(e.Text))
        {
            if (sb.Length > 0) sb.Append("  ");
            if (e.Action == AuditActions.Chat && !string.IsNullOrEmpty(e.Target)) sb.Append('[').Append(e.Target).Append("] ");
            sb.Append(e.Text);
        }
        if (!string.IsNullOrEmpty(e.DataJson))
        {
            try
            {
                var data = JsonConvert.DeserializeObject<Dictionary<string, string>>(e.DataJson);
                if (data != null)
                {
                    foreach (var kv in data)
                    {
                        if (HiddenData.Contains(kv.Key)) continue;
                        // The slots of a move: said already
                        if (move != null && kv.Key is "from" or "to") continue;
                        // A player: named already
                        if (kv.Key == "entity" && view.PlayerUid != null) continue;
                        // A titled sheet is named by its title: once is enough
                        if (kv.Key == "title" && sb.ToString().Contains(kv.Value, StringComparison.Ordinal)) continue;
                        if (kv.Key == "slot" && view.AttachedSpot != null) continue;
                        // Gone: the action already says the block was taken, picked up or broken
                        if (kv.Key == "became" && kv.Value == "game:air") continue;
                        string value = CodeData.Contains(kv.Key) ? NameOf(kv.Value) ?? kv.Value
                            : PosData.Contains(kv.Key) ? PosOf(kv.Value) ?? kv.Value
                            : kv.Key == "mount" ? EntityNameOf(kv.Value) ?? kv.Value : kv.Value;
                        sb.Append("  ").Append(kv.Key).Append(": ").Append(value);
                    }
                }
            }
            catch { /* show the rest */ }
        }
        // Items that no longer exist show as "?" icons in the row
        // (never cut here: the row cuts it to its width and shows the rest on hover)
        return sb.ToString().Replace('\n', ' ');
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public override void Dispose()
    {
        capi.Event.MouseDown -= OnWorldMouseDown;
        ClearHovers();
        outline.Dispose();
        stackDialog?.Dispose();
        timePicker?.Dispose();
        itemPicker?.Dispose();
        settingsDialog?.Dispose();
        rowMenu?.Dispose();
        base.Dispose();
    }
}

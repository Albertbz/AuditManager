using System;
using System.Collections.Generic;
using System.Linq;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace AuditManager;

/// <summary>An entry as the browser shows it: the packet data plus resolved client stacks.</summary>
public sealed class AuditEntryView
{
    public AuditEntryDto Entry = null!;
    public readonly List<StackView> Stacks = new();
    /// <summary>The container of a take/put, shown in front of the items. May be built client side (not in <see cref="Stacks"/>).</summary>
    public StackView? Container;
    /// <summary>For a changed block: the block it replaced, built client side. The row shows it, an arrow, then the new block.</summary>
    public StackView? Replaced;
    /// <summary>The stacks shown as item icons in the row: everything except the container.</summary>
    public IEnumerable<StackView> Items => Stacks.Where(s => !ReferenceEquals(s, Container));
    /// <summary>The local day of the entry, for the day headers.</summary>
    public DateTime Day;
    /// <summary>The day's name, as its header shows it.</summary>
    public string DayLabel = "";
    /// <summary>Set on the first row of each day: the header shown above it.</summary>
    public string? DayHeader;
    /// <summary>Local time of day; the date is in the day header.</summary>
    public string Time = "";
    public string Actor = "";
    public string ActionName = "";
    /// <summary>The action's registered category (Other when unknown); colours the action when no items moved.</summary>
    public AuditCategory Category;
    /// <summary>Coordinates as the player sees them, empty when the entry has no position.</summary>
    public string Position = "";
    public string Detail = "";
    /// <summary>Where an imported entry came from (file and source id), null for live entries.</summary>
    public string? Source;
    /// <summary>The entity the entry is about (its "entityid" data), 0 when none.</summary>
    public long EntityId;
    /// <summary>When that entity is a player (see <see cref="PlayerEntity"/>): who.</summary>
    public string? PlayerUid, PlayerName;
    /// <summary>For a container attached to that entity (a crate on a boat): its attachment point code ("slot" data).</summary>
    public string? AttachedSpot;
    /// <summary>For a row about a player's corpse (the Dead mod): whose it is.</summary>
    public string? CorpseOwner;

    /// <summary>
    /// Set on a stacked row: the rows it stands for, newest first (at least two). Its <see cref="Entry"/> is the newest's,
    /// its items are theirs summed. Null on a row of its own.
    /// </summary>
    public List<AuditEntryView>? Members;
    /// <summary>A stacked row that is open: its members are shown under it.</summary>
    public bool Expanded;
    /// <summary>A row shown under its open stack.</summary>
    public bool IsMember;
    /// <summary>On a stacked row spanning more than a minute: the time of its oldest row.</summary>
    public string? TimeFrom;
    /// <summary>Not an entry but the row saying there are more to load: -1 newer ones above, 1 older ones below (see <see cref="AuditEdgeCell"/>).</summary>
    public int Edge;
    /// <summary>In a trail: not a hop but another way the trail could have gone at a fork (see <see cref="AuditEntryDto.TrailBranch"/>).</summary>
    public bool Branch;
    /// <summary>Done in creative mode: a block broken there dropped nothing, one placed there is a copy.</summary>
    public bool InCreative;
}

public sealed class StackView
{
    public AuditStackDto Dto = null!;
    /// <summary>Null when the collectible doesn't exist in this world (mod removed).</summary>
    public ItemStack? Stack;
    public DummySlot? Slot;
    /// <summary>What it is, when <see cref="Stack"/> is only a picture of it: "Bob's corpse", drawn as a skull. Null when the stack is the thing itself.</summary>
    public string? Name;
    /// <summary>Its name, or null when its collectible doesn't exist in this world.</summary>
    public string? DisplayName => Name ?? Stack?.GetName();
    private (string Code, long? Fingerprint, string? Name)? itemKey;
    /// <summary>What it is counted by in a stacked row (see <see cref="RowStacking.ItemKey"/>). Kept: the list is rebuilt often, and this reads the whole stack.</summary>
    public (string Code, long? Fingerprint, string? Name) ItemKey => itemKey ??= RowStacking.ItemKey(Dto, DisplayName);
    /// <summary>
    /// On a stacked row's summed item: the row and stack it was summed from first, so a click opens a real entry
    /// (giving and following need one). Null on a row's own stacks.
    /// </summary>
    public AuditEntryView? OwnerView;
    public StackView? OwnerStack;
}

/// <summary>A cell of the browser's list, which the day header kept at the top reads (an entry row or an edge row).</summary>
public interface IAuditRowCell : IGuiElementCell
{
    AuditEntryView View { get; }
}

/// <summary>What a row needs from the dialog it lives in.</summary>
public interface IAuditCellHost
{
    /// <summary>True while something drawn over the list (an open dropdown, or another dialog) owns the mouse.</summary>
    bool InputBlocked { get; }
    /// <summary>The row the current mouse press started on; rows only react to presses that started on them.</summary>
    object? PressedCell { get; set; }
    /// <summary>The mouse entered (<paramref name="hovered"/> true) or left a row. The host outlines the row's block in the world.</summary>
    void SetRowHovered(AuditEntryView view, bool hovered);
    void OnStackClicked(AuditEntryView view, StackView stack);
    /// <summary>The player was clicked: the host filters by them, or first offers to open their inventory (see <see cref="InventoryManagerLink"/>).</summary>
    void OnPlayerClicked(AuditEntryView view);
    void FilterByAction(AuditEntryView view);
    /// <summary>The coordinates were clicked: the host offers to teleport there or to filter by them.</summary>
    void OnPositionClicked(AuditEntryView view);
    /// <summary>True where something drawn over the rows (the day header kept at the top of the list) takes the mouse.</summary>
    bool CoversPoint(int x, int y);
    /// <summary>The mouse is on a text the row had to cut: the host shows all of it. Asked for on every frame it should show.</summary>
    void ShowCutText(string text);
    /// <summary>A stacked row was clicked: the host opens or shuts it.</summary>
    void ToggleStack(AuditEntryView view);
    /// <summary>A trail fork's other way was clicked: the host follows the trail that way instead.</summary>
    void FollowBranch(AuditEntryView view);
}

/// <summary>
/// One row of the browser, in fixed columns so rows line up: the time; the player over the action; the summary over
/// the coordinates and an "imported" tag; then the container (or block) in a column of its own and the items.
/// Each item carries its own signed count (red − out, green + in), and rows that move items both ways list the outgoing
/// ones first. The player and action are links that filter by them (the player can also offer to open their inventory), the coordinates offer to teleport there or to set
/// them as the location, and the item
/// icons show the normal tooltip on hover and open the stack details on click. Every text is one line, cut with "…"
/// when it doesn't fit, so nothing can wrap onto the line below; hovering a cut text shows all of it.
/// The first row of a day also carries the day's header above it. Modelled on vanilla's AuctionCellEntry.
/// </summary>
public sealed class AuditCellEntry : GuiElement, IAuditRowCell
{
    public const double UnscaledCellHeight = 46;
    public const double DayHeaderHeight = 26;
    public const double DayTextX = 4;
    public const double DayTextY = 3;

    /// <summary>The font of the day headers, in the rows and on the one that stays at the top of the list.</summary>
    public static CairoFont DayFont() => CairoFont.WhiteDetailText().WithWeight(FontWeight.Bold).WithColor(new[] { 0.85, 0.78, 0.62, 1.0 });
    private const double IconSize = 34;
    private const double SlotPitch = 37;
    /// <summary>Slots in the item area, "+N" included.</summary>
    public const int MaxIcons = 8;
    private const double DividerWidth = 9;
    private const double ArrowWidth = 22;
    /// <summary>Room kept after a stacked row's action for its "▸ ×N".</summary>
    private const double StackBadgeWidth = 52;
    /// <summary>Where the line runs that marks the rows under an open stack.</summary>
    private const double MemberLineX = 8;

    // Columns (unscaled, from the cell's left edge)
    private const double StripWidth = 3;
    private const double TimeX = 15;
    private const double WhoX = 86;
    private const double WhoWidth = 160;
    private const double SubjectX = 256;
    private const double ContainerColumn = 42;
    private const double Line1Y = 4;
    private const double Line2Y = 24;

    private static readonly double[] Red = { 1.0, 0.5, 0.45, 1.0 };
    private static readonly double[] Green = { 0.55, 0.9, 0.5, 1.0 };
    private static readonly double[] Blue = { 0.62, 0.8, 1.0, 1.0 };

    // Kinds of action, for rows where nothing moved. Kept clear of red/green (direction), blue (links) and the players' gold.
    private static readonly double[] Exchange = { 0.95, 0.8, 0.45, 1.0 };
    private static readonly double[] Admin = { 1.0, 0.72, 0.4, 1.0 };
    private static readonly double[] Punish = { 1.0, 0.42, 0.3, 1.0 };
    private static readonly double[] CommandColor = { 0.78, 0.65, 1.0, 1.0 };
    private static readonly double[] ChatColor = { 0.8, 0.83, 0.92, 1.0 };
    private static readonly double[] Join = { 0.5, 0.85, 0.8, 1.0 };
    private static readonly double[] Leave = { 0.62, 0.62, 0.62, 1.0 };
    private static readonly double[] Mount = { 0.6, 0.8, 0.78, 1.0 };
    private static readonly double[] Modified = { 0.92, 0.85, 0.5, 1.0 };
    private static readonly double[] Quiet = { 0.75, 0.75, 0.75, 1.0 };
    private static readonly double[] Quieter = { 0.65, 0.65, 0.65, 1.0 };
    private static readonly double[] External = { 0.6, 0.6, 0.6, 1.0 };
    private static readonly double[] ModColor = { 0.95, 0.7, 0.85, 1.0 };

    /// <summary>The colour of an action's name when no items moved: a few actions of their own, then by category. Null = white.</summary>
    private static double[]? KindColor(string action, AuditCategory category) => action switch
    {
        AuditActions.AdminKick or AuditActions.AdminBan => Punish,
        AuditActions.Command => CommandColor,
        AuditActions.PlayerJoin => Join,
        AuditActions.PlayerLeave => Leave,
        AuditActions.EntityMount or AuditActions.EntityDismount or AuditActions.DownedMove or AuditActions.DeadMove => Mount,
        AuditActions.DownedRevive or AuditActions.DownedWake or AuditActions.PlayerHealStart or AuditActions.PlayerHeal => Green,
        AuditActions.BlockChange or AuditActions.BlockFall => Modified,
        AuditActions.FireSpread => Punish,
        AuditActions.BlockUse or AuditActions.ContainerOpen or AuditActions.ThieveryKeyUse => Quiet,
        AuditActions.ThieveryPick or AuditActions.ThieveryPickFail or AuditActions.ThieveryPickpocketFail => Punish,
        AuditActions.InventoryShuffle => Quieter,
        AuditActions.Trade or AuditActions.Craft => Exchange,
        _ => category switch
        {
            AuditCategory.Admin => Admin,
            AuditCategory.Chat => ChatColor,
            AuditCategory.Vanilla => External,
            AuditCategory.Mod => ModColor,
            _ => null,
        },
    };

    private readonly AuditEntryView view;
    private readonly IAuditCellHost host;
    private readonly double top;
    private readonly ElementBounds rowBounds;

    /// <summary>A line of text at a fixed place in the row; with an action it is a link.</summary>
    private sealed class TextPiece
    {
        public string Text = "";
        public CairoFont Font = null!;
        public double X, Y;
        /// <summary>Widest the text may be (unscaled): it is cut with "…" past that.</summary>
        public double MaxWidth;
        /// <summary>Right edge of its column (unscaled): a piece placed after another stops there. NaN = no edge.</summary>
        public double Limit = double.NaN;
        public EnumTextOrientation Align = EnumTextOrientation.Left;
        /// <summary>Leftmost the text may start (unscaled), however wide it is. NaN = no bound.</summary>
        public double MinX = double.NaN;
        /// <summary>Y is the line the text is centred on, not its top.</summary>
        public bool CenterOnY;
        public Action? OnClick;
        public LoadedTexture? Texture;
        /// <summary>The whole text, when the row only had room for part of it.</summary>
        public string? CutText;
        /// <summary>Where it was drawn, scaled and relative to the cell.</summary>
        public double DrawX, DrawY;
    }
    private readonly List<TextPiece> texts = new();

    /// <summary>An icon: a stack (null slot = no longer in this world, drawn as "?") and its signed count.</summary>
    private sealed class Icon
    {
        public ElementBounds Bounds = null!;
        public StackView Stack = null!;
        public int Sign;
        public bool IsContainer;
        public TextPiece? Count;
    }
    private readonly List<Icon> icons = new();
    /// <summary>The "+N" for items that didn't fit; clicking opens the first of them.</summary>
    private readonly TextPiece? morePiece;
    private readonly StackView? firstHidden;
    /// <summary>Thin lines between the outgoing and incoming items, x relative to the cell.</summary>
    private readonly List<double> dividers = new();
    /// <summary>Colour of the strip on the row's left edge: the overall direction, grey when items went both ways.</summary>
    private readonly double[]? stripColor;

    private LoadedTexture hoverTexture, linkHoverTexture, frameTexture, redTexture, greenTexture, greyTexture;
    private bool composed;
    private StackView? hovered;
    // Whether the host was told the mouse is on this row (it outlines the row's block while it is)
    private bool rowHovered;

    public bool Visible { get; set; } = true;

    public AuditEntryView View => view;

    ElementBounds IGuiElementCell.Bounds => Bounds;

    public AuditCellEntry(ICoreClientAPI capi, ElementBounds bounds, AuditEntryView view, IAuditCellHost host)
        : base(capi, bounds)
    {
        this.view = view;
        this.host = host;
        top = view.DayHeader != null ? DayHeaderHeight : 0;
        double width = bounds.fixedWidth;
        rowBounds = ElementBounds.Fixed(0, top, width, UnscaledCellHeight).WithParent(Bounds);

        // ---- Icon area: the container column, then the items, right-aligned as a block so every row lines up ----
        double itemsX = width - MaxIcons * SlotPitch;
        double containerX = itemsX - ContainerColumn;
        double iconY = top + (UnscaledCellHeight - IconSize) / 2;
        // (an entity's icon built client side holds nothing: a boat picked up whole came to the player, not out of the boat)
        bool hasContainer = view.Container != null && (view.EntityId == 0 || view.Container.Dto.Index >= 0);

        // A changed block: the old block in the container column, an arrow, then the new block.
        // A container this world doesn't know is still shown there, as "?".
        var leading = new List<StackView>();
        StackView? columnStack = view.Container;
        bool arrow = false;
        if (view.Replaced != null && columnStack != null)
        {
            leading.Add(columnStack);
            columnStack = view.Replaced;
            arrow = true;
        }
        if (columnStack != null)
        {
            icons.Add(new Icon
            {
                Bounds = ElementBounds.Fixed(containerX + (ContainerColumn - IconSize) / 2 - 4, iconY, IconSize, IconSize).WithParent(Bounds),
                Stack = columnStack,
                IsContainer = true,
            });
        }

        // Items, outgoing first, then incoming, then those that only came along (a weapon, a snapshot)
        var items = view.Items.Select(s => (Stack: s, Sign: SignOf(s, hasContainer))).ToList();
        var groups = new[] { items.Where(i => i.Sign < 0).ToList(), items.Where(i => i.Sign > 0).ToList(), items.Where(i => i.Sign == 0).ToList() };
        bool bothWays = groups[0].Count > 0 && groups[1].Count > 0;

        double areaWidth = MaxIcons * SlotPitch;
        double x = 0;
        if (arrow)
        {
            texts.Add(new TextPiece { Text = "→", Font = CairoFont.WhiteSmallishText().WithColor(new[] { 0.8, 0.8, 0.8, 1.0 }), X = itemsX, Y = top + 12, MaxWidth = ArrowWidth });
            x += ArrowWidth;
        }
        // The new block of a change comes right after the arrow, ahead of any items
        var ordered = new List<List<(StackView Stack, int Sign)>> { leading.Select(s => (s, 0)).ToList() };
        ordered.AddRange(groups);
        int total = ordered.Sum(g => g.Count);
        int placed = 0;
        bool full = false;
        for (int g = 0; g < ordered.Count && !full; g++)
        {
            if (ordered[g].Count == 0) continue;
            // The divider goes between the outgoing and the incoming stacks
            if (g == 2 && bothWays)
            {
                dividers.Add(itemsX + x + DividerWidth / 2 - 1);
                x += DividerWidth;
            }
            foreach (var (stack, sign) in ordered[g])
            {
                int left = total - placed;
                // Room for this one, and for "+N" after it unless it is the last
                bool fits = x + IconSize <= areaWidth && (left == 1 || x + SlotPitch + IconSize <= areaWidth);
                if (!fits)
                {
                    full = true;
                    firstHidden = stack;
                    break;
                }
                var icon = new Icon
                {
                    Bounds = ElementBounds.Fixed(itemsX + x, iconY, IconSize, IconSize).WithParent(Bounds),
                    Stack = stack,
                    Sign = sign,
                };
                int qty = Math.Abs(stack.Dto.Quantity > 0 ? stack.Dto.Quantity : stack.Stack?.StackSize ?? 0);
                string? count = sign != 0 ? (sign > 0 ? "+" : "−") + CompactCount(qty) : qty > 1 ? CompactCount(qty) : null;
                if (count != null)
                {
                    var font = CairoFont.WhiteDetailText().WithFontSize(13).WithWeight(FontWeight.Bold)
                        .WithColor(sign > 0 ? Green : sign < 0 ? Red : new[] { 1.0, 1.0, 1.0, 1.0 })
                        .WithStroke(new[] { 0.0, 0.0, 0.0, 0.9 }, 2);
                    icon.Count = new TextPiece { Text = count, Font = font, X = itemsX + x + IconSize + 1, Y = iconY + IconSize - 17, MaxWidth = IconSize + 6, Align = EnumTextOrientation.Right, MinX = itemsX + x };
                }
                icons.Add(icon);
                x += SlotPitch;
                placed++;
            }
        }
        int hidden = total - placed;
        if (hidden > 0)
        {
            var moreFont = CairoFont.WhiteDetailText().WithWeight(FontWeight.Bold).WithColor(Blue);
            morePiece = new TextPiece { Text = "+" + hidden, Font = moreFont, X = itemsX + x + IconSize / 2, Y = iconY + 8, MaxWidth = IconSize, Align = EnumTextOrientation.Center };
        }

        // ---- Direction: the row's strip and the action's colour ----
        int outCount = groups[0].Count, inCount = groups[1].Count;
        double[]? actionColor;
        if (outCount > 0 && inCount > 0)
        {
            stripColor = new[] { 0.6, 0.6, 0.6, 1.0 };
            actionColor = view.Entry.Action is AuditActions.Trade or AuditActions.Craft ? Exchange : null;
        }
        else if (outCount > 0) stripColor = actionColor = Red;
        else if (inCount > 0) stripColor = actionColor = Green;
        else
        {
            // Nothing moved that the row shows: the action still says which way (a block broken or placed), and a kill is red
            stripColor = actionColor = view.Entry.Action switch
            {
                AuditActions.InventoryPut or AuditActions.BlockPlace or AuditActions.GroundPut or AuditActions.CarryPlace or AuditActions.CarryDrop
                    or AuditActions.BlockReinforce or AuditActions.BlockLock or AuditActions.InventoryManagerPut => Green,
                AuditActions.InventoryTake or AuditActions.BlockBreak or AuditActions.FireBurn or AuditActions.Explosion or AuditActions.ExplosionBlock or AuditActions.ThieveryBlast or AuditActions.BlockWeaken or AuditActions.ItemDrop or AuditActions.GroundTake or AuditActions.CarryPickup
                    or AuditActions.BlockUnreinforce or AuditActions.InventoryManagerTake => Red,
                _ when AuditActions.IsFight(view.Entry.Action) => Red,
                AuditActions.PlayerDeath or AuditActions.DownedDown or AuditActions.DownedKnock or AuditActions.DownedExecute => Red,
                _ => null,
            };
            // Otherwise only the action's text is coloured, by what kind of action it is: the strip stays for direction
            actionColor ??= KindColor(view.Entry.Action, view.Category);
        }
        // The strip says the healing item was used up, the action is a good thing
        if (view.Entry.Action == AuditActions.DownedRevive || AuditActions.IsHealing(view.Entry.Action)) actionColor = Green;

        // ---- Text columns ----
        bool anyIcons = icons.Count > 0 || morePiece != null || arrow;
        double subjectWidth = (anyIcons ? containerX - 8 : width - 4) - SubjectX;

        var timeFont = CairoFont.WhiteDetailText().WithColor(new[] { 0.75, 0.75, 0.75, 1.0 });
        var playerFont = CairoFont.WhiteDetailText().WithWeight(FontWeight.Bold).WithColor(new[] { 1.0, 0.86, 0.58, 1.0 });
        var actionFont = CairoFont.WhiteDetailText().WithWeight(FontWeight.Bold).WithColor(actionColor ?? new[] { 1.0, 1.0, 1.0, 1.0 });
        var detailFont = CairoFont.WhiteDetailText().WithFontSize(13).WithColor(new[] { 0.85, 0.85, 0.85, 1.0 });
        var posFont = CairoFont.WhiteDetailText().WithFontSize(13).WithColor(Blue);
        var tagFont = CairoFont.WhiteDetailText().WithFontSize(12).WithColor(new[] { 0.6, 0.6, 0.6, 1.0 });

        if (view.DayHeader != null)
        {
            texts.Add(new TextPiece { Text = view.DayHeader, Font = DayFont(), X = DayTextX, Y = DayTextY, MaxWidth = width - 8 });
        }
        // The time stands alone in its column, centred on the row's height. A stack over more than a minute shows when it began under it.
        if (view.TimeFrom != null)
        {
            texts.Add(new TextPiece { Text = view.Time, Font = timeFont, X = TimeX, Y = top + Line1Y, MaxWidth = WhoX - TimeX - 4 });
            var fromFont = CairoFont.WhiteDetailText().WithFontSize(12).WithColor(new[] { 0.6, 0.6, 0.6, 1.0 });
            texts.Add(new TextPiece { Text = "– " + view.TimeFrom, Font = fromFont, X = TimeX, Y = top + Line2Y + 2, MaxWidth = WhoX - TimeX - 4 });
        }
        else
        {
            texts.Add(new TextPiece { Text = view.Time, Font = timeFont, X = TimeX, Y = top + UnscaledCellHeight / 2, CenterOnY = true, MaxWidth = WhoX - TimeX - 4 });
        }
        texts.Add(new TextPiece
        {
            Text = view.Actor, Font = playerFont, X = WhoX, Y = top + Line1Y, MaxWidth = WhoWidth,
            // Filters by the full name, whatever the row has room to show
            OnClick = view.Entry.ActorName != null ? () => host.OnPlayerClicked(view) : null,
        });
        bool stacked = view.Members != null;
        bool badge = stacked || view.Branch;
        texts.Add(new TextPiece { Text = view.ActionName, Font = actionFont, X = WhoX, Y = top + Line2Y, MaxWidth = badge ? WhoWidth - StackBadgeWidth : WhoWidth, OnClick = () => host.FilterByAction(view) });
        if (view.Branch)
        {
            // Another way at a fork: following it makes it the trail, and the way it replaces becomes the other way
            var branchFont = CairoFont.WhiteDetailText().WithWeight(FontWeight.Bold).WithColor(Blue);
            texts.Add(new TextPiece
            {
                Text = Lang.Get("auditmanager:button-followbranch"), Font = branchFont, X = double.NaN, Y = top + Line2Y,
                MaxWidth = StackBadgeWidth, Limit = SubjectX - 4, OnClick = () => host.FollowBranch(view),
            });
        }
        if (stacked)
        {
            // How many rows the stack stands for; clicking it (or anywhere free on the row) opens the stack
            var badgeFont = CairoFont.WhiteDetailText().WithWeight(FontWeight.Bold).WithColor(Blue);
            texts.Add(new TextPiece
            {
                Text = (view.Expanded ? "▾ ×" : "▸ ×") + view.Members!.Count, Font = badgeFont, X = double.NaN, Y = top + Line2Y,
                MaxWidth = StackBadgeWidth, Limit = SubjectX - 4, OnClick = () => host.ToggleStack(view),
            });
        }
        texts.Add(new TextPiece { Text = view.Detail, Font = detailFont, X = SubjectX, Y = top + Line1Y + 1, MaxWidth = subjectWidth });
        // Second line: the coordinates and the imported tag, the tag placed after them once their width is known
        double subjectEnd = SubjectX + subjectWidth;
        if (view.Position.Length > 0)
        {
            texts.Add(new TextPiece { Text = view.Position, Font = posFont, X = SubjectX, Y = top + Line2Y + 1, MaxWidth = subjectWidth, OnClick = () => host.OnPositionClicked(view) });
        }
        if (view.Source != null)
        {
            texts.Add(new TextPiece { Text = Lang.Get("auditmanager:tag-imported"), Font = tagFont, X = view.Position.Length > 0 ? double.NaN : SubjectX, Y = top + Line2Y + 2, MaxWidth = 100, Limit = subjectEnd });
        }

        hoverTexture = new LoadedTexture(capi);
        linkHoverTexture = new LoadedTexture(capi);
        frameTexture = new LoadedTexture(capi);
        redTexture = new LoadedTexture(capi);
        greenTexture = new LoadedTexture(capi);
        greyTexture = new LoadedTexture(capi);
    }

    /// <summary>
    /// Which way a stack went: −1 out of the container, block or inventory the row is about, +1 into it, 0 when it only
    /// came along (the weapon of a kill, an inventory snapshot).
    /// </summary>
    private int SignOf(StackView s, bool hasContainer) => (AuditStackRole)s.Dto.Role switch
    {
        // The material of a reinforcement goes onto the block, like a padlock does (it is stored as used up: it never comes back off)
        // So does what a click used up on a block (fertilizer, daub), and the bowl a meal was taken in
        AuditStackRole.Consumed when view.Entry.Action is AuditActions.BlockReinforce or AuditActions.BlockUse or AuditActions.ContainerOpen or AuditActions.InventoryTake => 1,
        AuditStackRole.Taken or AuditStackRole.Dropped or AuditStackRole.Sold or AuditStackRole.Broken or AuditStackRole.Consumed
            or AuditStackRole.Carried => -1,
        // What a dead player lost to their corpse
        AuditStackRole.Put when view.Entry.Action == AuditActions.PlayerDeath => -1,
        AuditStackRole.Put or AuditStackRole.Placed or AuditStackRole.Created or AuditStackRole.Given or AuditStackRole.Bought
            or AuditStackRole.MadeOnGround or AuditStackRole.MadeInto => 1,
        // Off the block it came from (a bush, loose stones), or into the player's inventory when there is none
        AuditStackRole.PickedUp => hasContainer ? -1 : 1,
        // Bought at a stall, but it fell on the ground
        AuditStackRole.Contents when view.Entry.Action == AuditActions.Trade => 1,
        // A broken container's contents came out with it
        AuditStackRole.Contents when AuditActions.SpillsFromBlock(view.Entry.Action) || view.Entry.Action is AuditActions.WrittenWordDrop or AuditActions.ThieveryPickpocket or AuditActions.PlayerEquip || AuditActions.SpillsFromCorpse(view.Entry.Action) => -1,
        // A carried block's contents (or those of a chest put on a boat) stay in it: they are shown as in it, not as moved
        // What a death dropped (what was kept is listed as Other)
        AuditStackRole.Contents when view.Entry.Action == AuditActions.PlayerDeath => -1,
        _ => 0,
    };

    /// <summary>A slot's count short enough to fit on the slot: 1000 → 1k, 1500 → 1.5k, 2500000 → 2.5M.</summary>
    private static string CompactCount(int n)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (n < 1000) return n.ToString(inv);
        if (n < 1_000_000) return (n < 10_000 ? Math.Floor(n / 100.0) / 10 : Math.Floor(n / 1000.0)).ToString(inv) + "k";
        return (n < 10_000_000 ? Math.Floor(n / 100_000.0) / 10 : Math.Floor(n / 1_000_000.0)).ToString(inv) + "M";
    }

    /// <summary>The text cut with "…" so it is at most <paramref name="maxWidth"/> (unscaled) wide.</summary>
    internal static string Fit(string text, CairoFont font, double maxWidth)
    {
        double max = scaled(maxWidth);
        // No letter is narrower than 1 (unscaled): measuring more of a long text than that could fit is wasted
        int lo = 0, hi = Math.Min(text.Length, (int)maxWidth);
        if (hi == text.Length && font.GetTextExtents(text).XAdvance <= max) return text;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.GetTextExtents(text.Substring(0, mid).TrimEnd() + "…").XAdvance <= max) lo = mid;
            else hi = mid - 1;
        }
        return text.Substring(0, lo).TrimEnd() + "…";
    }

    private void Recompose()
    {
        composed = true;
        // Lay out the texts. A piece with no X follows the one before it on its line
        TextPiece? previous = null;
        foreach (var t in texts.Concat(icons.Select(i => i.Count).OfType<TextPiece>()).Append(morePiece).OfType<TextPiece>())
        {
            double maxWidth = t.MaxWidth;
            double x = scaled(t.X);
            if (double.IsNaN(t.X))
            {
                x = previous?.Texture != null ? previous.DrawX + previous.Texture.Width + scaled(10) : scaled(SubjectX);
            }
            if (!double.IsNaN(t.Limit)) maxWidth = Math.Min(maxWidth, (scaled(t.Limit) - x) / RuntimeEnv.GUIScale);
            t.Texture?.Dispose();
            t.Texture = null;
            t.CutText = null;
            // No room left on its line
            if (maxWidth < 12) continue;
            string whole = t.Text.Replace('\n', ' ');
            string text = Fit(whole, t.Font, maxWidth);
            if (text != whole) t.CutText = whole;
            t.Texture = api.Gui.TextTexture.GenTextTexture(text, t.Font);
            t.DrawX = t.Align switch
            {
                EnumTextOrientation.Right => x - t.Texture.Width,
                EnumTextOrientation.Center => x - t.Texture.Width / 2.0,
                _ => x,
            };
            if (!double.IsNaN(t.MinX)) t.DrawX = Math.Max(t.DrawX, scaled(t.MinX));
            t.DrawY = t.CenterOnY ? scaled(t.Y) - t.Texture.Height / 2.0 : scaled(t.Y);
            previous = t;
        }

        Solid(ref hoverTexture, 0, 0, 0, 0.2);
        Solid(ref linkHoverTexture, 1, 1, 1, 0.14);
        Solid(ref frameTexture, 1, 1, 1, 0.3);
        Solid(ref redTexture, Red[0], Red[1], Red[2], 0.9);
        Solid(ref greenTexture, Green[0], Green[1], Green[2], 0.9);
        Solid(ref greyTexture, 0.6, 0.6, 0.6, 0.9);
    }

    private void Solid(ref LoadedTexture texture, double r, double g, double b, double a)
    {
        var surface = new ImageSurface(Format.Argb32, 2, 2);
        var ctx = genContext(surface);
        ctx.SetSourceRGBA(r, g, b, a);
        ctx.Paint();
        generateTexture(surface, ref texture);
        ctx.Dispose();
        surface.Dispose();
    }

    /// <summary>The link under the mouse and where it is drawn (scaled, relative to the cell), if any.</summary>
    private (Action OnClick, double X, double Y, double W, double H)? LinkAt(int mx, int my)
    {
        double rx = mx - Bounds.absX, ry = my - Bounds.absY;
        foreach (var t in texts)
        {
            if (t.OnClick == null || t.Texture == null) continue;
            double w = t.Texture.Width, h = t.Texture.Height;
            if (rx >= t.DrawX && rx <= t.DrawX + w && ry >= t.DrawY && ry <= t.DrawY + h) return (t.OnClick, t.DrawX, t.DrawY, w, h);
        }
        return null;
    }

    /// <summary>The whole of the text under the mouse, if the row had to cut it.</summary>
    private string? CutTextAt(int mx, int my)
    {
        double rx = mx - Bounds.absX, ry = my - Bounds.absY;
        foreach (var t in texts)
        {
            if (t.CutText == null || t.Texture == null) continue;
            if (rx >= t.DrawX && rx <= t.DrawX + t.Texture.Width && ry >= t.DrawY && ry <= t.DrawY + t.Texture.Height) return t.CutText;
        }
        return null;
    }

    /// <summary>Whether the mouse is on the "+N" text (with the same padding the link highlight has).</summary>
    private bool OverMore(int mx, int my)
    {
        if (morePiece?.Texture is not { } t) return false;
        double pad = scaled(3);
        double rx = mx - Bounds.absX, ry = my - Bounds.absY;
        return rx >= morePiece.DrawX - pad && rx <= morePiece.DrawX + t.Width + pad && ry >= morePiece.DrawY && ry <= morePiece.DrawY + t.Height;
    }

    // Also off while the mouse is on the day header that stays at the top of the list
    private bool MouseActive(int mx, int my) =>
        !host.InputBlocked && (InsideClipBounds == null || InsideClipBounds.PointInside(mx, my)) && !host.CoversPoint(mx, my);

    private void DrawText(TextPiece? t, float z = 50)
    {
        if (t?.Texture == null) return;
        api.Render.Render2DTexturePremultipliedAlpha(t.Texture.TextureId, Bounds.renderX + t.DrawX, Bounds.renderY + t.DrawY, t.Texture.Width, t.Texture.Height, z);
    }

    public void OnRenderInteractiveElements(ICoreClientAPI api, float deltaTime)
    {
        if (!composed) Recompose();

        int mx = api.Input.MouseX, my = api.Input.MouseY;
        bool active = MouseActive(mx, my);

        // Only the row itself counts, not its day header
        bool overRow = active && rowBounds.PointInside(mx, my);
        if (overRow != rowHovered)
        {
            rowHovered = overRow;
            host.SetRowHovered(view, overRow);
        }
        if (overRow)
        {
            api.Render.Render2DTexturePremultipliedAlpha(hoverTexture.TextureId, rowBounds.renderX, rowBounds.renderY, rowBounds.OuterWidth, rowBounds.OuterHeight);
        }
        if (view.DayHeader != null)
        {
            // A line under the day's name
            api.Render.Render2DTexturePremultipliedAlpha(frameTexture.TextureId, Bounds.renderX, Bounds.renderY + scaled(DayHeaderHeight - 4), Bounds.OuterWidth, 1);
        }
        if (stripColor != null)
        {
            var strip = stripColor == Red ? redTexture : stripColor == Green ? greenTexture : greyTexture;
            api.Render.Render2DTexturePremultipliedAlpha(strip.TextureId, rowBounds.renderX, rowBounds.renderY + scaled(2), scaled(StripWidth), rowBounds.OuterHeight - scaled(4));
        }
        if (view.IsMember || view.Branch)
        {
            // Rows under an open stack (and a fork's other ways): shaded, with a line down their left side that joins them to the row they belong to
            api.Render.Render2DTexturePremultipliedAlpha(hoverTexture.TextureId, rowBounds.renderX + scaled(MemberLineX), rowBounds.renderY, rowBounds.OuterWidth - scaled(MemberLineX), rowBounds.OuterHeight);
            api.Render.Render2DTexturePremultipliedAlpha(frameTexture.TextureId, rowBounds.renderX + scaled(MemberLineX), rowBounds.renderY - scaled(3), Math.Max(1, scaled(1)), rowBounds.OuterHeight + scaled(3));
        }

        // Links only highlight (and react) while the mouse really is over the list
        var link = active ? LinkAt(mx, my) : null;
        if (link is { } l)
        {
            double pad = scaled(3);
            api.Render.Render2DTexturePremultipliedAlpha(linkHoverTexture.TextureId, Bounds.renderX + l.X - pad, Bounds.renderY + l.Y, l.W + 2 * pad, l.H);
        }
        bool overMore = active && OverMore(mx, my);
        if (overMore)
        {
            // Highlighted like the other links: just around the text, not a whole slot
            double pad = scaled(3);
            var t = morePiece!.Texture!;
            api.Render.Render2DTexturePremultipliedAlpha(linkHoverTexture.TextureId, Bounds.renderX + morePiece.DrawX - pad, Bounds.renderY + morePiece.DrawY, t.Width + 2 * pad, t.Height);
        }
        MouseOverCursor = link != null || overMore ? "linkselect" : null;
        foreach (var t in texts) DrawText(t);
        if (active && CutTextAt(mx, my) is { } cut) host.ShowCutText(cut);
        DrawText(morePiece);

        foreach (double dx in dividers)
        {
            api.Render.Render2DTexturePremultipliedAlpha(frameTexture.TextureId, Bounds.renderX + scaled(dx), rowBounds.renderY + scaled(8), Math.Max(1, scaled(1)), scaled(UnscaledCellHeight - 16));
        }

        StackView? nowHovered = null;
        float size = (float)scaled(IconSize);
        foreach (var icon in icons)
        {
            var b = icon.Bounds;
            if (b.InnerWidth <= 0) continue;
            if (icon.IsContainer)
            {
                // The container is where things happened, not what moved: a frame without a fill
                double t = Math.Max(1, scaled(1));
                api.Render.Render2DTexturePremultipliedAlpha(frameTexture.TextureId, b.renderX, b.renderY, b.OuterWidth, t);
                api.Render.Render2DTexturePremultipliedAlpha(frameTexture.TextureId, b.renderX, b.renderY + b.OuterHeight - t, b.OuterWidth, t);
                api.Render.Render2DTexturePremultipliedAlpha(frameTexture.TextureId, b.renderX, b.renderY + t, t, b.OuterHeight - 2 * t);
                api.Render.Render2DTexturePremultipliedAlpha(frameTexture.TextureId, b.renderX + b.OuterWidth - t, b.renderY + t, t, b.OuterHeight - 2 * t);
            }
            else
            {
                api.Render.Render2DTexturePremultipliedAlpha(hoverTexture.TextureId, b.renderX, b.renderY, b.OuterWidth, b.OuterHeight);
            }
            if (icon.Stack.Slot != null)
            {
                // Keep oversized item models inside their square (stacking: intersected with the list's own clip)
                api.Render.PushScissor(b, stacking: true);
                api.Render.RenderItemstackToGui(icon.Stack.Slot, b.renderX + size / 2, b.renderY + size / 2, 100, size * 0.55f, ColorUtil.WhiteArgb, deltaTime, showStackSize: false);
                api.Render.PopScissor();
            }
            if (!icon.IsContainer && icon.Sign != 0)
            {
                // Coloured line along the slot's bottom: red out, green in. Drawn after the item, and above its depth
                // (item models reach well past z 100), so the item never covers it
                var line = icon.Sign > 0 ? greenTexture : redTexture;
                api.Render.Render2DTexturePremultipliedAlpha(line.TextureId, b.renderX, b.renderY + b.OuterHeight - scaled(2), b.OuterWidth, scaled(2), 250);
            }
            DrawText(icon.Count, 300);
            if (active && b.PointInside(mx, my)) nowHovered = icon.Stack;
        }
        DrawUnknownMarks();

        // The vanilla item tooltip follows mouse enter/leave slot events
        if (!ReferenceEquals(nowHovered, hovered))
        {
            if (hovered is { Slot: not null, Name: null }) api.Input.TriggerOnMouseLeaveSlot(hovered.Slot);
            // (a picture's item tooltip would name the wrong thing)
            if (nowHovered is { Slot: not null, Name: null }) api.Input.TriggerOnMouseEnterSlot(nowHovered.Slot);
            hovered = nowHovered;
        }
    }

    private LoadedTexture? unknownTexture;

    /// <summary>A "?" in the slot of each item that no longer exists in this world.</summary>
    private void DrawUnknownMarks()
    {
        foreach (var icon in icons)
        {
            if (icon.Stack.Slot != null) continue;
            unknownTexture ??= api.Gui.TextTexture.GenTextTexture("?", CairoFont.WhiteMediumText().WithColor(new[] { 0.7, 0.7, 0.7, 1.0 }));
            var b = icon.Bounds;
            api.Render.Render2DTexturePremultipliedAlpha(unknownTexture.TextureId, b.renderX + (b.OuterWidth - unknownTexture.Width) / 2,
                b.renderY + (b.OuterHeight - unknownTexture.Height) / 2, unknownTexture.Width, unknownTexture.Height);
        }
    }

    public void ClearHover()
    {
        if (hovered is { Slot: not null, Name: null }) api.Input.TriggerOnMouseLeaveSlot(hovered.Slot);
        hovered = null;
        // The host forgot this row too: it is told again on the next frame if the mouse is still on it
        rowHovered = false;
    }

    public void UpdateCellHeight()
    {
        Bounds.fixedHeight = top + UnscaledCellHeight;
        Bounds.CalcWorldBounds();
        rowBounds.CalcWorldBounds();
        foreach (var icon in icons) icon.Bounds.CalcWorldBounds();
    }

    public void OnMouseDownOnElement(MouseEvent args, int elementIndex)
    {
        if (!MouseActive(api.Input.MouseX, api.Input.MouseY)) return;
        host.PressedCell = this;
    }

    public void OnMouseUpOnElement(MouseEvent args, int elementIndex)
    {
        // Mouse-up is broadcast to every element, so ignore releases of presses that something else handled
        // (e.g. picking an entry in a dropdown that was open over this row)
        if (!ReferenceEquals(host.PressedCell, this)) return;
        host.PressedCell = null;
        if (!MouseActive(api.Input.MouseX, api.Input.MouseY)) return;

        int mx = api.Input.MouseX, my = api.Input.MouseY;
        if (LinkAt(mx, my) is { } link)
        {
            api.Gui.PlaySound("menubutton_press");
            link.OnClick();
            args.Handled = true;
            return;
        }

        foreach (var icon in icons)
        {
            if (icon.Bounds.PointInside(mx, my))
            {
                host.OnStackClicked(view, icon.Stack);
                args.Handled = true;
                return;
            }
        }
        // "+N": open the stack window on the first item that didn't fit in the row
        if (OverMore(mx, my))
        {
            host.OnStackClicked(view, firstHidden ?? view.Stacks[0]);
            args.Handled = true;
            return;
        }
        // Anywhere else on a stacked row opens or shuts it
        if (view.Members != null && rowBounds.PointInside(mx, my))
        {
            api.Gui.PlaySound("menubutton_press");
            host.ToggleStack(view);
            args.Handled = true;
        }
    }

    public void OnMouseMoveOnElement(MouseEvent args, int elementIndex)
    {
    }

    public override void Dispose()
    {
        if (rowHovered) host.SetRowHovered(view, false);
        ClearHover();
        foreach (var t in texts) t.Texture?.Dispose();
        foreach (var icon in icons) icon.Count?.Texture?.Dispose();
        morePiece?.Texture?.Dispose();
        unknownTexture?.Dispose();
        hoverTexture?.Dispose();
        linkHoverTexture?.Dispose();
        frameTexture?.Dispose();
        redTexture?.Dispose();
        greenTexture?.Dispose();
        greyTexture?.Dispose();
    }
}

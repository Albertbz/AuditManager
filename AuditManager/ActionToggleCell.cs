using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace AuditManager;

/// <summary>A line of the actions panel: a section header, a notice, or an action with a checkbox.</summary>
public sealed class ActionPanelItem
{
    public string? Code;
    public string Label = "";
    /// <summary>The actions under a section header. Clicking the header toggles them all.</summary>
    public IReadOnlyCollection<string> SectionCodes = Array.Empty<string>();
    /// <summary>The server config setting that is off, so this action isn't being recorded.</summary>
    public string? DisabledBy;
    /// <summary>A warning line at the top of the panel (selected actions that aren't being recorded).</summary>
    public bool IsNotice;
    /// <summary>A section header below another section: it gets a gap above it, so the groups stand apart.</summary>
    public bool SpaceAbove;
    public bool IsHeader => Code == null && !IsNotice;
    public bool IsToggle => Code != null;
}

public interface IActionPanelHost
{
    bool InputBlocked { get; }
    object? PressedCell { get; set; }
    bool IsSelected(string code);
    void Toggle(string code);
    void ToggleSection(IReadOnlyCollection<string> codes);
}

/// <summary>
/// Everything is drawn in the interactive pass (not baked into the dialog's static texture like vanilla switches),
/// so the whole line, checkbox included, moves when the panel scrolls. Clicking anywhere on the line toggles it,
/// and clicking a section header toggles its whole section.
/// </summary>
public sealed class ActionToggleCell : GuiElement, IGuiElementCell
{
    private const double Height = 22;
    private const double BoxSize = 16;
    /// <summary>The gap above a section header that follows another section.</summary>
    private const double HeaderGap = 8;
    private static readonly double[] HeaderColor = { 0.91, 0.70, 0.36, 1.0 };
    private static readonly double[] DisabledColor = { 0.55, 0.55, 0.55, 1.0 };
    private static readonly double[] NoticeColor = { 1.0, 0.72, 0.4, 1.0 };

    private readonly ActionPanelItem item;
    private readonly IActionPanelHost host;
    private readonly GuiElementRichtext text;
    private LoadedTexture boxOff;
    private LoadedTexture boxOn;
    private LoadedTexture hover;
    // A section header's darker band, and the tint behind a selected action
    private LoadedTexture band;
    private LoadedTexture selectedTint;
    private bool composed;

    public bool Visible { get; set; } = true;
    ElementBounds IGuiElementCell.Bounds => Bounds;

    public ActionToggleCell(ICoreClientAPI capi, ElementBounds bounds, ActionPanelItem item, IActionPanelHost host)
        : base(capi, bounds)
    {
        this.item = item;
        this.host = host;
        var font = item.IsHeader ? CairoFont.WhiteSmallText().WithWeight(FontWeight.Bold).WithColor(HeaderColor)
            : item.IsNotice ? CairoFont.WhiteDetailText().WithFontSize(13).WithColor(NoticeColor)
            : item.DisabledBy != null ? CairoFont.WhiteDetailText().WithColor(DisabledColor)
            : CairoFont.WhiteDetailText();
        // A header's text sits on its band, a little in from the band's left edge
        double x = item.IsToggle ? BoxSize + 8 : item.IsHeader ? 4 : 0;
        double textY = item.IsHeader ? TopGap + 1 : 2;
        double textWidth = Math.Max(20, bounds.fixedWidth - x);
        // One line: a longer name would wrap onto the line below. Only a notice has room for more
        string label = item.IsNotice ? item.Label : AuditCellEntry.Fit(item.Label, font, textWidth - 2);
        text = new GuiElementRichtext(capi, new RichTextComponentBase[] { new RichTextComponent(capi, label, font) },
            ElementBounds.Fixed(x, textY, textWidth, Height).WithParent(Bounds));
        boxOff = new LoadedTexture(capi);
        boxOn = new LoadedTexture(capi);
        hover = new LoadedTexture(capi);
        band = new LoadedTexture(capi);
        selectedTint = new LoadedTexture(capi);
    }

    private double TopGap => item.SpaceAbove ? HeaderGap : 0;

    private void Fill(double r, double g, double b, double a, ref LoadedTexture tex)
    {
        var surface = new ImageSurface(Format.Argb32, 2, 2);
        var ctx = genContext(surface);
        ctx.SetSourceRGBA(r, g, b, a);
        ctx.Paint();
        generateTexture(surface, ref tex);
        ctx.Dispose();
        surface.Dispose();
    }

    private void Recompose()
    {
        composed = true;
        text.Compose();
        if (item.IsHeader) Fill(0, 0, 0, 0.22, ref band);
        if (!item.IsNotice) Fill(1, 1, 1, 0.08, ref hover);
        if (!item.IsToggle) return;

        int size = (int)GuiElement.scaled(BoxSize);
        boxOff = DrawBox(size, false, boxOff);
        boxOn = DrawBox(size, true, boxOn);

        // The same blue as the checkbox, faint enough that the text stays easy to read
        Fill(0.35, 0.65, 0.9, 0.14, ref selectedTint);
    }

    private LoadedTexture DrawBox(int size, bool on, LoadedTexture tex)
    {
        var surface = new ImageSurface(Format.Argb32, size, size);
        var ctx = genContext(surface);
        // Same look as vanilla's switch: a dark recessed box, filled when on
        ctx.SetSourceRGBA(0, 0, 0, 0.35);
        GuiElement.RoundRectangle(ctx, 0, 0, size, size, 2);
        ctx.Fill();
        ctx.SetSourceRGBA(0, 0, 0, 0.6);
        ctx.LineWidth = 1.5;
        GuiElement.RoundRectangle(ctx, 0.75, 0.75, size - 1.5, size - 1.5, 2);
        ctx.Stroke();
        if (on)
        {
            double pad = size * 0.2;
            // Grey when the action isn't being recorded: it still filters, but there is nothing new to find
            if (item.DisabledBy != null) ctx.SetSourceRGBA(0.5, 0.5, 0.5, 1);
            else ctx.SetSourceRGBA(0.35, 0.65, 0.9, 1);
            GuiElement.RoundRectangle(ctx, pad, pad, size - 2 * pad, size - 2 * pad, 1.5);
            ctx.Fill();
        }
        generateTexture(surface, ref tex);
        ctx.Dispose();
        surface.Dispose();
        return tex;
    }

    private bool MouseActive(int mx, int my) =>
        !host.InputBlocked && (InsideClipBounds == null || InsideClipBounds.PointInside(mx, my));

    /// <summary>Whether a click here does something: a notice doesn't react, nor does the gap above a section header.</summary>
    private bool Hit(int mx, int my) =>
        !item.IsNotice && MouseActive(mx, my) && Bounds.PointInside(mx, my) && my >= Bounds.absY + GuiElement.scaled(TopGap);

    public void OnRenderInteractiveElements(ICoreClientAPI api, float deltaTime)
    {
        if (!composed) Recompose();
        int mx = api.Input.MouseX, my = api.Input.MouseY;
        bool hovered = Hit(mx, my);
        MouseOverCursor = hovered ? "linkselect" : null;

        double gap = GuiElement.scaled(TopGap);
        if (item.IsHeader)
        {
            api.Render.Render2DTexturePremultipliedAlpha(band.TextureId, Bounds.renderX, Bounds.renderY + gap, Bounds.OuterWidth, Bounds.OuterHeight - gap);
        }
        if (item.IsToggle && host.IsSelected(item.Code!))
        {
            api.Render.Render2DTexturePremultipliedAlpha(selectedTint.TextureId, Bounds.renderX, Bounds.renderY, Bounds.OuterWidth, Bounds.OuterHeight);
        }
        if (hovered)
        {
            api.Render.Render2DTexturePremultipliedAlpha(hover.TextureId, Bounds.renderX, Bounds.renderY + gap, Bounds.OuterWidth, Bounds.OuterHeight - gap);
        }
        if (item.IsToggle)
        {
            var box = host.IsSelected(item.Code!) ? boxOn : boxOff;
            double y = Bounds.renderY + (Bounds.OuterHeight - box.Height) / 2;
            api.Render.Render2DTexturePremultipliedAlpha(box.TextureId, Bounds.renderX + GuiElement.scaled(2), y, box.Width, box.Height);
        }
        text.RenderInteractiveElements(deltaTime);
    }

    public void UpdateCellHeight()
    {
        Bounds.CalcWorldBounds();
        text.BeforeCalcBounds();
        // A notice wraps to as many lines as it needs
        Bounds.fixedHeight = item.IsNotice ? Math.Max(Height, text.Bounds.fixedHeight + 6) : Height + TopGap;
    }

    public void OnMouseDownOnElement(MouseEvent args, int elementIndex)
    {
        if (!Hit(api.Input.MouseX, api.Input.MouseY)) return;
        host.PressedCell = this;
    }

    public void OnMouseUpOnElement(MouseEvent args, int elementIndex)
    {
        if (!ReferenceEquals(host.PressedCell, this)) return;
        host.PressedCell = null;
        if (!Hit(api.Input.MouseX, api.Input.MouseY)) return;
        api.Gui.PlaySound("toggleswitch");
        if (item.IsHeader) host.ToggleSection(item.SectionCodes);
        else host.Toggle(item.Code!);
        args.Handled = true;
    }

    public void OnMouseMoveOnElement(MouseEvent args, int elementIndex)
    {
    }

    public override void Dispose()
    {
        text.Dispose();
        boxOff.Dispose();
        boxOn.Dispose();
        hover.Dispose();
        band.Dispose();
        selectedTint.Dispose();
    }
}

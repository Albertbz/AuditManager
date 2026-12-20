using System;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// A slim row at the very top or bottom of the list saying that more entries are there to load: newer ones above (after
/// older pages pushed them out of the list) or older ones below. Drawn like a day header (a dark band between thin
/// lines, muted text) so it reads as part of the list. It says so while its side loads; a click loads the next page.
/// The top one carries the day header of the rows under it (see AssignDayHeaders), so the header comes first and the
/// row isn't hidden above it, behind the day header kept at the top of the list.
/// </summary>
public sealed class AuditEdgeCell : GuiElement, IAuditRowCell
{
    // About a row's height: a page loads only once the list's very end is in view, so the row has to be tall enough to
    // be seen while scrolling towards it
    public const double Height = 46;

    private readonly AuditEntryView view;
    private readonly IAuditCellHost host;
    private readonly Func<string> label;
    private readonly Action onClick;
    private readonly CairoFont font = AuditCellEntry.DayFont().WithFontSize(13).WithWeight(FontWeight.Normal);
    private readonly CairoFont hoverFont = AuditCellEntry.DayFont().WithFontSize(13).WithWeight(FontWeight.Normal).WithColor(new[] { 0.62, 0.8, 1.0, 1.0 });
    private LoadedTexture band, bandHover, line, text, dayText;
    /// <summary>The height of the day header above the band, 0 when none.</summary>
    private readonly double top;
    private readonly ElementBounds bandBounds;
    private string? textFor;
    private bool textHover;
    private bool composed;
    private bool pressed;

    public bool Visible { get; set; } = true;
    public AuditEntryView View => view;
    ElementBounds IGuiElementCell.Bounds => Bounds;

    public AuditEdgeCell(ICoreClientAPI capi, ElementBounds bounds, AuditEntryView view, IAuditCellHost host, Func<string> label, Action onClick)
        : base(capi, bounds)
    {
        this.view = view;
        this.host = host;
        this.label = label;
        this.onClick = onClick;
        band = new LoadedTexture(capi);
        bandHover = new LoadedTexture(capi);
        line = new LoadedTexture(capi);
        text = new LoadedTexture(capi);
        dayText = new LoadedTexture(capi);
        top = view.DayHeader != null ? AuditCellEntry.DayHeaderHeight : 0;
        bandBounds = ElementBounds.Fixed(0, top, bounds.fixedWidth, Height).WithParent(Bounds);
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

    private bool MouseOver(int mx, int my) =>
        !host.InputBlocked && (InsideClipBounds == null || InsideClipBounds.PointInside(mx, my)) && !host.CoversPoint(mx, my)
        && bandBounds.PointInside(mx, my);

    public void OnRenderInteractiveElements(ICoreClientAPI api, float deltaTime)
    {
        if (!composed)
        {
            composed = true;
            Solid(ref band, 0, 0, 0, 0.22);
            Solid(ref bandHover, 1, 1, 1, 0.08);
            Solid(ref line, 1, 1, 1, 0.3);
            if (view.DayHeader != null) api.Gui.TextTexture.GenOrUpdateTextTexture(view.DayHeader, AuditCellEntry.DayFont(), ref dayText);
        }
        bool hover = MouseOver(api.Input.MouseX, api.Input.MouseY);
        MouseOverCursor = hover ? "linkselect" : null;
        string now = label();
        if (now != textFor || hover != textHover)
        {
            textFor = now;
            textHover = hover;
            api.Gui.TextTexture.GenOrUpdateTextTexture(now, hover ? hoverFont : font, ref text);
        }

        if (view.DayHeader != null)
        {
            // The day's header, as an entry row draws it
            api.Render.Render2DTexturePremultipliedAlpha(dayText.TextureId, Bounds.renderX + scaled(AuditCellEntry.DayTextX), Bounds.renderY + scaled(AuditCellEntry.DayTextY), dayText.Width, dayText.Height);
            api.Render.Render2DTexturePremultipliedAlpha(line.TextureId, Bounds.renderX, Bounds.renderY + scaled(AuditCellEntry.DayHeaderHeight - 4), Bounds.OuterWidth, 1);
        }
        double x = bandBounds.renderX, y = bandBounds.renderY, w = bandBounds.OuterWidth, h = bandBounds.OuterHeight;
        api.Render.Render2DTexturePremultipliedAlpha(band.TextureId, x, y, w, h);
        if (hover) api.Render.Render2DTexturePremultipliedAlpha(bandHover.TextureId, x, y, w, h);
        api.Render.Render2DTexturePremultipliedAlpha(line.TextureId, x, y, w, 1);
        api.Render.Render2DTexturePremultipliedAlpha(line.TextureId, x, y + h - 1, w, 1);
        api.Render.Render2DTexturePremultipliedAlpha(text.TextureId, x + (w - text.Width) / 2, y + (h - text.Height) / 2, text.Width, text.Height);
    }

    public void UpdateCellHeight()
    {
        Bounds.fixedHeight = top + Height;
        Bounds.CalcWorldBounds();
        bandBounds.CalcWorldBounds();
    }

    public void OnMouseDownOnElement(MouseEvent args, int elementIndex)
    {
        pressed = MouseOver(api.Input.MouseX, api.Input.MouseY);
    }

    public void OnMouseUpOnElement(MouseEvent args, int elementIndex)
    {
        // Mouse-up is broadcast to every cell: only a press that started here counts
        if (!pressed) return;
        pressed = false;
        if (!MouseOver(api.Input.MouseX, api.Input.MouseY)) return;
        api.Gui.PlaySound("menubutton_press");
        onClick();
        args.Handled = true;
    }

    public void OnMouseMoveOnElement(MouseEvent args, int elementIndex)
    {
    }

    public override void Dispose()
    {
        base.Dispose();
        band.Dispose();
        bandHover.Dispose();
        line.Dispose();
        text.Dispose();
        dayText.Dispose();
    }
}

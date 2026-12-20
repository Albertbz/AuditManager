using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// The day header of the row at the top of the list, kept there while scrolling so it's always clear which day the
/// rows are from. The next day's header pushes it up and out as it arrives. It isn't drawn while the top row's own
/// header is in view, since that one says the same.
/// </summary>
public sealed class StickyDayHeader : GuiElement
{
    private readonly Func<IEnumerable<IGuiElementCell>> cells;
    private readonly Func<ElementBounds?> clip;
    private readonly CairoFont font = AuditCellEntry.DayFont();
    private LoadedTexture background, line, text;
    private string? textFor;
    private bool composed;
    /// <summary>Where it was last drawn (render coordinates), empty when not drawn.</summary>
    private double coverX, coverY, coverW, coverH;

    public StickyDayHeader(ICoreClientAPI capi, ElementBounds bounds, Func<IEnumerable<IGuiElementCell>> cells, Func<ElementBounds?> clip)
        : base(capi, bounds)
    {
        this.cells = cells;
        this.clip = clip;
        background = new LoadedTexture(capi);
        line = new LoadedTexture(capi);
        text = new LoadedTexture(capi);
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

    /// <summary>True when the point is on the header, so the rows under it don't react.</summary>
    public bool Covers(int x, int y) => coverH > 0 && x >= coverX && x <= coverX + coverW && y >= coverY && y <= coverY + coverH;

    public override void RenderInteractiveElements(float deltaTime)
    {
        coverH = 0;
        if (clip() is not { } c) return;
        if (!composed)
        {
            composed = true;
            // Dark and nearly opaque, so the rows scrolling under it don't show through
            Solid(ref background, 0.13, 0.1, 0.08, 0.96);
            Solid(ref line, 1, 1, 1, 0.3);
        }

        double clipTop = c.renderY;
        double height = scaled(AuditCellEntry.DayHeaderHeight);
        IAuditRowCell? first = null, next = null;
        foreach (var cell in cells())
        {
            if (cell is not IAuditRowCell row) continue;
            var b = row.Bounds;
            if (first == null)
            {
                if (b.renderY + b.OuterHeight <= clipTop) continue;
                first = row;
                continue;
            }
            // Only the next day's header right under this one matters
            if (b.renderY > clipTop + height) break;
            if (row.View.DayHeader != null) { next = row; break; }
        }
        if (first == null) return;
        // The top row's own header is fully in view: nothing to add
        if (first.View.DayHeader != null && first.Bounds.renderY >= clipTop - 0.5) return;

        // The next day's header pushes this one up
        double y = clipTop;
        if (next != null && next.Bounds.renderY < clipTop + height) y = next.Bounds.renderY - height;

        if (textFor != first.View.DayLabel)
        {
            textFor = first.View.DayLabel;
            api.Gui.TextTexture.GenOrUpdateTextTexture(textFor, font, ref text);
        }

        // Inside the list only: pushed up, it slides out under the list's top edge
        api.Render.PushScissor(c, stacking: true);
        double x = first.Bounds.renderX;
        double w = first.Bounds.OuterWidth;
        // Above the rows' items (100) and their counts (300)
        const float z = 600;
        // The background ends at the line under the day's name, where a row's own header has its line
        double lineY = y + height - scaled(4);
        api.Render.Render2DTexturePremultipliedAlpha(background.TextureId, x, y, w, lineY - y, z);
        api.Render.Render2DTexturePremultipliedAlpha(line.TextureId, x, lineY, w, 1, z + 1);
        api.Render.Render2DTexturePremultipliedAlpha(text.TextureId, x + scaled(AuditCellEntry.DayTextX), y + scaled(AuditCellEntry.DayTextY), text.Width, text.Height, z + 2);
        api.Render.PopScissor();

        coverX = x;
        coverY = Math.Max(y, clipTop);
        coverW = w;
        coverH = Math.Max(0, lineY + 1 - coverY);
    }

    public override void Dispose()
    {
        base.Dispose();
        background.Dispose();
        line.Dispose();
        text.Dispose();
    }
}

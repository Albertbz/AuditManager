using System;
using Cairo;
using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// A one-line label turned on its side, centred across its bounds and starting at their top. It names a shut side
/// panel in its narrow strip, and clicking it does the same as the strip's button.
/// </summary>
public sealed class GuiElementVerticalLabel : GuiElement
{
    private readonly string text;
    private readonly CairoFont font;
    private readonly Action onClick;
    private readonly bool readsUpwards;

    /// <param name="readsUpwards">
    /// True reads from bottom to top with the letters' tops to the left, for a strip on the left edge; false reads from top
    /// to bottom with the tops to the right, for one on the right edge. Either way the tops face out of the dialog.
    /// </param>
    public GuiElementVerticalLabel(ICoreClientAPI capi, string text, CairoFont font, bool readsUpwards, Action onClick, ElementBounds bounds)
        : base(capi, bounds)
    {
        this.text = text;
        this.font = font;
        this.readsUpwards = readsUpwards;
        this.onClick = onClick;
    }

    public override void ComposeElements(Context ctx, ImageSurface surface)
    {
        Bounds.CalcWorldBounds();
        ctx.Save();
        font.SetupContext(ctx);
        TextExtents extents = font.GetTextExtents(text);
        double centreX = Bounds.drawX + Bounds.OuterWidth / 2;
        if (readsUpwards)
        {
            // Turned a quarter anticlockwise, x runs up the strip and the glyphs' tops face left. The text starts lower
            // down, so that it ends at the top of the bounds
            ctx.Translate(centreX, Bounds.drawY + extents.XAdvance);
            ctx.Rotate(-Math.PI / 2);
        }
        else
        {
            // Turned a quarter clockwise, x runs down the strip and the glyphs' tops face right
            ctx.Translate(centreX, Bounds.drawY);
            ctx.Rotate(Math.PI / 2);
        }
        // Centre the glyphs across the strip: their extent along y runs from YBearing to YBearing + Height
        ctx.MoveTo(0, -extents.YBearing - extents.Height / 2);
        ctx.ShowText(text);
        ctx.Restore();
    }

    public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
    {
        base.OnMouseDownOnElement(api, args);
        onClick?.Invoke();
        api.Gui.PlaySound("toggleswitch");
    }
}

public static class AuditVerticalLabelExtensions
{
    /// <summary>Adds a <see cref="GuiElementVerticalLabel"/>.</summary>
    public static GuiComposer AddVerticalLabel(this GuiComposer composer, string text, CairoFont font, bool readsUpwards, Action onClick, ElementBounds bounds, string? key = null)
    {
        if (!composer.Composed)
        {
            composer.AddInteractiveElement(new GuiElementVerticalLabel(composer.Api, text, font, readsUpwards, onClick, bounds), key);
        }
        return composer;
    }
}

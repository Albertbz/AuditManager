using System;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// What a button shows, drawn on top of a text button that has no text: an optional label on the left and an
/// optional cross, both centred on the button's middle line. Vanilla places a button's text from the font's metrics,
/// which leaves a lone "×" visibly off centre; a cross drawn as two lines sits exactly in the middle. Added after its
/// button, so it renders over it; it takes no mouse input, so clicks still reach the button.
/// </summary>
public sealed class GuiElementButtonLabel : GuiElement
{
    private readonly string? text;
    private readonly CairoFont font;
    private readonly bool cross;
    private LoadedTexture texture;

    /// <summary>Gap between the button's left edge and the label.</summary>
    public const double TextPadding = 8;
    /// <summary>Room the cross takes at the right of a labelled button.</summary>
    public const double CrossSpace = 22;
    private const double CrossSize = 8;

    public GuiElementButtonLabel(ICoreClientAPI capi, ElementBounds bounds, string? text, CairoFont font, bool cross)
        : base(capi, bounds)
    {
        this.text = text;
        this.font = font;
        this.cross = cross;
        texture = new LoadedTexture(capi);
    }

    /// <summary>The unscaled width a button needs for this label and a cross.</summary>
    public static double WidthFor(string label, CairoFont font)
    {
        double textWidth = font.GetTextExtents(label).XAdvance / RuntimeEnv.GUIScale;
        return Math.Ceiling(TextPadding + textWidth + CrossSpace);
    }

    public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
    {
        Bounds.CalcWorldBounds();
        int w = Math.Max(1, (int)Bounds.OuterWidth), h = Math.Max(1, (int)Bounds.OuterHeight);
        var surface = new ImageSurface(Format.Argb32, w, h);
        var ctx = genContext(surface);
        font.SetupContext(ctx);

        if (!string.IsNullOrEmpty(text))
        {
            // Baseline so the font's ascent and descent are centred on the middle line
            var fe = font.GetFontExtents();
            double baseline = h / 2.0 + (fe.Ascent - fe.Descent) / 2.0;
            ctx.MoveTo(scaled(TextPadding), baseline);
            ctx.ShowText(text);
        }

        if (cross)
        {
            double s = scaled(CrossSize) / 2;
            double cx = string.IsNullOrEmpty(text) ? w / 2.0 : w - scaled(CrossSpace) / 2;
            double cy = h / 2.0;
            ctx.SetSourceRGBA(font.Color);
            ctx.LineWidth = scaled(2);
            ctx.LineCap = LineCap.Round;
            ctx.MoveTo(cx - s, cy - s);
            ctx.LineTo(cx + s, cy + s);
            ctx.MoveTo(cx + s, cy - s);
            ctx.LineTo(cx - s, cy + s);
            ctx.Stroke();
        }

        generateTexture(surface, ref texture);
        ctx.Dispose();
        surface.Dispose();
    }

    public override void RenderInteractiveElements(float deltaTime)
    {
        api.Render.Render2DTexturePremultipliedAlpha(texture.TextureId, Bounds);
    }

    public override void Dispose()
    {
        texture?.Dispose();
        base.Dispose();
    }
}

public static class AuditButtonLabelExtensions
{
    /// <summary>A small button showing a centred cross, e.g. to clear a filter.</summary>
    public static GuiComposer AddCrossButton(this GuiComposer composer, ActionConsumable onClick, ElementBounds bounds, string key)
    {
        if (composer.Composed) return composer;
        composer.AddSmallButton("", onClick, bounds, EnumButtonStyle.Small, key);
        composer.AddInteractiveElement(new GuiElementButtonLabel(composer.Api, bounds.FlatCopy(), null, CairoFont.WhiteSmallText(), true), key + "-label");
        return composer;
    }

    /// <summary>A small button with a label and a cross on its right, for something that a click removes.</summary>
    public static GuiComposer AddRemoveChip(this GuiComposer composer, string label, CairoFont font, ActionConsumable onClick, ElementBounds bounds, string key)
    {
        if (composer.Composed) return composer;
        composer.AddSmallButton("", onClick, bounds, EnumButtonStyle.Small, key);
        composer.AddInteractiveElement(new GuiElementButtonLabel(composer.Api, bounds.FlatCopy(), label, font, true), key + "-label");
        return composer;
    }
}

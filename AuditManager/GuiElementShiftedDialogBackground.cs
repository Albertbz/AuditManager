using Cairo;
using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// Vanilla's shaded dialog background with its soil texture shifted sideways. Vanilla tiles the texture from the dialog's
/// top-left corner, so when the dialog grows to the left (the Actions panel opening) the whole texture slides along under
/// the parts that stay put on screen. Shifting it right by as much as the dialog grew keeps it still.
/// </summary>
public sealed class GuiElementShiftedDialogBackground : GuiElementDialogBackground
{
    /// <summary>How far right the texture is moved, in unscaled pixels.</summary>
    private readonly double patternShift;

    public GuiElementShiftedDialogBackground(ICoreClientAPI capi, ElementBounds bounds, double patternShift, bool withTitleBar, double strokeWidth, float alpha)
        : base(capi, bounds, withTitleBar, strokeWidth, alpha)
    {
        this.patternShift = patternShift;
    }

    public override void ComposeElements(Context ctx, ImageSurface surface)
    {
        if (patternShift == 0)
        {
            base.ComposeElements(ctx, surface);
            return;
        }
        // The cached pattern vanilla fills with (same texture, alpha and scale, so the same cache entry). Every dialog
        // shares it, so it only carries the shift while this background draws
        SurfacePattern pattern = getPattern(api, dirtTextureName, doCache: true, 64, 0.125f);
        Matrix original = pattern.Matrix;
        Matrix shifted = pattern.Matrix;
        // The matrix takes the dialog's coordinates to the texture's. Translating first by minus the shift starts the tiles that far right
        shifted.Translate(-scaled(patternShift), 0);
        pattern.Matrix = shifted;
        try
        {
            base.ComposeElements(ctx, surface);
        }
        finally
        {
            pattern.Matrix = original;
        }
    }
}

public static class AuditShiftedDialogBackgroundExtensions
{
    /// <summary>Like AddShadedDialogBG, with the background texture moved <paramref name="patternShift"/> (unscaled) to the right.</summary>
    public static GuiComposer AddShiftedDialogBG(this GuiComposer composer, ElementBounds bounds, double patternShift, bool withTitleBar = true, double strokeWidth = 5.0, float alpha = 0.75f)
    {
        if (!composer.Composed)
        {
            composer.AddStaticElement(new GuiElementShiftedDialogBackground(composer.Api, bounds, patternShift, withTitleBar, strokeWidth, alpha));
        }
        return composer;
    }
}

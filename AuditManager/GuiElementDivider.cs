using Cairo;
using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// A faint horizontal line that separates groups inside a panel: a dark line with a lighter one under it, so it looks
/// pressed into the panel like the inset frames. Drawn into the dialog's static texture.
/// </summary>
public sealed class GuiElementDivider : GuiElement
{
    public GuiElementDivider(ICoreClientAPI capi, ElementBounds bounds) : base(capi, bounds)
    {
    }

    public override void ComposeElements(Context ctx, ImageSurface surface)
    {
        Bounds.CalcWorldBounds();
        double x = Bounds.drawX, y = Bounds.drawY, w = Bounds.InnerWidth;
        double line = scaled(1);
        ctx.SetSourceRGBA(0, 0, 0, 0.35);
        ctx.Rectangle(x, y, w, line);
        ctx.Fill();
        ctx.SetSourceRGBA(1, 1, 1, 0.06);
        ctx.Rectangle(x, y + line, w, line);
        ctx.Fill();
    }
}

public static class AuditDividerExtensions
{
    /// <summary>A divider along the top of these bounds, as wide as they are.</summary>
    public static GuiComposer AddDivider(this GuiComposer composer, ElementBounds bounds)
    {
        if (!composer.Composed) composer.AddStaticElement(new GuiElementDivider(composer.Api, bounds));
        return composer;
    }
}

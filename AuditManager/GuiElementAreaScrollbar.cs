using System;
using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// A vertical scrollbar that only takes the mouse wheel while the cursor is over the area it scrolls (or over the
/// bar itself). Vanilla's scrollbar takes every wheel event in its dialog, so with two scrollbars the first one
/// added would always scroll.
/// </summary>
public sealed class GuiElementAreaScrollbar : GuiElementScrollbar
{
    private readonly ElementBounds area;

    public GuiElementAreaScrollbar(ICoreClientAPI capi, Action<float> onNewScrollbarValue, ElementBounds bounds, ElementBounds area)
        : base(capi, onNewScrollbarValue, bounds)
    {
        this.area = area;
    }

    public override void OnMouseWheel(ICoreClientAPI api, MouseWheelEventArgs args)
    {
        int mx = api.Input.MouseX, my = api.Input.MouseY;
        if (!area.PointInside(mx, my) && !Bounds.PointInside(mx, my)) return;
        base.OnMouseWheel(api, args);
    }
}

public static class AuditGuiComposerExtensions
{
    /// <summary>Like AddVerticalScrollbar, but the wheel only scrolls while the mouse is over <paramref name="area"/>.</summary>
    public static GuiComposer AddAreaScrollbar(this GuiComposer composer, Action<float> onNewScrollbarValue, ElementBounds bounds, ElementBounds area, string key)
    {
        if (!composer.Composed)
        {
            composer.AddInteractiveElement(new GuiElementAreaScrollbar(composer.Api, onNewScrollbarValue, bounds, area), key);
        }
        return composer;
    }
}

using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// The small menu a row's coordinates open, at the mouse: teleport there, or make them the browser's location filter.
/// Picking either closes it, as does Escape, its close button or a click elsewhere in the browser.
/// </summary>
public sealed class GuiDialogAuditPositionMenu : GuiDialogGeneric
{
    private const double ButtonWidth = 180;
    private const double ButtonHeight = 26;

    private Action? onTeleport;
    private Action? onSetLocation;
    private List<(string Label, Action Action)> extra = new();

    public override string? ToggleKeyCombinationCode => null;
    public override bool PrefersUngrabbedMouse => true;
    // Hidden while the peek key is held, and the mouse goes past it (see AuditPeek)
    public override bool ShouldReceiveMouseEvents() => base.ShouldReceiveMouseEvents() && !AuditPeek.IsActive(capi);

    public override void OnRenderGUI(float deltaTime)
    {
        if (AuditPeek.IsActive(capi)) return;
        AuditOpacity.Draw(() => base.OnRenderGUI(deltaTime));
    }

    // Over the browser and its Settings dialog
    public override double DrawOrder => 0.23;

    public GuiDialogAuditPositionMenu(ICoreClientAPI capi) : base("", capi)
    {
    }

    /// <summary>Opens the menu for these coordinates (as the row shows them) at the mouse, with any extra buttons under the two.</summary>
    public void Show(string position, Action teleport, Action setLocation, List<(string Label, Action Action)>? more = null)
    {
        onTeleport = teleport;
        onSetLocation = setLocation;
        extra = more ?? new();
        Compose(position);
        if (!IsOpened()) TryOpen();
    }

    /// <summary>Whether a screen point is on the menu.</summary>
    public bool IsInside(int x, int y) => IsOpened() && SingleComposer?.Bounds.PointInside(x, y) == true;

    private void Compose(string position)
    {
        double pad = GuiStyle.ElementToDialogPadding;
        double width = ButtonWidth + 2 * pad;
        int buttons = 2 + extra.Count;
        double height = GuiStyle.TitleBarHeight + 5 + buttons * ButtonHeight + (buttons - 1) * 6 + 2 * pad;
        // Just below and right of the mouse, kept on the screen
        double scale = RuntimeEnv.GUIScale;
        double x = Math.Clamp(capi.Input.MouseX / scale + 4, 0, Math.Max(0, capi.Render.FrameWidth / scale - width));
        double y = Math.Clamp(capi.Input.MouseY / scale + 4, 0, Math.Max(0, capi.Render.FrameHeight / scale - height));

        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.LeftTop).WithFixedAlignmentOffset(x, y);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(pad);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        double top = GuiStyle.TitleBarHeight + 5;
        var teleportBounds = ElementBounds.Fixed(0, top, ButtonWidth, ButtonHeight);
        var locationBounds = ElementBounds.Fixed(0, top + ButtonHeight + 6, ButtonWidth, ButtonHeight);

        SingleComposer?.Dispose();
        var composer = capi.Gui.CreateCompo("auditmanager-positionmenu", dialogBounds)
            .AddShadedDialogBG(bgBounds)
            .AddDialogTitleBar(position, () => TryClose())
            .BeginChildElements(bgBounds)
                .AddSmallButton(Lang.Get("auditmanager:button-teleport"), () => Pick(onTeleport), teleportBounds, EnumButtonStyle.Normal, "teleport")
                .AddSmallButton(Lang.Get("auditmanager:button-setlocation"), () => Pick(onSetLocation), locationBounds, EnumButtonStyle.Normal, "setlocation");
        for (int i = 0; i < extra.Count; i++)
        {
            var action = extra[i].Action;
            var bounds = ElementBounds.Fixed(0, top + (i + 2) * (ButtonHeight + 6), ButtonWidth, ButtonHeight);
            composer.AddSmallButton(extra[i].Label, () => Pick(action), bounds, EnumButtonStyle.Normal, "extra" + i);
        }
        SingleComposer = composer.EndChildElements().Compose(focusFirstElement: false);
    }

    private bool Pick(Action? action)
    {
        TryClose();
        action?.Invoke();
        return true;
    }
}

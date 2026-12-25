using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// The small menu a row's coordinates or player open, at the mouse: what can be done with them, one button each.
/// Picking one closes it, as does Escape, its close button or a click elsewhere in the browser.
/// </summary>
public sealed class GuiDialogAuditRowMenu : GuiDialogGeneric
{
    private const double ButtonWidth = 180;
    private const double ButtonHeight = 26;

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

    public GuiDialogAuditRowMenu(ICoreClientAPI capi) : base("", capi)
    {
    }

    /// <summary>Opens the menu at the mouse, named for what was clicked (as the row shows it).</summary>
    public void Show(string title, List<(string Label, Action Action)> buttons)
    {
        Compose(title, buttons);
        if (!IsOpened()) TryOpen();
    }

    /// <summary>Whether a screen point is on the menu.</summary>
    public bool IsInside(int x, int y) => IsOpened() && SingleComposer?.Bounds.PointInside(x, y) == true;

    private void Compose(string title, List<(string Label, Action Action)> buttons)
    {
        double pad = GuiStyle.ElementToDialogPadding;
        double width = ButtonWidth + 2 * pad;
        double height = GuiStyle.TitleBarHeight + 5 + buttons.Count * ButtonHeight + (buttons.Count - 1) * 6 + 2 * pad;
        // Just below and right of the mouse, kept on the screen
        double scale = RuntimeEnv.GUIScale;
        double x = Math.Clamp(capi.Input.MouseX / scale + 4, 0, Math.Max(0, capi.Render.FrameWidth / scale - width));
        double y = Math.Clamp(capi.Input.MouseY / scale + 4, 0, Math.Max(0, capi.Render.FrameHeight / scale - height));

        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.LeftTop).WithFixedAlignmentOffset(x, y);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(pad);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        double top = GuiStyle.TitleBarHeight + 5;

        SingleComposer?.Dispose();
        var composer = capi.Gui.CreateCompo("auditmanager-rowmenu", dialogBounds)
            .AddShadedDialogBG(bgBounds)
            .AddDialogTitleBar(title, () => TryClose())
            .BeginChildElements(bgBounds);
        for (int i = 0; i < buttons.Count; i++)
        {
            var (label, action) = buttons[i];
            var bounds = ElementBounds.Fixed(0, top + i * (ButtonHeight + 6), ButtonWidth, ButtonHeight);
            composer.AddSmallButton(label, () => Pick(action), bounds, EnumButtonStyle.Normal, "button" + i);
        }
        SingleComposer = composer.EndChildElements().Compose(focusFirstElement: false);
    }

    private bool Pick(Action action)
    {
        TryClose();
        action();
        return true;
    }
}

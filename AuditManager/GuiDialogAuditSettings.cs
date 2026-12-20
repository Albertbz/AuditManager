using System;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// The browser's settings, opened from its Settings button. Each one applies as soon as it is changed.
/// </summary>
public sealed class GuiDialogAuditSettings : GuiDialogGeneric
{
    private const double ContentWidth = 420;
    private const double Indent = 40;

    private readonly AuditClientSettings settings;
    /// <summary>Runs when the coordinates change, so the browser rewrites the positions it shows.</summary>
    private readonly Action onCoordinatesChanged;

    // The radius slider starts at 1 block: "anywhere" and "this block" aren't radii
    private static readonly int MinRadiusIndex = Array.IndexOf(GuiDialogAuditBrowser.RadiusPresets, 1);
    private static readonly int MaxRadiusIndex = GuiDialogAuditBrowser.RadiusPresets.Length - 1;

    public override string? ToggleKeyCombinationCode => null;
    public override bool PrefersUngrabbedMouse => true;
    // Hidden while the peek key is held, and the mouse goes past it (see AuditPeek)
    public override bool ShouldReceiveMouseEvents() => base.ShouldReceiveMouseEvents() && !AuditPeek.IsActive(capi);

    public override double DrawOrder => 0.22;

    public override void OnRenderGUI(float deltaTime)
    {
        if (AuditPeek.IsActive(capi)) return;
        AuditOpacity.Draw(() => base.OnRenderGUI(deltaTime));
    }

    public GuiDialogAuditSettings(ICoreClientAPI capi, AuditClientSettings settings, Action onCoordinatesChanged)
        : base(Lang.Get("auditmanager:settings-title"), capi)
    {
        this.settings = settings;
        this.onCoordinatesChanged = onCoordinatesChanged;
    }

    /// <summary>Opens the dialog with the current values, or brings it up to date if it is already open.</summary>
    public void Show()
    {
        Compose();
        if (!IsOpened()) TryOpen();
    }

    private void Compose()
    {
        var font = CairoFont.WhiteSmallText();
        var hint = CairoFont.WhiteDetailText().WithFontSize(12);
        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        double y = GuiStyle.TitleBarHeight + 5;

        // Each setting: a switch or slider, then its name and a hint under it
        var coordsSwitch = ElementBounds.Fixed(0, y, 30, 30);
        var coordsLabel = ElementBounds.Fixed(Indent, y + 5, ContentWidth - Indent, 24);
        var coordsHint = ElementBounds.Fixed(Indent, y + 32, ContentWidth - Indent, 36);
        y += 80;

        var radiusLabel = ElementBounds.Fixed(0, y, ContentWidth, 20);
        var radiusSlider = ElementBounds.Fixed(0, y + 26, ContentWidth - 110, 20);
        var radiusValue = ElementBounds.Fixed(ContentWidth - 100, y + 24, 100, 24);
        y += 66;

        var clearSwitch = ElementBounds.Fixed(0, y, 30, 30);
        var clearLabel = ElementBounds.Fixed(Indent, y + 5, ContentWidth - Indent, 24);
        var clearHint = ElementBounds.Fixed(Indent, y + 32, ContentWidth - Indent, 36);
        y += 80;

        var opacityLabel = ElementBounds.Fixed(0, y, ContentWidth, 20);
        var opacitySlider = ElementBounds.Fixed(0, y + 26, ContentWidth - 110, 20);
        var opacityValue = ElementBounds.Fixed(ContentWidth - 100, y + 24, 100, 24);
        var opacityHint = ElementBounds.Fixed(0, y + 52, ContentWidth, 36);
        y += 96;

        var fadeSwitch = ElementBounds.Fixed(0, y, 30, 30);
        var fadeLabel = ElementBounds.Fixed(Indent, y + 5, ContentWidth - Indent, 24);
        var fadeHint = ElementBounds.Fixed(Indent, y + 32, ContentWidth - Indent, 36);
        y += 80;

        var stackSwitch = ElementBounds.Fixed(0, y, 30, 30);
        var stackLabel = ElementBounds.Fixed(Indent, y + 5, ContentWidth - Indent, 24);
        var stackHint = ElementBounds.Fixed(Indent, y + 32, ContentWidth - Indent, 52);
        y += 96;

        var okBounds = ElementBounds.Fixed(ContentWidth - 120, y, 120, 26);

        SingleComposer?.Dispose();
        SingleComposer = capi.Gui.CreateCompo("auditmanager-settings", dialogBounds)
            .AddShadedDialogBG(bgBounds)
            .AddDialogTitleBar(DialogTitle, () => TryClose())
            .BeginChildElements(bgBounds)
                .AddSwitch(OnCoordsSwitch, coordsSwitch, "coords")
                .AddStaticText(Lang.Get("auditmanager:coords-absolute"), font, coordsLabel)
                .AddStaticText(Lang.Get("auditmanager:coords-hint"), hint, coordsHint)
                .AddStaticText(Lang.Get("auditmanager:settings-radius"), font, radiusLabel)
                .AddSlider(OnRadiusSlider, radiusSlider, "radius")
                .AddDynamicText("", font, radiusValue, "radiusvalue")
                .AddSwitch(OnClearSwitch, clearSwitch, "clear")
                .AddStaticText(Lang.Get("auditmanager:settings-clear"), font, clearLabel)
                .AddStaticText(Lang.Get("auditmanager:settings-clear-hint"), hint, clearHint)
                .AddStaticText(Lang.Get("auditmanager:settings-opacity"), font, opacityLabel)
                .AddSlider(OnOpacitySlider, opacitySlider, "opacity")
                .AddDynamicText("", font, opacityValue, "opacityvalue")
                .AddStaticText(Lang.Get("auditmanager:settings-opacity-hint", AuditPeek.KeyName(capi)), hint, opacityHint)
                .AddSwitch(OnFadeSwitch, fadeSwitch, "fade")
                .AddStaticText(Lang.Get("auditmanager:settings-fade"), font, fadeLabel)
                .AddStaticText(Lang.Get("auditmanager:settings-fade-hint"), hint, fadeHint)
                .AddSwitch(OnStackSwitch, stackSwitch, "stack")
                .AddStaticText(Lang.Get("auditmanager:settings-stack"), font, stackLabel)
                .AddStaticText(Lang.Get("auditmanager:settings-stack-hint"), hint, stackHint)
                .AddSmallButton(Lang.Get("auditmanager:button-ok"), () => { TryClose(); return true; }, okBounds, EnumButtonStyle.Normal, "ok")
            .EndChildElements();
        SingleComposer.Compose(focusFirstElement: false);

        // The handles and values are set after composing, from the current settings
        SingleComposer.GetSwitch("coords").SetValue(settings.AbsoluteCoords);
        SingleComposer.GetSwitch("clear").SetValue(settings.ClearFiltersOnOpen);
        var slider = SingleComposer.GetSlider("radius");
        slider.OnSliderTooltip = index => GuiDialogAuditBrowser.RadiusName(GuiDialogAuditBrowser.RadiusPresets[index]);
        slider.SetValues(Array.IndexOf(GuiDialogAuditBrowser.RadiusPresets, settings.MyPositionRadius), MinRadiusIndex, MaxRadiusIndex, 1);
        ShowRadius(settings.MyPositionRadius);
        SingleComposer.GetSwitch("fade").SetValue(settings.FadeWhenMouseAway);
        SingleComposer.GetSwitch("stack").SetValue(settings.StackSimilarRows);
        var opacity = SingleComposer.GetSlider("opacity");
        opacity.OnSliderTooltip = value => value + "%";
        opacity.SetValues(settings.Opacity, AuditClientSettings.MinOpacity, AuditClientSettings.MaxOpacity, 5);
        ShowOpacity(settings.Opacity);
    }

    private void ShowOpacity(int percent) =>
        SingleComposer?.GetDynamicText("opacityvalue")?.SetNewText(percent + "%");

    /// <summary>Applies at once: the browser reads the setting every frame, so the slider shows what it does while it is dragged.</summary>
    private bool OnOpacitySlider(int percent)
    {
        settings.Opacity = percent;
        ShowOpacity(settings.Opacity);
        return true;
    }

    private void OnFadeSwitch(bool fade)
    {
        settings.FadeWhenMouseAway = fade;
    }

    private void ShowRadius(int radius) =>
        SingleComposer?.GetDynamicText("radiusvalue")?.SetNewText(GuiDialogAuditBrowser.RadiusName(radius));

    private void OnCoordsSwitch(bool absolute)
    {
        settings.AbsoluteCoords = absolute;
        onCoordinatesChanged();
    }

    private bool OnRadiusSlider(int index)
    {
        settings.MyPositionRadius = GuiDialogAuditBrowser.RadiusPresets[index];
        ShowRadius(settings.MyPositionRadius);
        return true;
    }

    private void OnStackSwitch(bool stack)
    {
        settings.StackSimilarRows = stack;
        // The browser stacks its rows again (the same rebuild a change of coordinates does)
        onCoordinatesChanged();
    }

    private void OnClearSwitch(bool clear)
    {
        settings.ClearFiltersOnOpen = clear;
    }
}

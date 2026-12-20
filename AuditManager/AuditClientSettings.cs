using System;
using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// The browser's settings for this client. They are stored in the client settings, so each computer keeps its own.
/// </summary>
public sealed class AuditClientSettings
{
    public const int DefaultMyPositionRadius = 16;

    private const string AbsoluteCoordsKey = "auditmanager.absoluteCoords";
    private const string MyPositionRadiusKey = "auditmanager.myPositionRadius";
    private const string ClearFiltersOnOpenKey = "auditmanager.clearFiltersOnOpen";
    private const string ActionsPanelOpenKey = "auditmanager.actionsPanelOpen";
    private const string FiltersPanelOpenKey = "auditmanager.filtersPanelOpen";
    private const string OpacityKey = "auditmanager.opacity";
    private const string FadeAwayKey = "auditmanager.fadeWhenMouseAway";
    private const string StackRowsKey = "auditmanager.stackSimilarRows";

    /// <summary>The lowest background opacity the Settings slider offers, in percent. Below this the frames are hard to make out.</summary>
    public const int MinOpacity = 20;
    public const int MaxOpacity = 100;

    private readonly ICoreClientAPI capi;

    public AuditClientSettings(ICoreClientAPI capi)
    {
        this.capi = capi;
    }

    /// <summary>Positions as absolute world block coordinates. Off shows them relative to the map middle, as in-game.</summary>
    public bool AbsoluteCoords
    {
        get => capi.Settings.Bool.Get(AbsoluteCoordsKey, false);
        set => capi.Settings.Bool[AbsoluteCoordsKey] = value;
    }

    /// <summary>The radius in blocks that "My position" uses. Anything the browser doesn't offer as a radius gives the default.</summary>
    public int MyPositionRadius
    {
        get
        {
            int value = capi.Settings.Int.Get(MyPositionRadiusKey, DefaultMyPositionRadius);
            // Presets 0 and 1 are "anywhere" and "this block", so a radius starts at index 2 (1 block)
            return Array.IndexOf(GuiDialogAuditBrowser.RadiusPresets, value) >= 2 ? value : DefaultMyPositionRadius;
        }
        set => capi.Settings.Int[MyPositionRadiusKey] = value;
    }

    /// <summary>Clears the player, text, item, time and action filters when the browser opens. A block picked or inspected in the world is kept.</summary>
    public bool ClearFiltersOnOpen
    {
        get => capi.Settings.Bool.Get(ClearFiltersOnOpenKey, false);
        set => capi.Settings.Bool[ClearFiltersOnOpenKey] = value;
    }

    /// <summary>
    /// The Actions panel is shown (true) or shut to a narrow strip (false). Not in the Settings dialog: it is changed with the panel's own button.
    /// Shut by default, so the list has the room.
    /// </summary>
    public bool ActionsPanelOpen
    {
        get => capi.Settings.Bool.Get(ActionsPanelOpenKey, false);
        set => capi.Settings.Bool[ActionsPanelOpenKey] = value;
    }

    /// <summary>The Filters panel is shown (true) or shut to a narrow strip (false). Changed with the panel's own button, as <see cref="ActionsPanelOpen"/>.</summary>
    public bool FiltersPanelOpen
    {
        get => capi.Settings.Bool.Get(FiltersPanelOpenKey, false);
        set => capi.Settings.Bool[FiltersPanelOpenKey] = value;
    }

    /// <summary>
    /// How opaque the browser and its popups are drawn, everything in them alike, in percent (<see cref="MinOpacity"/> to 100).
    /// </summary>
    public int Opacity
    {
        get => Math.Clamp(capi.Settings.Int.Get(OpacityKey, MaxOpacity), MinOpacity, MaxOpacity);
        set => capi.Settings.Int[OpacityKey] = Math.Clamp(value, MinOpacity, MaxOpacity);
    }

    /// <summary>The browser fades further (see <see cref="AuditOpacity.AwayOpacity"/>) while the mouse is off it and its popups.</summary>
    public bool FadeWhenMouseAway
    {
        get => capi.Settings.Bool.Get(FadeAwayKey, false);
        set => capi.Settings.Bool[FadeAwayKey] = value;
    }

    /// <summary>Similar rows (the same player doing the same thing, see <see cref="RowStacking"/>) show as one row that opens. On by default.</summary>
    public bool StackSimilarRows
    {
        get => capi.Settings.Bool.Get(StackRowsKey, true);
        set => capi.Settings.Bool[StackRowsKey] = value;
    }
}

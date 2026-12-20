using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// Shows the whole of a row's text at the mouse when the row had to cut it. One for the whole list: the row under the
/// mouse asks for it (<see cref="Show"/>) on every frame it should be there, so it goes away by itself when the mouse
/// leaves the text, the list scrolls or its rows are replaced.
/// </summary>
public sealed class GuiElementCutTextTooltip : GuiElementHoverText
{
    /// <summary>Widest it gets (unscaled): wide, so the longest text still fits the height of the screen.</summary>
    private const int MaxWidth = 600;
    private const int MaxLength = 2000;

    /// <summary>The text asked for this frame, and the one that is drawn up.</summary>
    private string? wanted, shown;

    public GuiElementCutTextTooltip(ICoreClientAPI capi, ElementBounds bounds)
        : base(capi, "", CairoFont.WhiteDetailText(), MaxWidth, bounds)
    {
        SetAutoDisplay(false);
        SetAutoWidth(true);
        // Above the day header kept at the top of the list (600), within the dialog's own depth (700)
        ZPosition = 650;
    }

    /// <summary>Shows the text for this frame. The rows draw before this does.</summary>
    public void Show(string text) => wanted = text;

    public override void RenderInteractiveElements(float deltaTime)
    {
        string? now = wanted;
        wanted = null;
        SetVisible(now != null);
        if (now == null) return;
        if (now != shown)
        {
            shown = now;
            string text = now.Length > MaxLength ? now.Substring(0, MaxLength).TrimEnd() + "…" : now;
            // The game reads tooltips as markup, and this is often what a player wrote
            SetNewText(text.Replace("<", "&lt;").Replace(">", "&gt;"));
        }
        base.RenderInteractiveElements(deltaTime);
    }
}

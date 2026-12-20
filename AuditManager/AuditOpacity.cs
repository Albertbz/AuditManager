using System;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace AuditManager;

/// <summary>
/// How opaque the audit browser and its popups are drawn this frame. They all share it, so they fade together.
/// The browser works it out each frame before it draws (it draws first: its popups are above it).
/// <para>
/// A composer's own tint only reaches its static layer (background, frames, labels), and every element that draws on its
/// own (rows, text, buttons, sliders, item icons) passes its own colour. So while one of these dialogs draws
/// (<see cref="Draw"/>), the game's 2D draw calls are patched to multiply the alpha of whatever colour they were given.
/// Everything the dialog draws then fades alike, and nothing else in the game is touched.
/// </para>
/// </summary>
public static class AuditOpacity
{
    /// <summary>How opaque the browser gets while the mouse is away, when that is on in Settings (never more than the chosen opacity).</summary>
    public const float AwayOpacity = 0.2f;
    /// <summary>Seconds to fade all the way between solid and faded.</summary>
    private const float FadeSeconds = 0.2f;

    public static float Current { get; private set; } = 1;

    /// <summary>The fade the patches apply right now: below 1 only while an audit dialog draws.</summary>
    private static float drawFactor = 1;
    /// <summary>The blend mode last switched on. Text and some textures are premultiplied, so their colour fades with their alpha.</summary>
    private static EnumBlendMode blendMode = EnumBlendMode.Standard;

    private static Harmony? harmony;

    /// <summary>Moves towards <paramref name="target"/>, a little each frame.</summary>
    public static void Update(float target, float deltaTime)
    {
        float step = deltaTime / FadeSeconds;
        Current = Current < target ? Math.Min(target, Current + step) : Math.Max(target, Current - step);
    }

    /// <summary>Jumps straight to <paramref name="value"/>, e.g. when the browser opens.</summary>
    public static void Snap(float value) => Current = value;

    /// <summary>Draws a dialog at the current opacity.</summary>
    public static void Draw(Action draw)
    {
        // Solid is drawn as is, so the patches cost nothing then
        if (Current >= 0.999f || harmony == null)
        {
            draw();
            return;
        }
        drawFactor = Current;
        try
        {
            draw();
        }
        finally
        {
            drawFactor = 1;
        }
    }

    // ---- Patches (client only) ----

    /// <summary>Patches the 2D draw calls. If one can't be found (a game update), that part just doesn't fade.</summary>
    public static void Patch(string id, ILogger logger)
    {
        if (harmony != null) return;
        harmony = new Harmony(id);
        TryPatch(logger, AccessTools.Method(typeof(ClientMain), nameof(ClientMain.Render2DTexture),
            new[] { typeof(MeshRef), typeof(int), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float), typeof(Vec4f) }),
            nameof(TexturePrefix));
        TryPatch(logger, AccessTools.Method(typeof(ClientPlatformWindows), nameof(ClientPlatformWindows.GlToggleBlend)), nameof(BlendPrefix));
        TryPatch(logger, AccessTools.Method(typeof(RenderAPIGame), nameof(RenderAPIGame.RenderRectangle)), nameof(IntColorPrefix));
        TryPatch(logger, AccessTools.Method(typeof(InventoryItemRenderer), nameof(InventoryItemRenderer.RenderItemstackToGui),
            new[] { typeof(ItemSlot), typeof(double), typeof(double), typeof(double), typeof(float), typeof(int), typeof(float), typeof(bool), typeof(bool), typeof(bool) }),
            nameof(IntColorPrefix));
    }

    public static void Unpatch()
    {
        harmony?.UnpatchAll(harmony.Id);
        harmony = null;
        drawFactor = 1;
    }

    private static void TryPatch(ILogger logger, System.Reflection.MethodBase? target, string prefix)
    {
        if (target == null)
        {
            logger.Warning("AuditManager: can't fade part of the browser, a draw method wasn't found ({0})", prefix);
            return;
        }
        try
        {
            harmony!.Patch(target, prefix: new HarmonyMethod(typeof(AuditOpacity), prefix));
        }
        catch (Exception e)
        {
            logger.Warning("AuditManager: can't fade part of the browser ({0}): {1}", prefix, e.Message);
        }
    }

    private static void BlendPrefix(bool on, EnumBlendMode blendMode)
    {
        if (on) AuditOpacity.blendMode = blendMode;
    }

    /// <summary>Every 2D texture (backgrounds, text, buttons, scrollbars, ...) goes through here.</summary>
    private static void TexturePrefix(ref Vec4f color)
    {
        float f = drawFactor;
        if (f >= 1) return;
        Vec4f c = color ?? ColorUtil.WhiteArgbVec;
        // A premultiplied texture's colour carries its alpha already, so it fades with it
        color = blendMode == EnumBlendMode.PremultipliedAlpha
            ? new Vec4f(c.R * f, c.G * f, c.B * f, c.A * f)
            : new Vec4f(c.R, c.G, c.B, c.A * f);
    }

    /// <summary>Plain rectangles (highlights) and item icons: a packed ARGB colour, alpha in the top byte.</summary>
    private static void IntColorPrefix(ref int color)
    {
        float f = drawFactor;
        if (f >= 1) return;
        int alpha = (int)(((color >> 24) & 0xFF) * f);
        color = (color & 0x00FFFFFF) | (alpha << 24);
    }
}

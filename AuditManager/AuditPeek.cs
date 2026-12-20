using Vintagestory.API.Client;

namespace AuditManager;

/// <summary>
/// Holding the peek key hides the audit browser and its popups, so the world behind them (and the outlines the browser
/// draws there) can be seen. They stay open the whole time: letting go shows them again exactly as they were.
/// While peeking they also ignore the mouse, so a click can't press a button that isn't drawn and the row last under
/// the mouse keeps its outline.
/// </summary>
public static class AuditPeek
{
    public const string HotkeyCode = "auditmanager-peek";

    // Worked out once per frame and shared by every dialog that asks
    private static long checkedAtMs = -1;
    private static bool active;

    /// <summary>Whether the peek key is held right now. Never while something is being typed, so a key bound to a letter still types.</summary>
    public static bool IsActive(ICoreClientAPI capi)
    {
        long now = capi.ElapsedMilliseconds;
        if (now == checkedAtMs) return active;
        checkedAtMs = now;
        active = KeyHeld(capi) && !Typing(capi);
        return active;
    }

    /// <summary>The key's name as the Controls settings show it, for hints.</summary>
    public static string KeyName(ICoreClientAPI capi)
    {
        return capi.Input.HotKeys.TryGetValue(HotkeyCode, out HotKey? hotkey) && hotkey?.CurrentMapping != null
            ? hotkey.CurrentMapping.ToString()
            : "?";
    }

    private static bool KeyHeld(ICoreClientAPI capi)
    {
        if (!capi.Input.HotKeys.TryGetValue(HotkeyCode, out HotKey? hotkey) || hotkey?.CurrentMapping == null) return false;
        KeyCombination mapping = hotkey.CurrentMapping;
        int code = mapping.KeyCode;
        bool[] keys = capi.Input.KeyboardKeyStateRaw;
        // Mouse buttons aren't in the keyboard state, and a click is already what the browser itself is used with
        if (mapping.IsMouseButton(code) || code < 0 || code >= keys.Length || !keys[code]) return false;
        if (mapping.SecondKeyCode is int second && second > 0 && (second >= keys.Length || !keys[second])) return false;
        return true;
    }

    /// <summary>A text box in any open dialog (the browser's filters, the item search, chat) has the keyboard.</summary>
    private static bool Typing(ICoreClientAPI capi)
    {
        foreach (GuiDialog dialog in capi.Gui.OpenedGuis)
        {
            foreach (GuiComposer composer in dialog.Composers.Values)
            {
                if (composer.CurrentTabIndexElement is GuiElementEditableTextBase) return true;
            }
        }
        return false;
    }
}

using System;
using System.Text.RegularExpressions;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// The few audit lines vanilla writes in the server's language (through <see cref="Lang.Get"/>; all others are always
/// English). Their patterns are made from the translations themselves, so every language the game has works.
/// </summary>
internal sealed class TranslatedLines
{
    private const string DeathLine = "{0} died. Death message: {1}";
    private const string PvpKillLine = "{0} killed {1}, with item (if any): {2}";
    private const string ConfigLine = "{0} changes server config {1} to {2}.";

    // Stand-ins for the arguments, which no translation contains
    private static readonly object[] Marks = { "\u0001", "\u0002", "\u0003" };

    private static volatile TranslatedLines? current;

    private readonly string? locale;
    public Regex Death { get; }
    public Regex PvpKill { get; }
    /// <summary>The "actor" group is who changed the config.</summary>
    public Regex Config { get; }

    /// <summary>For the language in use now: in singleplayer the client can change it while the world runs.</summary>
    public static TranslatedLines Current
    {
        get
        {
            var lines = current;
            string? locale = Lang.CurrentLocale;
            if (lines == null || lines.locale != locale) current = lines = new TranslatedLines(locale);
            return lines;
        }
    }

    private TranslatedLines(string? locale)
    {
        this.locale = locale;
        Death = Pattern(DeathLine);
        PvpKill = Pattern(PvpKillLine);
        Config = Pattern(ConfigLine);
    }

    private static Regex Pattern(string key)
    {
        string line;
        try { line = Lang.Get(key, Marks); }
        // No languages loaded (the tests)
        catch { line = string.Format(key, Marks); }
        // The first argument is always the player the line is about; the others can be empty
        string pattern = Regex.Escape(line).Replace("\u0001", "(?<actor>.+?)").Replace("\u0002", ".*?").Replace("\u0003", ".*?");
        return new Regex("^" + pattern + "$", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }
}

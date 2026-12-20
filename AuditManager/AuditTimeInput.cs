using System;
using System.Globalization;

namespace AuditManager;

/// <summary>
/// Reads the From/To boxes of the audit browser. Times are local time, the same as the browser's rows show them.
/// Kept free of game types so the test harness can check it.
/// </summary>
public static class AuditTimeInput
{
    // Each accepted form, with how far a "To" bound reaches: the typed minute or day is included in full
    private static readonly (string Format, TimeSpan Unit)[] Formats =
    {
        ("yyyy-MM-dd HH:mm:ss", TimeSpan.FromSeconds(1)),
        ("yyyy-MM-dd HH:mm", TimeSpan.FromMinutes(1)),
        ("yyyy-MM-dd", TimeSpan.FromDays(1)),
    };

    /// <summary>The form the calendar picker writes into a box.</summary>
    private const string PickedFormat = "yyyy-MM-dd HH:mm";

    /// <summary>A local time as the picker writes it into a box (to the minute).</summary>
    public static string Format(DateTime local) => local.ToString(PickedFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a box as a local time, without the end-of-unit rule of <see cref="TryParse"/>. Used to start the calendar
    /// on the value already in the box. False for empty text or a form that isn't accepted.
    /// </summary>
    public static bool TryParseLocal(string? text, out DateTime local)
    {
        local = default;
        string s = text?.Trim() ?? "";
        return s.Length > 0 && TryMatch(s, out local, out _);
    }

    /// <summary>
    /// Parses one bound as Unix ms. Empty gives 0 (no bound). A From bound starts at the typed time; a To bound
    /// runs to the end of the typed unit, so "2026-11-27 14:30" includes that whole minute and "2026-11-27" the whole day.
    /// Times before 1970 give 1 ms: a From bound then covers everything, a To bound nothing.
    /// </summary>
    /// <returns>False when the text is not one of the accepted forms or names a date that doesn't exist.</returns>
    public static bool TryParse(string? text, bool isEnd, out long unixMs)
    {
        unixMs = 0;
        string s = text?.Trim() ?? "";
        if (s.Length == 0) return true;
        if (!TryMatch(s, out DateTime local, out TimeSpan unit)) return false;

        try
        {
            if (isEnd) local = local + unit - TimeSpan.FromMilliseconds(1);
            long ms = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToUnixTimeMilliseconds();
            unixMs = Math.Max(1, ms);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            // Right at the edge of DateTime's range (year 9999 or 1, after the time zone shift)
            return false;
        }
    }

    private static bool TryMatch(string s, out DateTime local, out TimeSpan unit)
    {
        foreach (var (format, u) in Formats)
        {
            if (DateTime.TryParseExact(s, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out local))
            {
                unit = u;
                return true;
            }
        }
        local = default;
        unit = default;
        return false;
    }
}

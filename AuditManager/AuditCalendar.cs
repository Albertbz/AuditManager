using System;

namespace AuditManager;

/// <summary>
/// The month grid behind the calendar picker. Plain dates only, so the test harness can check it.
/// </summary>
public static class AuditCalendar
{
    /// <summary>Six weeks of seven days: every month fits, so the picker keeps the same size from month to month.</summary>
    public const int Cells = 42;

    /// <summary>
    /// The days of a month in weeks that start on <paramref name="firstDayOfWeek"/>. Cells before the 1st and after
    /// the last day are null.
    /// </summary>
    public static DateTime?[] MonthGrid(int year, int month, DayOfWeek firstDayOfWeek)
    {
        var first = new DateTime(year, month, 1);
        int lead = ((int)first.DayOfWeek - (int)firstDayOfWeek + 7) % 7;
        int days = DateTime.DaysInMonth(year, month);

        var cells = new DateTime?[Cells];
        for (int i = 0; i < Cells; i++)
        {
            int day = i - lead;
            if (day >= 0 && day < days) cells[i] = first.AddDays(day);
        }
        return cells;
    }
}

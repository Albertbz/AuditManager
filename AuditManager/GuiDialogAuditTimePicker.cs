using System;
using System.Globalization;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace AuditManager;

/// <summary>
/// Calendar menu for the browser's From and To boxes: a month grid, the time of day, and Now / Clear / Cancel / OK.
/// Weekday and month names and the first day of the week follow the computer's regional settings.
/// </summary>
public sealed class GuiDialogAuditTimePicker : GuiDialogGeneric
{
    private const int Columns = 7;
    private const double CellWidth = 36;
    private const double CellHeight = 28;
    private const double ContentWidth = Columns * CellWidth;
    private const double HeaderHeight = 28;

    /// <summary>Receives the text for the box: the chosen time, or "" when cleared. Null while closed.</summary>
    private Action<string>? onPicked;
    /// <summary>The chosen local time, to the minute.</summary>
    private DateTime selected;
    /// <summary>The month the grid shows, on its 1st.</summary>
    private DateTime viewMonth;

    public override string? ToggleKeyCombinationCode => null;
    public override bool PrefersUngrabbedMouse => true;
    // Hidden while the peek key is held, and the mouse goes past it (see AuditPeek)
    public override bool ShouldReceiveMouseEvents() => base.ShouldReceiveMouseEvents() && !AuditPeek.IsActive(capi);

    public override void OnRenderGUI(float deltaTime)
    {
        if (AuditPeek.IsActive(capi)) return;
        AuditOpacity.Draw(() => base.OnRenderGUI(deltaTime));
    }

    public override double DrawOrder => 0.22;

    public GuiDialogAuditTimePicker(ICoreClientAPI capi)
        : base(string.Empty, capi)
    {
    }

    /// <summary>Opens the calendar on <paramref name="initial"/> for the box called <paramref name="fieldName"/>.</summary>
    public void Show(string fieldName, DateTime initial, Action<string> onPicked)
    {
        this.onPicked = onPicked;
        DialogTitle = Lang.Get("auditmanager:picker-title", fieldName);
        selected = ToMinute(initial);
        viewMonth = new DateTime(selected.Year, selected.Month, 1);
        Compose();
        if (!IsOpened()) TryOpen();
    }

    public override void OnGuiClosed()
    {
        onPicked = null;
        base.OnGuiClosed();
    }

    private static DateTime ToMinute(DateTime t) => new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, t.Kind);

    private static string DayKey(int day) => "day" + day.ToString(CultureInfo.InvariantCulture);

    private void Compose()
    {
        var font = CairoFont.WhiteSmallText();
        var culture = CultureInfo.CurrentCulture;
        var names = culture.DateTimeFormat;

        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        double y = GuiStyle.TitleBarHeight + 5;

        // Month header: previous, the month and year, next
        var prevBounds = ElementBounds.Fixed(0, y, 32, HeaderHeight);
        var monthBounds = ElementBounds.Fixed(36, y + 4, ContentWidth - 72, 24);
        var nextBounds = ElementBounds.Fixed(ContentWidth - 32, y, 32, HeaderHeight);
        y += HeaderHeight + 6;

        // Weekday names, in the order the week starts
        var weekdayBounds = new ElementBounds[Columns];
        for (int c = 0; c < Columns; c++) weekdayBounds[c] = ElementBounds.Fixed(c * CellWidth, y, CellWidth, 20);
        y += 22;

        // The days, six rows so the dialog keeps its size
        var days = AuditCalendar.MonthGrid(viewMonth.Year, viewMonth.Month, names.FirstDayOfWeek);
        var dayBounds = new ElementBounds[AuditCalendar.Cells];
        for (int i = 0; i < dayBounds.Length; i++)
        {
            dayBounds[i] = ElementBounds.Fixed((i % Columns) * CellWidth, y + (i / Columns) * CellHeight, CellWidth - 2, CellHeight - 2);
        }
        y += (AuditCalendar.Cells / Columns) * CellHeight + 10;

        // Time of day: hour : minute, then Now. The boxes sit side by side without overlapping.
        var timeLabel = ElementBounds.Fixed(0, y + 4, 40, 24);
        var hourBounds = ElementBounds.Fixed(44, y, 60, 28);
        var colonBounds = ElementBounds.Fixed(106, y + 4, 8, 24);
        var minuteBounds = ElementBounds.Fixed(116, y, 60, 28);
        var nowBounds = ElementBounds.Fixed(ContentWidth - 64, y, 64, 28);
        y += 28 + 14;

        // Clear on the left, Cancel in the middle, OK on the right
        const double buttonWidth = 80;
        var clearBounds = ElementBounds.Fixed(0, y, buttonWidth, 28);
        var cancelBounds = ElementBounds.Fixed((ContentWidth - buttonWidth) / 2, y, buttonWidth, 28);
        var okBounds = ElementBounds.Fixed(ContentWidth - buttonWidth, y, buttonWidth, 28);

        string[] hourValues = Enumerable.Range(0, 24).Select(h => h.ToString("00", CultureInfo.InvariantCulture)).ToArray();
        string[] minuteValues = Enumerable.Range(0, 60).Select(m => m.ToString("00", CultureInfo.InvariantCulture)).ToArray();
        string monthTitle = culture.TextInfo.ToTitleCase(viewMonth.ToString("MMMM yyyy", culture));

        SingleComposer?.Dispose();
        var composer = capi.Gui.CreateCompo("auditmanager-timepicker", dialogBounds)
            .AddShadedDialogBG(bgBounds)
            .AddDialogTitleBar(DialogTitle, () => TryClose())
            .BeginChildElements(bgBounds);

        // The dropdowns go first: an open list must cover the elements inserted after it
        composer
            .AddDropDown(hourValues, hourValues, selected.Hour, (code, _) => { if (int.TryParse(code, out int h)) SetTime(h, selected.Minute); }, hourBounds, font, "hour")
            .AddDropDown(minuteValues, minuteValues, selected.Minute, (code, _) => { if (int.TryParse(code, out int m)) SetTime(selected.Hour, m); }, minuteBounds, font, "minute");

        composer
            .AddStaticText(Lang.Get("auditmanager:picker-time"), font, timeLabel)
            .AddStaticText(":", font, EnumTextOrientation.Center, colonBounds)
            .AddSmallButton("<", () => { ShiftMonth(-1); return true; }, prevBounds, EnumButtonStyle.Small, "prev")
            .AddStaticText(monthTitle, CairoFont.WhiteSmallText().WithWeight(Cairo.FontWeight.Bold), EnumTextOrientation.Center, monthBounds)
            .AddSmallButton(">", () => { ShiftMonth(1); return true; }, nextBounds, EnumButtonStyle.Small, "next")
            .AddSmallButton(Lang.Get("auditmanager:picker-now"), OnNow, nowBounds, EnumButtonStyle.Small, "now");

        for (int c = 0; c < Columns; c++)
        {
            var weekday = (DayOfWeek)(((int)names.FirstDayOfWeek + c) % 7);
            composer.AddStaticText(names.ShortestDayNames[(int)weekday], CairoFont.WhiteDetailText(), EnumTextOrientation.Center, weekdayBounds[c]);
        }

        for (int i = 0; i < days.Length; i++)
        {
            if (days[i] is not DateTime day) continue;
            composer.AddToggleButton(day.Day.ToString(CultureInfo.InvariantCulture), font, _ => PickDay(day), dayBounds[i], DayKey(day.Day));
        }

        composer
            .AddSmallButton(Lang.Get("auditmanager:button-clear"), OnClear, clearBounds, EnumButtonStyle.Normal, "clear")
            .AddSmallButton(Lang.Get("auditmanager:button-cancel"), OnCancel, cancelBounds, EnumButtonStyle.Normal, "cancel")
            .AddSmallButton(Lang.Get("auditmanager:button-ok"), OnOk, okBounds, EnumButtonStyle.Normal, "ok")
            .EndChildElements();
        SingleComposer = composer.Compose(focusFirstElement: false);

        // Highlight the chosen day when it is in the month on show
        if (selected.Year == viewMonth.Year && selected.Month == viewMonth.Month)
        {
            var chosen = SingleComposer.GetToggleButton(DayKey(selected.Day));
            if (chosen != null) chosen.SetValue(true);
        }
    }

    private void SetTime(int hour, int minute)
    {
        selected = new DateTime(selected.Year, selected.Month, selected.Day, hour, minute, 0, selected.Kind);
    }

    private void PickDay(DateTime day)
    {
        selected = new DateTime(day.Year, day.Month, day.Day, selected.Hour, selected.Minute, 0, selected.Kind);
        Refresh();
    }

    private void ShiftMonth(int months)
    {
        viewMonth = viewMonth.AddMonths(months);
        Refresh();
    }

    /// <summary>
    /// Rebuilds the calendar after a click. Deferred to the next frame, because the click came from an element of the
    /// composer that the rebuild disposes.
    /// </summary>
    private void Refresh()
    {
        capi.Event.EnqueueMainThreadTask(() => { if (IsOpened()) Compose(); }, "auditmanager-timepicker");
    }

    private bool OnNow()
    {
        selected = ToMinute(DateTime.Now);
        viewMonth = new DateTime(selected.Year, selected.Month, 1);
        Refresh();
        return true;
    }

    private bool OnClear()
    {
        Finish(string.Empty);
        return true;
    }

    private bool OnOk()
    {
        Finish(AuditTimeInput.Format(selected));
        return true;
    }

    private bool OnCancel()
    {
        TryClose();
        return true;
    }

    /// <summary>Closes the calendar, then hands the text to the box it was opened for.</summary>
    private void Finish(string text)
    {
        var callback = onPicked;
        TryClose();
        callback?.Invoke(text);
    }
}

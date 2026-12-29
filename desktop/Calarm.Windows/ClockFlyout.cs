using System.Runtime.InteropServices;
using Calarm.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using static Calarm.Windows.FlyoutControls;

namespace Calarm.Windows;

internal sealed class ClockFlyout : Window
{
    private readonly AppServices services;
    private readonly Action<DateOnly, bool> openDay;
    private readonly Action<nint> visibility;
    private readonly ClockNotifications notifications = new();
    private readonly Grid root = new() { Padding = new Thickness(ClockGeometry.Spacing), RowSpacing = ClockGeometry.Spacing };
    private readonly Border noticeCard = new() { Padding = new Thickness(14, 10, 10, 10), CornerRadius = new CornerRadius(10) };
    private readonly Border calendarCard = new() { CornerRadius = new CornerRadius(10) };
    private readonly Grid days = new() { RowSpacing = 2, ColumnSpacing = 2 };
    private readonly TextBlock heading = Label("", 19, true);
    private readonly TextBlock detail = Label("", 13, true);
    private readonly TextBlock summary = Label("", 12);
    private readonly Button previous, next;
    private readonly nint hwnd;
    private ClockTarget? target;
    private ScreenRect workArea, lastBounds;
    private DateOnly selected, today;
    private IReadOnlyList<CalendarEntry> entries = [];
    private bool visible, closing;
    private int calendarRequest;
    private readonly record struct CellState(DateOnly Date, string Description, string Kind,
        bool Selected, bool Today, bool InMonth, bool Dark, bool Special);
    private readonly CellState[] drawn = new CellState[42];
    public bool IsOpen => visible;
    private bool Dark => root.ActualTheme == ElementTheme.Dark;
    private SolidColorBrush Accent => Color(Dark ? 0xA6B4FF : 0x475EE4);
    private SolidColorBrush Red => Color(Dark ? 0xFF8E96 : 0xD42F4B);

    public ClockFlyout(AppServices services, Action<DateOnly, bool> openDay, Action<nint> visibility)
    {
        this.services = services;
        this.openDay = openDay;
        this.visibility = visibility;
        Title = "Calarm · 日历与通知";
        Content = root;
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = presenter.IsMinimizable = presenter.IsMaximizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        ClockWindowFrame.Attach(hwnd);
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new());
        noticeCard.Child = notifications;
        notifications.PreferredHeightChanged += () => { if (visible) Position(); };
        root.Children.Add(noticeCard);

        var calendar = new Grid { Padding = new Thickness(12, 10, 12, 8), RowSpacing = 4 };
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            calendar.RowDefinitions.Add(new() { Height = height });
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        tools.Children.Add(Link("今天", () => Select(DateOnly.FromDateTime(DateTime.Today))));
        tools.Children.Add(previous = Tool("上个月", "\uE76B", () => Select(selected.AddMonths(-1))));
        tools.Children.Add(next = Tool("下个月", "\uE76C", () => Select(selected.AddMonths(1))));
        tools.Children.Add(Tool("打开 Calarm 完整日历", "\uE8A7", () => Open(false)));
        calendar.Children.Add(Pair(heading, tools));
        var weekdays = new Grid();
        for (var i = 0; i < 7; i++)
        {
            weekdays.ColumnDefinitions.Add(new());
            days.ColumnDefinitions.Add(new());
            var day = Label("一二三四五六日"[i].ToString(), 12);
            day.HorizontalAlignment = HorizontalAlignment.Center;
            if (i >= 5) day.Foreground = Color(0xE95468); else day.Opacity = .68;
            Grid.SetColumn(day, i);
            weekdays.Children.Add(day);
        }
        for (var i = 0; i < 6; i++) days.RowDefinitions.Add(new());
        Grid.SetRow(weekdays, 1);
        calendar.Children.Add(weekdays);
        Grid.SetRow(days, 2);
        calendar.Children.Add(days);
        summary.Opacity = .72;
        var info = new StackPanel { Spacing = 2, Children = { detail, summary } };
        var agenda = new Button
        {
            Content = info, HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(7, 4, 7, 5), Background = Color(0, 0), BorderThickness = new Thickness(0)
        };
        agenda.Click += (_, _) => Open(false);
        ToolTipService.SetToolTip(agenda, "打开当天的全部提醒");
        var add = Tool("在选中日期新建提醒", "\uE710", () => Open(true));
        var footer = Pair(agenda, add);
        footer.BorderBrush = Color(0x8B90A4, 56);
        footer.BorderThickness = new Thickness(0, 1, 0, 0);
        footer.Padding = new Thickness(0, 4, 4, 0);
        Grid.SetRow(footer, 3);
        calendar.Children.Add(footer);
        calendarCard.Child = calendar;
        Grid.SetRow(calendarCard, 1);
        root.Children.Add(calendarCard);

        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) Dismiss(); };
        AppWindow.Closing += (_, e) => { if (!closing) { e.Cancel = true; Dismiss(); } };
        root.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; Dismiss(); } };
        root.ActualThemeChanged += (_, _) => { if (visible) Paint(); };
    }

    public void Toggle(ClockTarget clock, ElementTheme theme)
    {
        if (visible) { Dismiss(); return; }
        var area = clock.Area;
        var work = DisplayArea.GetFromPoint(new PointInt32(area.Left, area.Top), DisplayAreaFallback.Nearest).WorkArea;
        target = clock;
        workArea = new(work.X, work.Y, work.X + work.Width, work.Y + work.Height);
        Position();
        root.RequestedTheme = theme;
        selected = today = DateOnly.FromDateTime(DateTime.Today);
        entries = services.Calendar.Month(selected);
        Paint();
        visible = true;
        AppWindow.Show();
        Activate();
        ApplyWindowFrame();
        SetForegroundWindow(hwnd);
        visibility(hwnd);
        notifications.Show();
    }

    private void Position()
    {
        if (target is not { } clock) return;
        var (rect, height) = ClockGeometry.Layout(workArea, clock.Area, clock.Scale, notifications.PreferredHeight);
        root.RowDefinitions[1].Height = new GridLength(height);
        if (visible && rect == lastBounds) return;
        AppWindow.MoveAndResize(new RectInt32(rect.Left, rect.Top, rect.Width, rect.Height));
        lastBounds = rect;
    }

    private void ApplyWindowFrame()
    {
        // DWM manages the outline and rounding separately from the client rectangle.
        const uint immersiveDarkMode = 20, cornerPreference = 33, borderColor = 34;
        const uint round = 2, noBorder = 0xFFFFFFFE; // DWMWCP_ROUND, DWMWA_COLOR_NONE
        uint dark = Dark ? 1u : 0u;
        DwmSetWindowAttribute(hwnd, immersiveDarkMode, in dark, sizeof(uint));
        DwmSetWindowAttribute(hwnd, cornerPreference, round, sizeof(uint));
        DwmSetWindowAttribute(hwnd, borderColor, noBorder, sizeof(uint));
    }

    public void Dismiss()
    {
        if (!visible || notifications.Asking) return;
        visible = false;
        calendarRequest++;
        visibility(0);
        notifications.Hide();
        AppWindow.Hide();
    }

    public void Shutdown()
    {
        closing = true;
        visible = false;
        notifications.Hide();
        Close();
    }

    private void Open(bool add)
    {
        Dismiss();
        openDay(selected, add);
    }

    public async void Refresh()
    {
        if (!visible) return;
        var request = ++calendarRequest;
        var calendar = services.Calendar;
        var date = selected;
        try
        {
            var data = await Task.Run(() => calendar.Month(date));
            while (visible && request == calendarRequest && notifications.Scrolling) await Task.Delay(120);
            if (!visible || request != calendarRequest || calendar != services.Calendar) return;
            today = DateOnly.FromDateTime(DateTime.Today);
            entries = data;
            Draw();
        }
        catch (Exception e) { Preferences.Log(e); }
    }

    private void Select(DateOnly date)
    {
        if (date.Year is < 1901 or > 2100) return;
        var changed = selected.Month != date.Month || selected.Year != date.Year;
        selected = date;
        if (changed)
        {
            services.Sync.SelectMonth(date);
            Refresh();
        }
        else Draw();
    }

    private void Paint()
    {
        ApplyWindowFrame();
        root.Background = Color(Dark ? 0x202126 : 0xEEF0F5);
        calendarCard.Background = noticeCard.Background = Color(Dark ? 0x2A2B32 : 0xFFFFFF);
        Draw();
    }

    private void Draw()
    {
        heading.Text = selected.ToString("yyyy年 M月");
        previous.IsEnabled = selected > new DateOnly(1901, 1, 31);
        next.IsEnabled = selected < new DateOnly(2100, 12, 1);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var day = entry.Day;
            var date = day.Date;
            var mark = day.DayKind switch { "holiday" => "休", "workday" => "班", _ => "" };
            var description = $"{date:yyyy年M月d日} 农历{day.LunarLabel} {day.Festival} {day.SolarTerm} {day.HolidayName} {mark} · {entry.Reminders.Count} 条提醒";
            var occasion = entry.SpecialOccasion;
            var state = new CellState(date, description, day.DayKind, date == selected, date == today, date.Month == selected.Month, Dark, occasion is not null);
            if (drawn[i] != state)
            {
                var cell = DayButton(entry, mark, description, state.Special);
                Grid.SetColumn(cell, i % 7);
                Grid.SetRow(cell, i / 7);
                if (i < days.Children.Count) days.Children.RemoveAt(i);
                days.Children.Insert(i, cell);
                drawn[i] = state;
            }
            if (day.Date != selected) continue;
            var extra = day.DayKind switch
            {
                "holiday" => day.HolidayName + "休假",
                "workday" => "补班",
                _ when !day.DataKnown => "调休数据未知",
                _ => day.SolarTerm.Length > 0 ? day.SolarTerm : day.Festival
            };
            detail.Text = $"{selected:M月d日} 周{"一二三四五六日"[Recurrence.Weekday(selected) - 1]} · 农历{day.LunarLabel}  {extra}";
            var preview = occasion ?? entry.Reminders.FirstOrDefault(r => r.Frequency == Frequency.Yearly) ?? entry.Reminders.FirstOrDefault();
            summary.Text = preview is null ? "当天没有提醒" :
                $"{entry.Reminders.Count} 条提醒 · {preview.Time}  {Recurrence.OccurrenceTitle(preview, date)}";
        }
    }

    private Button DayButton(CalendarEntry entry, string mark, string description, bool special)
    {
        var day = entry.Day;
        var date = day.Date;
        var chosen = date == selected;
        var isToday = date == today;
        var bright = Color(0xFFFFFF);
        var color = isToday ? bright : day.DayKind == "holiday" || Recurrence.Weekday(date) >= 6
            ? Red : Color(Dark ? 0xF6F6FA : 0x252834);
        var content = new Grid();
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var number = Label(date.Day.ToString(), 16, true);
        // Long festival names are shown in full in the detail and tooltip.
        var label = Label(day.Label.Length > 4 ? day.LunarLabel : day.Label, 10);
        label.MaxWidth = 44;
        number.HorizontalAlignment = label.HorizontalAlignment = HorizontalAlignment.Center;
        number.Foreground = label.Foreground = color;
        stack.Children.Add(number);
        stack.Children.Add(label);
        content.Children.Add(new Viewbox { Child = stack, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(1, 0, 1, 2) });
        if (mark.Length > 0)
        {
            var badge = Label(mark, 9, true);
            badge.Foreground = isToday ? bright : mark == "休" ? Red : Accent;
            badge.HorizontalAlignment = HorizontalAlignment.Right;
            badge.VerticalAlignment = VerticalAlignment.Top;
            badge.Margin = new Thickness(0, 0, 1, 0);
            content.Children.Add(badge);
        }
        if (entry.Reminders.Count > 0)
        {
            // A light rim keeps the red center legible on today's blue tile.
            var rim = special && isToday ? 1 : 0;
            var size = 4 + 2 * rim;
            content.Children.Add(new Border
            {
                Background = special ? Color(Dark ? 0xFF5362 : 0xE32940) : isToday ? bright : Accent,
                BorderBrush = bright, BorderThickness = new Thickness(rim),
                Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
                VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 1 - rim)
            });
        }
        var button = new Button
        {
            Padding = new Thickness(0), MinHeight = 0, MinWidth = 0, CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            BorderThickness = new Thickness(1.5), BorderBrush = chosen && !isToday ? Accent : Color(0, 0),
            Background = isToday ? Color(0x4C62E6) : chosen ? Color(0x7288FA, 25) :
                day.DayKind == "holiday" ? Color(0xF53947, 16) : Color(0, 0),
            Opacity = date.Month == selected.Month ? 1 : .42,
            IsEnabled = date.Year is >= 1901 and <= 2100, Content = content
        };
        AutomationProperties.SetName(button, description);
        ToolTipService.SetToolTip(button, description);
        button.Click += (_, _) => Select(date);
        return button;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, in uint value, uint size);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
}

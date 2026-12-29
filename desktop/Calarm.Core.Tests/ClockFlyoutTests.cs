using Calarm.Windows;
using Xunit;

namespace Calarm.Core.Tests;

public sealed class ClockFlyoutTests
{
    [Fact]
    public void OnlyClockTextAndPaddingInsideTheButtonAreClickable()
    {
        var taskbar = new ScreenRect(0, 1032, 1920, 1080);
        var button = new ScreenRect(1780, 1036, 1906, 1076);
        var area = ClockGeometry.HitArea(taskbar, button,
            [new(1812, 1038, 1864, 1055), new(1779, 1055, 1864, 1074)], 1.5);
        var hit = Assert.IsType<ScreenRect>(area);
        Assert.True(hit.Contains(1840, 1044));
        Assert.True(hit.Contains(1781, 1068));
        Assert.False(hit.Contains(1870, 1050)); // adjacent bell
        Assert.False(hit.Contains(1779, 1060)); // quick settings
        Assert.False(hit.Contains(1840, 1076));
        Assert.False(hit.Contains(1840, 1035));
    }

    [Fact]
    public void UnknownHiddenAndMalformedClockAreasPassThrough()
    {
        var bar = new ScreenRect(0, 1032, 1920, 1080);
        Assert.Null(ClockGeometry.HitArea(bar, bar, [], 1));
        Assert.Null(ClockGeometry.HitArea(bar, bar, [new(1812, 1080, 1864, 1104)], 1));
        Assert.Null(ClockGeometry.HitArea(bar, bar, [bar], 1));
        Assert.Null(ClockGeometry.HitArea(bar, bar, [new(1812, 1042, 1812, 1066)], 1));
    }

    [Theory]
    [InlineData(1.0, 404, 12)]
    [InlineData(1.25, 505, 15)]
    [InlineData(1.5, 606, 18)]
    [InlineData(2.0, 808, 24)]
    public void UsesTheClickedMonitorInPhysicalPixels(double scale, int width, int gap)
    {
        var work = new ScreenRect(-2880, -350, 0, 1400);
        var panel = ClockGeometry.Place(work, new(-145, 1400, -40, 1472), scale);
        Assert.Equal(width, panel.Width);
        Assert.Equal(work.Height - 2 * gap, panel.Height);
        Assert.Equal(work.Top + gap, panel.Top);
        Assert.Equal(-gap, panel.Right);
        Assert.Equal(1400 - gap, panel.Bottom);
        Assert.Equal(panel, panel.Clip(work));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(100)]
    public void MultipleNotificationsGetAllExtraSpaceAboveTheCalendar(int count)
    {
        var work = new ScreenRect(0, 0, 2880, 1704);
        var clock = new ScreenRect(2700, 1704, 2840, 1800);
        var (bounds, calendar) = ClockGeometry.Layout(work, clock, 2, ClockGeometry.NoticeHeight(count, true));
        Assert.Equal(new ScreenRect(2048, 24, 2856, 1680), bounds);
        Assert.Equal(484, calendar);
        Assert.Equal(640, bounds.Height - 2 * (calendar + 3 * ClockGeometry.Spacing));
        var (single, _) = ClockGeometry.Layout(work, clock, 2, ClockGeometry.NoticeHeight(1, true));
        var (empty, _) = ClockGeometry.Layout(work, clock, 2, ClockGeometry.NoticeHeight(0, false));
        Assert.Equal(bounds.Bottom, single.Bottom);
        Assert.Equal(bounds.Bottom, empty.Bottom);
        Assert.True(empty.Height < single.Height && single.Height < bounds.Height);
    }

    [Fact]
    public void CompactNotificationsKeepCalendarAndTaskbarEdgeFixedAcrossDpi()
    {
        var work = new ScreenRect(-3000, -120, 0, 1600);
        foreach (var scale in new[] { 1d, 1.25, 1.5, 2 })
        foreach (var top in new[] { true, false })
        {
            var y = top ? -160 : 1600;
            var clock = new ScreenRect(-130, y, -40, y + 40);
            var (full, calendar) = ClockGeometry.Layout(work, clock, scale, null);
            Assert.Equal(ClockGeometry.Place(work, clock, scale), full);
            Assert.Equal(484, calendar);
            foreach (var notices in new[] { 88, 132, 146, 170 })
            {
                var (compact, height) = ClockGeometry.Layout(work, clock, scale, notices);
                Assert.Equal(calendar, height);
                Assert.Equal(full.Right, compact.Right);
                Assert.Equal(top ? full.Top : full.Bottom, top ? compact.Top : compact.Bottom);
                Assert.InRange(Math.Abs(compact.Height / scale - (notices + calendar + 24)), 0, 1);
                Assert.Equal(compact, compact.Clip(work));
            }
        }
    }

    [Fact]
    public void SmallMonitorKeepsScrollAreaAndDoesNotChangeTheCalendarHeight()
    {
        var work = new ScreenRect(0, 0, 1200, 900);
        var clock = new ScreenRect(1100, 900, 1190, 940);
        var (full, calendar) = ClockGeometry.Layout(work, clock, 1.5, null);
        var (compact, height) = ClockGeometry.Layout(work, clock, 1.5, 88);
        Assert.Equal(full.Bottom, compact.Bottom);
        Assert.Equal(calendar, height);
        Assert.True(full.Height / 1.5 - 24 - calendar >= 146);
        Assert.True(compact.Height < full.Height);
    }

    [Fact]
    public void TopLeftAndSmallWorkAreasStayWithinTheMonitor()
    {
        var work = new ScreenRect(1920, 60, 2640, 936);
        var panel = ClockGeometry.Place(work, new(1930, 0, 2100, 60), 2);
        Assert.Equal(new ScreenRect(1944, 84, 2616, 912), panel);
    }

    [Fact]
    public void CalendarSurfacesAgreeOnTheSixWeeksAndFilteredReminders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "calarm-clock-" + Guid.NewGuid());
        try
        {
            var store = new LocalStore(Path.Combine(dir, "cache.sqlite3"));
            var end = new DateOnly(2026, 12, 31);
            var makeup = new DateOnly(2027, 1, 2);
            store.SaveCalendar([new CalendarDay { Date = end, LunarLabel = "廿三", Festival = "自定义节日" }]);
            store.SaveHolidays(new HolidayYear { Known = true, Year = 2026, Source = "previous" });
            store.SaveHolidays(new HolidayYear { Known = true, Year = 2027, Source = "test",
                Days = [new(end, "跨年假期", true), new(makeup, "元旦", false)] });
            var route = new Routing { DeviceIds = [Guid.NewGuid().ToString()] };
            store.QueueSave(new Reminder { Title = "上班", StartDate = end, Routing = route, Frequency = Frequency.Daily,
                Time = "10:00", SkipMode = SkipMode.RestDays, ExcludedDates = [makeup.AddDays(2)] });
            store.QueueSave(new Reminder { Title = "早起", StartDate = makeup, Routing = route, Time = "07:00" });
            var calendar = new CalendarCache(store);
            var month = calendar.Month(new(2027, 1, 5));
            Assert.Equal(42, month.Count);
            Assert.Equal(DayOfWeek.Monday, month[0].Day.Date.DayOfWeek);
            Assert.Equal(end.AddDays(-3), month[0].Day.Date);
            Assert.Equal("自定义节日", month[3].Day.Label);
            Assert.Equal("holiday", month[3].Day.DayKind);
            Assert.Empty(month[3].Reminders);
            Assert.Equal("workday", month[5].Day.DayKind);
            Assert.Equal(new[] { "早起", "上班" }, month[5].Reminders.Select(r => r.Title));
            Assert.Empty(month[7].Reminders);
            foreach (var item in month)
                Assert.Equal(Wire.Json(calendar.Day(item.Day.Date)), Wire.Json(item.Day));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

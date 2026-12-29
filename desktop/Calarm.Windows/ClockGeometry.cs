namespace Calarm.Windows;

// UI Automation, the mouse hook and AppWindow all use physical screen pixels.
internal readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
    public ScreenRect Clip(ScreenRect other) => new(Math.Max(Left, other.Left), Math.Max(Top, other.Top),
        Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
}

internal static class ClockGeometry
{
    // 8 DIPs on each side of the two cards and an 8 DIP gap between them.
    public const int Spacing = 8;
    private const int CalendarHeight = 484;

    // Null leaves the notification list all remaining space on the clicked monitor.
    public static int? NoticeHeight(int count, bool hasBody) => count switch
    {
        0 => 88,
        1 => hasBody ? 170 : 132,
        _ => null
    };

    public static (ScreenRect Bounds, double CalendarHeight) Layout(ScreenRect work, ScreenRect clock,
        double scale, int? noticeHeight)
    {
        var full = Place(work, clock, scale);
        var available = Math.Max(0, full.Height / scale - 3 * Spacing);
        // Keep the calendar and the taskbar-facing edge still when the list changes.
        var calendar = Math.Min(CalendarHeight, Math.Max(available * .66, available - 146));
        if (noticeHeight is null) return (full, calendar);
        var spare = Math.Max(0, available - calendar - noticeHeight.Value);
        var trim = (int)Math.Round(spare * scale);
        var atTop = clock.Top + clock.Height / 2 < work.Top + work.Height / 2;
        var bounds = atTop ? full with { Bottom = full.Bottom - trim } : full with { Top = full.Top + trim };
        return (bounds, calendar);
    }

    public static ScreenRect? HitArea(ScreenRect taskbar, ScreenRect button,
        IEnumerable<ScreenRect> labels, double scale)
    {
        var bounds = taskbar.Clip(button);
        var visible = labels.Select(r => r.Clip(bounds)).Where(r => r.Width > 0 && r.Height > 0).ToArray();
        if (visible.Length == 0 || bounds.Height < 12 * scale) return null;
        // The notification bell can share the button. Only extend the time/date by a small inset.
        var padding = (int)Math.Round(4 * scale);
        var area = new ScreenRect(visible.Min(r => r.Left) - padding, bounds.Top,
            visible.Max(r => r.Right) + padding, bounds.Bottom).Clip(bounds);
        return area.Width >= 20 * scale && area.Width <= 240 * scale ? area : null;
    }

    public static ScreenRect Place(ScreenRect work, ScreenRect clock, double scale)
    {
        int Pixels(int value) => (int)Math.Round(value * scale);
        var gap = Math.Min(Pixels(12), Math.Min(work.Width, work.Height) / 4);
        var width = Math.Min(Pixels(404), work.Width - 2 * gap);
        var left = clock.Left + clock.Width / 2 < work.Left + work.Width / 2
            ? work.Left + gap : work.Right - gap - width;
        return new(left, work.Top + gap, left + width, work.Bottom - gap);
    }
}

using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using static Interop.UIAutomationClient.UIA_PropertyIds;

namespace Calarm.Windows;

internal sealed record ClockTarget(nint Taskbar, ScreenRect Bar, ScreenRect Area, double Scale);

// Runs on an MTA worker. Never query Explorer from the input callback.
internal sealed class TaskbarClockLocator
{
    private sealed record Elements(IUIAutomationElement? Button, IUIAutomationElement[] Labels);
    private readonly IUIAutomation automation = new CUIAutomation8();
    private readonly Dictionary<nint, Elements> cache = [];

    public TaskbarClockLocator()
    {
        var client = (IUIAutomation2)automation;
        client.ConnectionTimeout = 1000;
        client.TransactionTimeout = 1000;
    }

    public ClockTarget[] Read()
    {
        var targets = new List<ClockTarget>();
        var bars = new HashSet<nint>();
        foreach (var name in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            nint bar = 0;
            while ((bar = FindWindowEx(0, bar, name, null)) != 0 && bars.Add(bar))
            {
                if (!GetWindowRect(bar, out var taskbar)) continue;
                try
                {
                    if (!cache.TryGetValue(bar, out var parts))
                    {
                        parts = Locate(bar);
                        if (parts.Labels.Length == 0) continue;
                        cache[bar] = parts;
                    }
                    var scale = Math.Max(1, GetDpiForWindow(bar) / 96d);
                    var button = parts.Button is null ? taskbar : Bounds(parts.Button);
                    var area = ClockGeometry.HitArea(taskbar, button, parts.Labels.Select(Bounds), scale);
                    if (area is { } hit) targets.Add(new ClockTarget(bar, taskbar, hit, scale));
                    else cache.Remove(bar);
                }
                catch (COMException) { cache.Remove(bar); } // Explorer recreated its XAML tree.
            }
        }
        foreach (var stale in cache.Keys.Except(bars).ToArray()) cache.Remove(stale);
        return targets.ToArray();
    }

    private Elements Locate(nint bar)
    {
        var root = automation.ElementFromHandle(bar);
        var request = automation.CreateCacheRequest();
        request.TreeFilter = automation.RawViewCondition;
        const TreeScope descendants = TreeScope.TreeScope_Descendants;
        IUIAutomationCondition Id(string id) => automation.CreatePropertyCondition(UIA_AutomationIdPropertyId, id);
        var button = root.FindFirstBuildCache(descendants, Id("NotificationCenterButton"), request);
        var scope = button ?? root;
        var clock = automation.CreateOrCondition(Id("TimeInnerTextBlock"), Id("DateInnerTextBlock"));
        var labels = scope.FindAllBuildCache(descendants, clock, request);
        if (labels.Length > 0)
            return new(button, Enumerable.Range(0, labels.Length).Select(labels.GetElement).ToArray());

        // Some builds expose the clock content instead of its individual text blocks.
        var content = automation.CreatePropertyCondition(UIA_ClassNamePropertyId, "SystemTray.DateTimeIconContent");
        var element = scope.FindFirstBuildCache(descendants, content, request);
        if (element is not null) return new(button, [element]);
        if (button is not null)
        {
            var icons = button.FindAllBuildCache(descendants, Id("SystemTrayIcon"), request);
            var minWidth = 32 * Math.Max(1, GetDpiForWindow(bar) / 96d);
            var wide = Enumerable.Range(0, icons.Length).Select(icons.GetElement)
                .Where(icon => Bounds(icon).Width >= minWidth).ToArray();
            if (wide.Length == 1) return new(button, wide);
        }
        return new(null, []);
    }

    private static ScreenRect Bounds(IUIAutomationElement element)
    {
        var r = element.CurrentBoundingRectangle;
        return new(r.left, r.top, r.right, r.bottom);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? name);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint window, out ScreenRect rect);
}

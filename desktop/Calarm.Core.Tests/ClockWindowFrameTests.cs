using System.Runtime.InteropServices;
using Calarm.Windows;
using Xunit;
using Xunit.Abstractions;

namespace Calarm.Core.Tests;

public sealed class ClockWindowFrameTests(ITestOutputHelper output)
{
    [Fact]
    public void FixedFrameStopsReservingPixelsAndStaysGoneOnResize()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Use a never-shown HWND with the fixed frame retained by WinUI.
        const int style = 0x04480000; // WS_CLIPSIBLINGS | WS_DLGFRAME | WS_SYSMENU
        const uint windowEdge = 0x100;
        var oldDpi = SetThreadDpiAwarenessContext(-4); // per-monitor aware v2
        nint hwnd = 0;
        try
        {
            hwnd = CreateWindowExW(windowEdge, "STATIC", "", style, 0, 0, 808, 1472, 0, 0, 0, 0);
            Assert.NotEqual(0, hwnd);
            // Creation of an overlapped window may implicitly add WS_CAPTION.
            SetWindowLongW(hwnd, -16, style);
            Resize(hwnd, 808, 1472);
            var before = Measure(hwnd);
            Assert.True(before.Width < 808 && before.Height < 1472);
            ClockWindowFrame.Attach(hwnd);
            Assert.Equal((808, 1472), Measure(hwnd));
            foreach (var size in new[] { (808, 1656), (808, 1192), (404, 736), (505, 920), (606, 1104), (808, 1472) })
            {
                Resize(hwnd, size.Item1, size.Item2);
                Assert.Equal(size, Measure(hwnd));
            }
        }
        finally
        {
            if (hwnd != 0) DestroyWindow(hwnd);
            if (oldDpi != 0) SetThreadDpiAwarenessContext(oldDpi);
        }
    }

    private static void Resize(nint hwnd, int width, int height) =>
        Assert.True(SetWindowPos(hwnd, 0, 0, 0, width, height, 0x36)); // no move, z-order change or activation

    private (int Width, int Height) Measure(nint hwnd)
    {
        Assert.False(IsWindowVisible(hwnd));
        Assert.True(GetWindowRect(hwnd, out var w));
        Assert.True(GetClientRect(hwnd, out var c));
        output.WriteLine($"Window {w.Right-w.Left}x{w.Bottom-w.Top}, client {c.Right}x{c.Bottom}");
        return (c.Right, c.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string type, string name, int style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
}

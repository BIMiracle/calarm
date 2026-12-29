using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Calarm.Windows;

internal static class ClockWindowFrame
{
    private const uint WmNcCalcSize = 0x0083, WmNcDestroy = 0x0082;
    private const uint SwpNoSize = 1, SwpNoMove = 2, SwpNoZOrder = 4, SwpNoActivate = 0x10, SwpFrameChanged = 0x20;
    private const nuint FrameId = 1;
    // The native callback must remain alive for the lifetime of every flyout.
    private static readonly SubclassProc Procedure = WindowProc;

    public static void Attach(nint hwnd)
    {
        if (!SetWindowSubclass(hwnd, Procedure, FrameId, 0))
            throw new InvalidOperationException("无法初始化日历弹窗边框");
        // Recalculate the client rectangle before the window is first shown.
        if (!SetWindowPos(hwnd, 0, 0, 0, 0, 0,
            SwpFrameChanged | SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static nint WindowProc(nint hwnd, uint message, nuint wp, nint lp, nuint id, nuint data)
    {
        // A fixed-size WinUI presenter can retain WS_DLGFRAME even with its
        // border disabled. Leave the proposed rectangle intact so the whole
        // HWND belongs to XAML, also after DPI and notification height changes.
        if (message == WmNcCalcSize) return 0;
        if (message == WmNcDestroy) RemoveWindowSubclass(hwnd, Procedure, id);
        return DefSubclassProc(hwnd, message, wp, lp);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint hwnd, uint message, nuint wp, nint lp, nuint id, nuint data);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wp, nint lp);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}

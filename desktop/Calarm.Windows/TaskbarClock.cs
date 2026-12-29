using System.ComponentModel;
using System.Runtime.InteropServices;
using Calarm.Core;
using Microsoft.UI.Dispatching;

namespace Calarm.Windows;

internal sealed class TaskbarClock : IDisposable
{
    private const int MouseHook = 14, LeftDown = 0x201, LeftUp = 0x202, RightDown = 0x204, MiddleDown = 0x207;
    private const uint QuitMessage = 0x12;
    private readonly DispatcherQueue dispatcher;
    private readonly Action<ClockTarget> toggle;
    private readonly Action dismiss;
    private readonly HookProc callback;
    private volatile ClockTarget[] targets = [];
    private volatile uint threadId;
    private volatile bool stopped;
    private ClockTarget? pressed;
    private long lastScan;
    public volatile nint Popup;

    public TaskbarClock(DispatcherQueue dispatcher, Action<ClockTarget> toggle, Action dismiss)
    {
        this.dispatcher = dispatcher;
        this.toggle = toggle;
        this.dismiss = dismiss;
        callback = Mouse;
        new Thread(Pump) { IsBackground = true, Name = "Calarm clock input" }.Start();
    }

    private void Pump()
    {
        // Establish the queue before publishing its ID so Dispose can always wake it.
        PeekMessage(out _, 0, 0, 0, 0);
        threadId = GetCurrentThreadId();
        if (stopped) return;
        var hook = SetWindowsHookEx(MouseHook, callback, GetModuleHandle(null), 0);
        if (hook == 0)
        {
            Preferences.Log(new Win32Exception(Marshal.GetLastWin32Error()));
            threadId = 0;
            SaveState(false, 0);
            return;
        }
        _ = Task.Run(ScanAsync);
        try
        {
            while (!stopped && GetMessage(out _, 0, 0, 0) > 0) { }
        }
        finally
        {
            UnhookWindowsHookEx(hook);
            threadId = 0;
            stopped = true;
        }
    }

    private async Task ScanAsync()
    {
        TaskbarClockLocator? locator = null;
        var count = -1;
        while (!stopped)
        {
            try
            {
                locator ??= new TaskbarClockLocator();
                var found = locator.Read();
                if (stopped) return;
                targets = found;
                Interlocked.Exchange(ref lastScan, Environment.TickCount64);
                if (found.Length != count) SaveState(true, count = found.Length);
            }
            catch (Exception ex)
            {
                targets = [];
                locator = null;
                if (count != 0) { Preferences.Log(ex); SaveState(true, count = 0); }
            }
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
    }

    private static void SaveState(bool hooked, int clocks)
    {
        // No cursor positions or notification contents in diagnostics.
        try
        {
            File.WriteAllText(Path.Combine(Preferences.Root, "taskbar-state.json"),
                Wire.Json(new { pid = Environment.ProcessId, hooked, clocks }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private nint Mouse(int code, nuint message, nint data)
    {
        if (code >= 0 && !stopped && message is LeftDown or LeftUp or RightDown or MiddleDown)
        {
            // The first member of MSLLHOOKSTRUCT is a POINT. Do no COM, disk or UI work here.
            var pt = Marshal.PtrToStructure<Point>(data);
            if (message == LeftUp && pressed is { } down)
            {
                pressed = null;
                if (Hit(down, pt)) dispatcher.TryEnqueue(() => { if (!stopped) toggle(down); });
                return 1;
            }
            if (message == LeftDown)
            {
                pressed = null;
                if (Environment.TickCount64 - Interlocked.Read(ref lastScan) < 9000)
                    foreach (var clock in targets)
                        if (Hit(clock, pt)) { pressed = clock; return 1; }
            }
            var popup = Popup;
            if (message != LeftUp && popup != 0 && TaskbarClockLocator.GetWindowRect(popup, out var rect)
                && !rect.Contains(pt.X, pt.Y))
                dispatcher.TryEnqueue(() => { if (!stopped) dismiss(); });
        }
        return CallNextHookEx(0, code, message, data);
    }

    private static bool Hit(ClockTarget target, Point pt) =>
        target.Area.Contains(pt.X, pt.Y) && GetAncestor(WindowFromPoint(pt), 2) == target.Taskbar
        && TaskbarClockLocator.GetWindowRect(target.Taskbar, out var bar) && bar == target.Bar;

    public void Dispose()
    {
        stopped = true;
        var id = threadId;
        if (id != 0) PostThreadMessage(id, QuitMessage, 0, 0);
    }

    private delegate nint HookProc(int code, nuint message, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Position;
        public uint Private;
    }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int kind, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nuint msg, nint data);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point pt);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message msg, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message msg, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, nuint wp, nint lp);
}

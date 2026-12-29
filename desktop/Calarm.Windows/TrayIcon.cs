using System.Runtime.InteropServices;

namespace Calarm.Windows;

public sealed class TrayIcon : IDisposable
{
    private const uint Callback=0x8000+51;
    private readonly nint hwnd,icon;
    private readonly SubclassProc procedure;
    private readonly Action show,exit;
    public TrayIcon(nint window,Action show,Action exit)
    {
        hwnd=window;this.show=show;this.exit=exit;procedure=WindowProc;
        icon=LoadImage(0,Path.Combine(AppContext.BaseDirectory,"Assets","Calarm.ico"),1,16,16,0x10);
        if(icon==0)icon=LoadIcon(0,32512);
        SetWindowSubclass(hwnd,procedure,1,0);
        var data=Data();data.uFlags=1|2|4;data.uCallbackMessage=Callback;data.hIcon=icon;data.szTip="Calarm · 双击打开，右键退出后台";
        Shell_NotifyIcon(0,ref data);
    }
    private NOTIFYICONDATA Data()=>new(){cbSize=(uint)Marshal.SizeOf<NOTIFYICONDATA>(),hWnd=hwnd,uID=1,szTip="",szInfo="",szInfoTitle=""};
    private nint WindowProc(nint window,uint message,nuint wp,nint lp,nuint id,nuint reference)
    {
        if(message==Callback)
        {
            var action=(uint)((long)lp&0xFFFF);
            if(action==0x0203)show();
            if(action==0x0205)
            {
                var menu=CreatePopupMenu();AppendMenu(menu,0,1,"打开 Calarm");AppendMenu(menu,0,2,"退出后台（已排程的系统提醒仍保留）");
                GetCursorPos(out var point);SetForegroundWindow(hwnd);
                var command=TrackPopupMenu(menu,0x0100|0x0002,point.X,point.Y,0,hwnd,0);DestroyMenu(menu);
                if(command==1)show();if(command==2)exit();
            }
        }
        return DefSubclassProc(window,message,wp,lp);
    }
    public void Dispose(){var data=Data();Shell_NotifyIcon(2,ref data);RemoveWindowSubclass(hwnd,procedure,1);if(icon!=0)DestroyIcon(icon);}
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]private delegate nint SubclassProc(nint hwnd,uint msg,nuint wp,nint lp,nuint id,nuint data);
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]private struct NOTIFYICONDATA
    {public uint cbSize;public nint hWnd;public uint uID,uFlags,uCallbackMessage;public nint hIcon;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string szTip;public uint dwState,dwStateMask;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)]public string szInfo;public uint uTimeout;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)]public string szInfoTitle;public uint dwInfoFlags;public Guid guidItem;public nint hBalloonIcon;}
    [StructLayout(LayoutKind.Sequential)]private struct POINT{public int X,Y;}
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]private static extern bool Shell_NotifyIcon(uint message,ref NOTIFYICONDATA data);
    [DllImport("comctl32.dll")]private static extern bool SetWindowSubclass(nint hwnd,SubclassProc proc,nuint id,nuint data);
    [DllImport("comctl32.dll")]private static extern bool RemoveWindowSubclass(nint hwnd,SubclassProc proc,nuint id);
    [DllImport("comctl32.dll")]private static extern nint DefSubclassProc(nint hwnd,uint message,nuint wp,nint lp);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern nint LoadImage(nint instance,string name,uint type,int width,int height,uint flags);
    [DllImport("user32.dll")]private static extern nint LoadIcon(nint instance,int name);
    [DllImport("user32.dll")]private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")]private static extern nint CreatePopupMenu();
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern bool AppendMenu(nint menu,uint flags,nuint id,string text);
    [DllImport("user32.dll")]private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")]private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")]private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]private static extern int TrackPopupMenu(nint menu,uint flags,int x,int y,int reserved,nint hwnd,nint rect);
}

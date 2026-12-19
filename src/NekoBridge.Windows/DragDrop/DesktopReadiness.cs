using System;
using System.Runtime.InteropServices;

namespace NekoBridge.Windows.DragDrop;

// Observe shell generations, not process names. Never use these handles for permission decisions.
internal sealed class DesktopReadiness
{
    private nint shell, tray;
    private long? missingSince;
    private bool warned;

    internal (bool ShellChanged,bool RefreshTray,bool Warn) Observe(nint desktop,nint taskbar,long now)
    {
        bool changed=shell!=desktop;
        bool refresh=taskbar!=0&&tray!=taskbar;
        shell=desktop;tray=taskbar;
        if(desktop!=0){missingSince=null;warned=false;}
        else missingSince??=now;
        bool warn=!warned&&missingSince is long start&&now-start>=15000;
        if(warn)warned=true;
        return (changed,refresh,warn);
    }

    [DllImport("user32.dll")] internal static extern nint GetShellWindow();
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint FindWindow(string name,string? title);
    internal static nint Taskbar=>FindWindow("Shell_TrayWnd",null);
}

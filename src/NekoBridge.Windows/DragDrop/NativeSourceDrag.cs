using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using NekoBridge.Windows.Input;

namespace NekoBridge.Windows.DragDrop;

// This is a reference to the source's actual native capture, not the transient
// metadata target. Cancellation is addressed to that capture window only.
internal sealed record NativeSourceDrag(Guid SessionId, Guid ControllerId, nint Window, uint Thread, uint Process)
{
    internal static NativeSourceDrag Bind(Guid sessionId, Guid controllerId,uint sourceThread=0,uint sourceProcess=0)
    {
        if (sessionId == Guid.Empty || controllerId == Guid.Empty) throw new ArgumentException("Invalid source gesture identity.");
        if(sourceThread==0)sourceThread=NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(),out sourceProcess);
        nint capture = Capture(sourceThread);
        uint thread = NativeMethods.GetWindowThreadProcessId(capture, out uint owner);
        if (capture == 0 || thread == 0 || owner != sourceProcess)
            throw new IOException("来源原生拖动已结束或鼠标捕获已改变。");
        return new(sessionId,controllerId,capture,thread,owner);
    }

    internal bool StillCaptured()
    {
        uint thread = NativeMethods.GetWindowThreadProcessId(Window,out uint process);
        return thread == Thread && process == Process && Capture(Thread) == Window;
    }

    internal void Cancel()
    {
        if (!StillCaptured()) return;
        // OLE consumes this message as Escape. It does not alter global key
        // state or send Escape to whichever application is currently focused.
        if (!OleNative.PostMessage(Window,0x100,new IntPtr(0x1B),new IntPtr(1)))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"无法结束来源原生拖动。");
    }

    private static nint Capture(uint thread)
    {
        if (thread == 0) return 0;
        var info = new NativeMethods.GuiThreadInfo { Size = Marshal.SizeOf<NativeMethods.GuiThreadInfo>() };
        if (!NativeMethods.GetGUIThreadInfo(thread,ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return info.Capture;
    }
}

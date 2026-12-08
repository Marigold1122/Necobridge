using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using NekoBridge.Core;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;

internal static class ExplorerSmoke
{
    internal static Task Drop(NativeDragBridge bridge,InputRouter router,Guid peer,Guid offer,string folder,IReadOnlyDictionary<string,byte[]?> expected,bool captureFeedback=false) => WithFolder(folder,(handle,root,ct) =>
    {
        AutomationElement? view=null;
        Wait(() => (view=root.FindFirst(TreeScope.Descendants,new PropertyCondition(AutomationElement.ClassNameProperty,"UIItemsView")))!=null,ct);
        var bounds=view!.Current.BoundingRectangle;
        int x=(int)(bounds.Left+bounds.Width/2),y=(int)(bounds.Top+bounds.Height/2);
        RunDrop(bridge,router,peer,offer,folder,expected,handle,x,y,ct,captureFeedback:captureFeedback);
    });

    internal static void RunDrop(NativeDragBridge bridge,InputRouter router,Guid peer,Guid offer,string folder,IReadOnlyDictionary<string,byte[]?> expected,
        nint handle,int x,int y,CancellationToken ct,bool desktop=false,bool desktopAgent=false,bool captureFeedback=false)
    {
        router.Accept(peer,new ControlMessage{Kind="enter",X=x-router.Left,Y=y-router.Top});
        Wait(()=>NativeMethods.GetCursorPos(out var p)&&Math.Abs(p.X-x)<=1&&Math.Abs(p.Y-y)<=1,ct);
        EnsureWindow(handle,desktop);
        if(NativeDragBridge.SystemLeftDown)throw new IOException("Native button was held before remote Explorer drop");
        using var heartbeat=new System.Threading.Timer(_=>router.Accept(peer,new ControlMessage{Kind="keepalive"}),null,0,250);
        var prepared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copied=new TaskCompletionSource<NativeCopyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation=desktopAgent
            ?bridge.BeginDesktopDragAsync(peer,offer,prepared,commit.Task,started,ct,result=>copied.TrySetResult(result))
            :bridge.BeginRemoteDragAsync(peer,offer,prepared,commit.Task,started,ct,copyCompleted:result=>copied.TrySetResult(result));
        try
        {
            prepared.Task.WaitAsync(ct).GetAwaiter().GetResult();commit.TrySetResult();
            started.Task.WaitAsync(ct).GetAwaiter().GetResult();
            router.Accept(peer,new ControlMessage{Kind="move",X=x+4-router.Left,Y=y-router.Top});
            Wait(()=>NativeMethods.GetCursorPos(out var p)&&Math.Abs(p.X-x-4)<=1&&Math.Abs(p.Y-y)<=1,ct);
            EnsureWindow(handle,desktop);
            if(captureFeedback)FeedbackVisualSmoke.Capture(desktop?"actual-desktop":"actual-explorer",x+4,y);
            bridge.UpdateRemoteButton(false);
            if(!operation.WaitAsync(ct).GetAwaiter().GetResult())throw new IOException("Real Explorer rejected the native drop");
            var result=copied.Task.WaitAsync(ct).GetAwaiter().GetResult();
            if(!result.Succeeded)throw new IOException($"Real Explorer extraction failed: 0x{result.HResult:X8}, effect={result.Effect}");
            Wait(() =>
            {
                foreach(var item in expected)
                {
                    string path=Path.Combine(folder,item.Key);
                    if(item.Value==null){if(!Directory.Exists(path))return false;}
                    else
                    {
                        try{if(!File.Exists(path)||!File.ReadAllBytes(path).AsSpan().SequenceEqual(item.Value))return false;}
                        catch(IOException){return false;}
                    }
                }
                return true;
            },ct);
            if(NativeDragBridge.SystemLeftDown)throw new IOException("Remote Explorer drop left a native button held");
            Console.WriteLine("PASS real Explorer accepts remote native drop without a native press; async copy writes exact files and directories");
            Console.WriteLine($"PASS native extraction completion received; asynchronous={result.Asynchronous}");
        }
        finally
        {
            bridge.CancelRemoteDrag();
            try{operation.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();}catch(OperationCanceledException){}
        }
    }

    internal static Task Run(string file,Func<NativeMethods.Point,CancellationToken,Task> captureFile,Action? cancelNative=null)
        =>WithFolder(Path.GetDirectoryName(file)!, (handle,root,ct)=>RunSource(file,captureFile,cancelNative,handle,root,ct));

    internal static void RunSource(string file,Func<NativeMethods.Point,CancellationToken,Task> captureFile,Action? cancelNative,
        nint handle,AutomationElement root,CancellationToken ct,bool desktop=false,NativeMethods.Point? dropPoint=null,Action? observePress=null)
    {
        string folder=Path.GetDirectoryName(file)!;
        byte[] before=File.ReadAllBytes(file);
        bool pressed=false;
        try
        {
            AutomationElement? item=null;
            while(item==null)
            {
                ct.ThrowIfCancellationRequested();
                var matches=root.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.ListItem));
                foreach(AutomationElement element in matches)
                {
                    if(element.Current.Name.StartsWith(Path.GetFileNameWithoutExtension(file),StringComparison.Ordinal)
                        &&!element.Current.IsOffscreen&&!element.Current.BoundingRectangle.IsEmpty)
                    {item=element;break;}
                }
                if(item==null)Thread.Sleep(25);
            }
            var bounds=item.Current.BoundingRectangle;
            var source=new NativeMethods.Point{X=(int)(bounds.Left+Math.Min(bounds.Width/2,100)),Y=(int)(bounds.Top+bounds.Height/2)};
            NativeMethods.MoveCursor(source.X,source.Y);
            Wait(()=>NativeMethods.GetCursorPos(out var p)&&Math.Abs(p.X-source.X)<=1&&Math.Abs(p.Y-source.Y)<=1,ct);
            EnsureWindow(handle,desktop);
            if(NativeDragBridge.SystemLeftDown)throw new IOException("Mouse was held before Explorer smoke");
            observePress?.Invoke();
            NativeMethods.InjectMouse(0,0,2);pressed=true;
            Wait(()=>NativeDragBridge.SystemLeftDown,ct);
            NativeMethods.GetCursorPos(out var pressPoint);
            uint explorerThread=NativeMethods.GetWindowThreadProcessId(desktop?WindowFromPoint(pressPoint):handle,out _);
            Wait(()=>Capture(explorerThread)!=0,ct);
            nint pressCapture=Capture(explorerThread);
            Console.WriteLine("Explorer press capture="+AutomationElement.FromHandle(pressCapture).Current.ClassName);
            NativeMethods.MoveCursor(source.X+24,source.Y);
            Wait(()=>NativeMethods.GetCursorPos(out var p)&&Math.Abs(p.X-source.X-24)<=1,ct);
            Wait(()=>Capture(explorerThread)!=0&&Capture(explorerThread)!=pressCapture,ct);
            Console.WriteLine("Explorer drag capture="+AutomationElement.FromHandle(Capture(explorerThread)).Current.ClassName);
            NativeMethods.GetCursorPos(out var anchor);
            captureFile(anchor,ct).GetAwaiter().GetResult();
            if(!NativeDragBridge.SystemLeftDown||Capture(explorerThread)==0)
                throw new IOException("Capturing files ended the real Explorer source drag");
            if(cancelNative!=null)
            {
                cancelNative();
                Wait(()=>Capture(explorerThread)==0,ct);
                if((NativeMethods.GetAsyncKeyState(0x1B)&0x8000)!=0)
                    throw new IOException("Native source cancellation changed global Escape state");
                // Only the fixture's own synthetic press needs a matching UP.
                // The native cancellation above did not inject a key or click.
                NativeMethods.InjectMouse(0,0,4);pressed=false;
                if(!File.ReadAllBytes(file).AsSpan().SequenceEqual(before)||(!desktop&&Directory.GetFileSystemEntries(folder).Length!=1))
                    throw new IOException("Cancelling the bound Explorer source changed its file");
                Console.WriteLine("PASS original Explorer native drag cancels through its own capture window without global Escape or a desktop click");
                return;
            }
            var destination=dropPoint??source;
            NativeMethods.MoveCursor(destination.X,destination.Y);
            Wait(()=>NativeMethods.GetCursorPos(out var p)&&Math.Abs(p.X-destination.X)<=1&&Math.Abs(p.Y-destination.Y)<=1,ct);
            EnsureWindow(handle,desktop);
            NativeMethods.InjectMouse(0,0,4);pressed=false;
            Wait(()=>!NativeDragBridge.SystemLeftDown&&Capture(explorerThread)==0,ct);
            if(!File.ReadAllBytes(file).AsSpan().SequenceEqual(before)||(!desktop&&Directory.GetFileSystemEntries(folder).Length!=1))
                throw new IOException("Returning to Explorer changed or duplicated the source");
            Console.WriteLine("PASS real Explorer preserves its original drag through capture and accepts release after returning; source unchanged");
        }
        finally
        {
            if(pressed)
            {
                NativeMethods.InjectKey(0x1B,0,false,false);NativeMethods.InjectKey(0x1B,0,true,false);
                NativeMethods.InjectMouse(0,0,4);
            }
        }
    }

    private static Task WithFolder(string folder,Action<nint,AutomationElement,CancellationToken> action) => Task.Run(() =>
    {
        if(!Path.GetFileName(folder).StartsWith("NekoBridge-ExplorerSmoke-",StringComparison.Ordinal))
            throw new InvalidOperationException("Explorer smoke requires its own temporary folder");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("13709620-C279-11CE-A49E-444553540000"),true)!)!;
        dynamic? ownWindow=null;
        NativeMethods.GetCursorPos(out var original);
        try
        {
            shell.Open(folder);
            while(ownWindow==null)
            {
                timeout.Token.ThrowIfCancellationRequested();
                dynamic windows=shell.Windows();
                try
                {
                    for(int i=0;i<(int)windows.Count;i++)
                    {
                        dynamic candidate=windows.Item(i);
                        bool keep=false;
                        try
                        {
                            string url=candidate.LocationURL;
                            if(Uri.TryCreate(url,UriKind.Absolute,out var uri)&&uri.IsFile
                                &&string.Equals(Path.TrimEndingDirectorySeparator(uri.LocalPath),folder,StringComparison.OrdinalIgnoreCase))
                            {ownWindow=candidate;keep=true;break;}
                        }
                        finally{if(!keep)Marshal.ReleaseComObject(candidate);}
                    }
                }
                finally{Marshal.ReleaseComObject(windows);}
                if(ownWindow==null)Thread.Sleep(25);
            }
            nint handle=new IntPtr((long)ownWindow.HWND);
            SetForegroundWindow(handle);
            var root=AutomationElement.FromHandle(handle);
            action(handle,root,timeout.Token);
        }
        finally
        {
            if(ownWindow!=null){ownWindow.Quit();Marshal.ReleaseComObject(ownWindow);}
            Marshal.ReleaseComObject(shell);
            NativeMethods.MoveCursor(original.X,original.Y);
        }
    });

    private static void Wait(Func<bool> condition,CancellationToken ct)
    {while(!condition()){ct.ThrowIfCancellationRequested();Thread.Sleep(10);}}
    private static void EnsureWindow(nint expected,bool desktop=false)
    {
        if(!NativeMethods.GetCursorPos(out var point))throw new IOException("Cannot inspect native test pointer");
        nint actual=GetAncestor(WindowFromPoint(point),2);
        if(actual==expected)return;
        if(desktop)
        {
            NativeMethods.GetWindowThreadProcessId(expected,out uint shell);
            NativeMethods.GetWindowThreadProcessId(actual,out uint owner);
            string name=AutomationElement.FromHandle(actual).Current.ClassName;
            if(shell==owner&&name is "Progman" or "WorkerW")return;
        }
        throw new IOException("Own Explorer fixture is occluded; refusing mouse input");
    }
    private static nint Capture(uint thread)
    {
        var info=new NativeMethods.GuiThreadInfo{Size=Marshal.SizeOf<NativeMethods.GuiThreadInfo>()};
        if(!NativeMethods.GetGUIThreadInfo(thread,ref info))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return info.Capture;
    }
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativeMethods.Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window,uint flags);
}

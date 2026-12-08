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
using Forms=System.Windows.Forms;

internal static class DesktopSourceSmoke
{
    internal static Task Check()=>WithDesktop((hwnd,view,ct)=>
    {
        string desktopPath=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string name="NekoBridge-DesktopSmoke-"+Guid.NewGuid().ToString("N");
        string file=Path.GetFullPath(Path.Combine(desktopPath,name+".txt"));
        if(!string.Equals(Path.GetDirectoryName(file),Path.GetFullPath(desktopPath),StringComparison.OrdinalIgnoreCase))
            throw new IOException("Desktop fixture escaped its explicit desktop directory");
        using var bridge=new NativeDragBridge(Console.WriteLine);
        bool created=false;
        try
        {
            File.WriteAllText(file,"NekoBridge desktop source integrity fixture");created=true;
            var initial=FindOwnIcon().Current.BoundingRectangle;
            Guid session=Guid.NewGuid(),controller=Guid.NewGuid();
            async Task Capture(NativeMethods.Point point,CancellationToken token)
            {
                var paths=await bridge.CaptureAtEdgeAsync(point.X,point.Y,token);
                if(paths.Count!=1||!string.Equals(Path.GetFullPath(paths[0]),file,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Native desktop capture returned another file");
                bridge.BindSource(session,controller);
            }
            ExplorerSmoke.RunSource(file,Capture,()=>bridge.EndSourceAsync(session,controller,false,ct).GetAwaiter().GetResult(),hwnd,view,ct,desktop:true,observePress:bridge.ObserveSourcePress);
            var cancelled=FindOwnIcon().Current.BoundingRectangle;
            if(Math.Abs(cancelled.Left-initial.Left)>1||Math.Abs(cancelled.Top-initial.Top)>1)
                throw new IOException("Cancelling the original desktop drag moved its source icon");
            Console.WriteLine("PASS actual Windows desktop source cancellation preserves the original icon position and file contents");

            var destination=EmptyPosition(view);
            // The fixture starts two independent drags on the same icon. Keep
            // its second press outside Windows' double-click recognition.
            Thread.Sleep(checked((int)GetDoubleClickTime()+1));
            ct.ThrowIfCancellationRequested();
            session=Guid.NewGuid();
            ExplorerSmoke.RunSource(file,Capture,null,hwnd,view,ct,desktop:true,dropPoint:destination,observePress:bridge.ObserveSourcePress);
            bridge.EndSource(session,controller,true);
            var moved=FindOwnIcon().Current.BoundingRectangle;
            while(Math.Abs(moved.Left-initial.Left)<=1&&Math.Abs(moved.Top-initial.Top)<=1)
            {
                ct.ThrowIfCancellationRequested();Thread.Sleep(15);moved=FindOwnIcon().Current.BoundingRectangle;
            }
            if(!File.Exists(file))throw new IOException("Returning to the real desktop removed the source file");
            Console.WriteLine("PASS actual Windows desktop original drag resumes after capture and moves only the temporary icon to its native release position");

            AutomationElement FindOwnIcon()
            {
                while(true)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach(AutomationElement item in view.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.ListItem)))
                    {
                        if(item.Current.Name.StartsWith(name,StringComparison.Ordinal)&&!item.Current.IsOffscreen&&!item.Current.BoundingRectangle.IsEmpty)return item;
                    }
                    Thread.Sleep(20);
                }
            }
        }
        finally
        {
            if(created)File.Delete(file);
        }
    });

    internal static Task Target(NativeDragBridge bridge,InputRouter router,Guid peer,Guid offer,string ownDirectory,
        IReadOnlyDictionary<string,byte[]?> expected,bool desktopAgent,bool captureFeedback=false)=>WithDesktop((hwnd,view,ct)=>
    {
        string desktopPath=Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        if(!ownDirectory.StartsWith("NekoBridge-DesktopTarget-",StringComparison.Ordinal)||Path.GetFileName(ownDirectory)!=ownDirectory)
            throw new IOException("Desktop target requires its own unique directory name");
        string destination=Path.GetFullPath(Path.Combine(desktopPath,ownDirectory));
        if(!string.Equals(Path.GetDirectoryName(destination),desktopPath,StringComparison.OrdinalIgnoreCase)
            ||Directory.Exists(destination)||File.Exists(destination))throw new IOException("Desktop target path is not an unused fixture directory");
        foreach(string relative in expected.Keys)
            if(relative!=ownDirectory&&!relative.StartsWith(ownDirectory+"/",StringComparison.Ordinal))
                throw new IOException("Desktop target manifest escaped its fixture directory");
        try
        {
            var point=EmptyPosition(view);
            ExplorerSmoke.RunDrop(bridge,router,peer,offer,desktopPath,expected,hwnd,point.X,point.Y,ct,desktop:true,desktopAgent:desktopAgent,captureFeedback:captureFeedback);
            Console.WriteLine($"PASS actual Windows desktop accepts paired file/folder drop and exact content; separateAgent={desktopAgent}");
        }
        finally{if(Directory.Exists(destination))Directory.Delete(destination,true);}
    });

    private static NativeMethods.Point EmptyPosition(AutomationElement view)
    {
        var occupied=new List<System.Windows.Rect>();
        foreach(AutomationElement item in view.FindAll(TreeScope.Descendants,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.ListItem)))
        {
            var bounds=item.Current.BoundingRectangle;
            if(!bounds.IsEmpty){bounds.Inflate(40,40);occupied.Add(bounds);}
        }
        if(occupied.Count==0)throw new IOException("Desktop icon bounds are unavailable; refusing an unverified drop point");
        var screen=Forms.Screen.PrimaryScreen!.Bounds;
        for(int y=screen.Bottom-140;y>screen.Top+100;y-=110)
            for(int x=screen.Right-140;x>screen.Left+100;x-=110)
                if(!occupied.Exists(rect=>rect.Contains(new System.Windows.Point(x,y))))return new NativeMethods.Point{X=x,Y=y};
        throw new IOException("No empty desktop position is available for the temporary fixture");
    }

    private static Task WithDesktop(Action<nint,AutomationElement,CancellationToken> action)=>Task.Run(()=>
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        NativeMethods.GetCursorPos(out var originalPointer);
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("13709620-C279-11CE-A49E-444553540000"),true)!)!;
        dynamic windows=shell.Windows();dynamic? desktop=null;
        bool minimized=false;
        try
        {
            object location=0,rootLocation=Type.Missing;int hwnd=0;
            desktop=windows.FindWindowSW(ref location,ref rootLocation,8,out hwnd,1);
            if(desktop==null||hwnd==0)throw new IOException("No actual Explorer desktop view was found");
            AutomationElement? view=null;
            NativeMethods.GetWindowThreadProcessId(new IntPtr(hwnd),out uint shellPid);
            EnumWindows((candidate,_)=>
            {
                NativeMethods.GetWindowThreadProcessId(candidate,out uint candidatePid);
                if(candidatePid!=shellPid)return true;
                nint defView=FindWindowEx(candidate,0,"SHELLDLL_DefView",null);
                nint iconView=defView==0?0:FindWindowEx(defView,0,"SysListView32",null);
                if(iconView==0)return true;
                view=AutomationElement.FromHandle(iconView);return false;
            },0);
            if(view==null)throw new IOException("No native desktop icon view was found");
            shell.MinimizeAll();minimized=true;
            action(new IntPtr(hwnd),view,timeout.Token);
        }
        finally
        {
            if(minimized)shell.UndoMinimizeAll();
            if(desktop!=null)Marshal.ReleaseComObject(desktop);
            Marshal.ReleaseComObject(windows);Marshal.ReleaseComObject(shell);
            NativeMethods.MoveCursor(originalPointer.X,originalPointer.Y);
        }
    });
    private delegate bool WindowCallback(nint window,nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback,nint parameter);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint FindWindowEx(nint parent,nint after,string className,string? name);
}

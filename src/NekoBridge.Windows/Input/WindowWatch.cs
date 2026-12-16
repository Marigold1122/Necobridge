using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using Forms=System.Windows.Forms;

namespace NekoBridge.Windows.Input;

// Run WinEvent and window queries away from the input and WPF threads. Coordinates
// are transient hit-test arguments only, never part of an event or report.
internal sealed class WindowWatch : IDisposable
{
    internal const string Legend="窗口：命中是按下位置的异步查询，不保证实际收件窗口。T=置顶 L=分层 X=透明样式 N=不激活 D=禁用；样式和焦点不一致仅为线索。延迟检查可能被下一次点击打断。";
    private readonly record struct Click(long At,int X,int Y,bool Left);
    private readonly record struct Follow(long At,nint Target,nint Before,int Id,bool Left);
    private readonly Channel<Click> _clicks=Channel.CreateBounded<Click>(64);
    private readonly Dictionary<uint,(long At,string Name)> _names=new();
    private readonly Action<long,string,string> _emit;
    private readonly Thread _thread;
    private readonly EventProc _callback;
    private volatile bool _stop;
    private int _dropped,_id;
    private string? _previous;
    private Follow? _pending;
    private long _sampleAt,_lastSwitch,_lastReport;
    private nint _previousFront,_olderFront;
    private int _bounces;
    private readonly Queue<(long At,nint Target)> _misses=new();
    private static long Now=>Environment.TickCount64;
    internal string Status {get;private set;}="starting";
    internal WindowWatch(Action<long,string,string> emit)
    {
        _emit=emit;_callback=Event;
        _thread=new Thread(Run){IsBackground=true,Name="Input window observations"};
        _thread.SetApartmentState(ApartmentState.STA);_thread.Start();
    }
    internal void Press(int x,int y,bool left)
    {
        if(!_clicks.Writer.TryWrite(new(Now,x,y,left)))Interlocked.Increment(ref _dropped);
    }
    private void Run()
    {
        var hooks=new List<nint>();
        try
        {
            // Low-level mouse points are in per-monitor screen coordinates.
            if(OperatingSystem.IsWindowsVersionAtLeast(10,0,14393))SetThreadDpiAwarenessContext(-3);
            using var timer=new Forms.Timer{Interval=30};
            timer.Tick+=(_,_)=>{
                if(_stop){Forms.Application.ExitThread();return;}
                try{Tick();}catch(Exception){Interlocked.Increment(ref _dropped);}
            };
            foreach(var range in new (uint First,uint Last)[]{(3,3),(8,9),(0x8005,0x8005)})
            {
                nint h=SetWinEventHook(range.First,range.Last,0,_callback,0,0,0);
                if(h!=0)hooks.Add(h);
            }
            Status=$"WinEvent={hooks.Count}/3";
            _emit(Now,"窗口监听",Status);
            timer.Start();Forms.Application.Run();
        }
        catch(Exception ex){Status="不可用:"+ex.GetType().Name;_emit(Now,"窗口监听",Status);}
        finally{foreach(var h in hooks)UnhookWinEvent(h);GC.KeepAlive(_callback);}
    }
    private void Event(nint hook,uint kind,nint hwnd,int obj,int child,uint tid,uint time)
    {
        if(_stop||hwnd==0)return;
        try
        {
            long now=Now;
            string eventName=kind switch{3=>"前台",8=>"捕获开始",9=>"捕获结束",_=>"焦点"};
            _emit(now,eventName,$"{Describe(hwnd)} 事件延迟={unchecked((uint)now-time)}ms");
            if(kind!=3||hwnd==_previousFront)return;
            _bounces=hwnd==_olderFront&&now-_lastSwitch<=700?_bounces+1:0;
            if(_bounces==4)_emit(now,"焦点预警",$"两窗口快速反复切换 {Describe(_previousFront)} ↔ {Describe(hwnd)}");
            _olderFront=_previousFront;_previousFront=hwnd;_lastSwitch=now;
        }
        catch(Exception){Interlocked.Increment(ref _dropped);}
    }
    private string Describe(nint hwnd)
    {
        if(hwnd==0)return "-";
        GetWindowThreadProcessId(hwnd,out uint pid);
        if(pid==0)return $"已失效#{hwnd:X}";
        if(!_names.TryGetValue(pid,out var entry)||Now-entry.At>10000)
        {
            string name="?";
            try{using var p=Process.GetProcessById((int)pid);name=p.ProcessName.Replace('\r','_').Replace('\n','_');}
            catch(Exception){ /* Process may exit or deny access. Keep PID and window. */ }
            if(_names.Count>=128)_names.Clear();
            _names[pid]=entry=(Now,name);
        }
        return $"{entry.Name}:{pid}#{hwnd:X}";
    }
    private static string Styles(nint h)
    {
        if(h==0)return "?";
        long ex=GetWindowLongPtrW(h,-20).ToInt64();
        return ((ex&8)!=0?"T":"")+((ex&0x80000)!=0?"L":"")+((ex&32)!=0?"X":"")+
            ((ex&0x8000000)!=0?"N":"")+(!IsWindowEnabled(h)?"D":"");
    }
    private static string Held()
    {
        string keys="";
        if(GetAsyncKeyState(0x11)<0)keys+="Ctrl ";
        if(GetAsyncKeyState(0x12)<0)keys+="Alt ";
        if(GetAsyncKeyState(0x10)<0)keys+="Shift ";
        if(GetAsyncKeyState(0x5B)<0||GetAsyncKeyState(0x5C)<0)keys+="Win ";
        if(GetAsyncKeyState(4)<0)keys+="Middle ";
        if(GetAsyncKeyState(5)<0)keys+="X1 ";
        if(GetAsyncKeyState(6)<0)keys+="X2 ";
        return keys.Length==0?"-":keys.TrimEnd();
    }
    private string State(nint front)
    {
        var g=new Gui{Size=Marshal.SizeOf<Gui>()};
        string gui=GetGUIThreadInfo(0,ref g)?$"焦点={Describe(g.Focus)} 捕获={Describe(g.Capture)} GUI=0x{g.Flags:X}":"GUI未知";
        return $"前台={Describe(front)} {gui} 辅助键={Held()}";
    }
    private void Tick()
    {
        long now=Now;
        int lost=Interlocked.Exchange(ref _dropped,0);
        if(lost>0)_emit(now,"窗口监听",$"丢弃或查询失败={lost}");
        for(int i=0;i<16&&_clicks.Reader.TryRead(out var c);i++)
        {
            now=Now;
            var child=WindowFromPoint(new Point{X=c.X,Y=c.Y});
            var target=GetAncestor(child,2);var front=GetForegroundWindow();
            int id=++_id;
            _emit(now,"点击命中",$"#{id} {(c.Left?"L":"R")} 延迟={now-c.At}ms 子={Describe(child)}[{Styles(child)}] 根={Describe(target)}[{Styles(target)}] {State(front)}");
            _pending=new(c.At,target,front,id,c.Left);
        }
        if(_pending is {} p&&now-p.At>=180)
        {
            _pending=null;var front=GetForegroundWindow();
            bool mismatch=p.Target!=0&&front!=0&&front!=p.Target;
            _emit(now,"点击后",$"#{p.Id} +{now-p.At}ms {(mismatch?"前台与命中不同":"")} {State(front)}");
            if(p.Left&&mismatch&&front==p.Before&&now-p.At<500)
            {
                _misses.Enqueue((now,p.Target));
                while(_misses.Count>0&&now-_misses.Peek().At>6000)_misses.Dequeue();
                if(_misses.Count>=4)
                {
                    if(System.Linq.Enumerable.Any(_misses,m=>m.Target!=p.Target))
                        _emit(now,"焦点预警",$"多窗口点击后前台仍为 {Describe(front)}");
                    _misses.Dequeue();
                }
            }
            else _misses.Clear();
        }
        if(now<_sampleAt)return;
        _sampleAt=now+120;
        var state=State(GetForegroundWindow());
        if(state!=_previous||now-_lastReport>=10000){_lastReport=now;_previous=state;_emit(now,"窗口状态",state);}
    }
    public void Dispose(){_stop=true;_thread.Join(600);}
    private delegate void EventProc(nint hook,uint kind,nint hwnd,int obj,int child,uint tid,uint time);
    [StructLayout(LayoutKind.Sequential)] private struct Point{internal int X,Y;}
    [StructLayout(LayoutKind.Sequential)] private struct Gui{internal int Size,Flags;internal nint Active,Focus,Capture,Menu,Move,Caret;internal int L,T,R,B;}
    [DllImport("user32")]private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")]private static extern nint SetWinEventHook(uint first,uint last,nint module,EventProc proc,uint pid,uint tid,uint flags);
    [DllImport("user32")]private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")]private static extern bool GetGUIThreadInfo(uint thread,ref Gui info);
    [DllImport("user32")]private static extern nint GetForegroundWindow();
    [DllImport("user32")]private static extern nint WindowFromPoint(Point p);
    [DllImport("user32")]private static extern nint GetAncestor(nint hwnd,uint flags);
    [DllImport("user32")]private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32")]private static extern nint GetWindowLongPtrW(nint hwnd,int index);
    [DllImport("user32")]private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32")]private static extern short GetAsyncKeyState(int key);
}

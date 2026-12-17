using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.Input;

// Do not enqueue ControlMessage/PhysicalInput: they can contain keys, positions or file metadata.
internal readonly record struct InputTrace(long Time,string Stage,int Button=0,bool Up=false,long Sequence=0,string Source="",int Result=0);

// Fixed counters only: no sequence of typed letters. Emit a summary only after a burst.
internal sealed class RepeatCounter
{
    private int _downs,_ups;
    private bool _burst;
    private long _start,_firstSeq;
    internal string? Update(long now,bool up,long seq,string label)
    {
        if(now-_start>1000||now<_start){_downs=_ups=0;}
        if(up)
        {
            if(_downs>0)_ups++;
            if(!_burst)return null;
            _burst=false;return label+" 重复后首次松开";
        }
        if(_downs==0){_start=now;_firstSeq=seq;}
        if(++_downs<6)return null;
        string result=$"{label} {now-_start}ms 内按下=6 期间松开={_ups}";
        if(seq>0)result+=$" seq={_firstSeq}..{seq}";
        _downs=_ups=0;_burst=true;
        return result;
    }
}

// Only sanitized operations leave the producer. Never retain a bare letter or scan code.
internal sealed class MacroWatch
{
    private readonly Dictionary<(string,string),Queue<long>> _bursts=new();
    internal static string? Name(int key,bool ctrl=false)=>key switch
    {
        0x2E=>"Delete",0x11=>"Ctrl",0xA2=>"LCtrl",0xA3=>"RCtrl",
        0x10=>"Shift",0xA0=>"LShift",0xA1=>"RShift",0x12=>"Alt",0xA4=>"LAlt",0xA5=>"RAlt",
        0x5B=>"LWin",0x5C=>"RWin",0x43 when ctrl=>"复制",0x56 when ctrl=>"粘贴",0x41 when ctrl=>"全选",_=>null
    };
    internal string? Observe(InputTrace e)
    {
        // One observation per action per endpoint, not one per pipeline stage.
        if(e.Up||e.Stage is not ("key-local" or "key-injected" or "key-remote")||
           e.Source is not ("Delete" or "复制" or "粘贴" or "全选"))return null;
        var key=(e.Stage,e.Source);
        if(!_bursts.TryGetValue(key,out var times))_bursts[key]=times=new();
        while(times.Count>0&&e.Time-times.Peek()>1000)times.Dequeue();
        times.Enqueue(e.Time);
        if(times.Count<6)return null;
        times.Clear();return e.Source+" 1秒内至少6次（可能长按或宏重复）";
    }
}

internal sealed class ButtonWatch
{
    private readonly Dictionary<string,bool> _press=new();
    private readonly Queue<long> _rawDown=new();
    private long _lastObserved=-10000;
    private long? _released,_held;
    private long _firstBlocked;
    private int _blocked,_samples;
    private bool _stuck,_reportedHold;

    internal string? Observe(InputTrace e)
    {
        if(!e.Up&&e.Stage=="observed"){_rawDown.Clear();_lastObserved=e.Time;}
        if(!e.Up&&e.Stage=="raw"&&e.Time-_lastObserved>100)
        {
            _rawDown.Enqueue(e.Time);
            while(_rawDown.Count>3)_rawDown.Dequeue();
        }
        if(e.Stage!="hook")return null;
        if(!e.Up)
        {
            _released=null;_samples=0;
            _press[e.Source]=e.Result!=0;
            return null;
        }
        _released=e.Time;_samples=0;
        if(!_press.Remove(e.Source,out bool blocked))return null;
        if(!blocked||e.Result==0)_blocked=0;
        if(blocked!=(e.Result!=0))return "按松拦截不一致";
        // Right clicks are routinely intercepted in pairs by radial menus.
        if(e.Button!=1||!blocked)return null;
        if(_blocked==0||e.Time-_firstBlocked>4000){_firstBlocked=e.Time;_blocked=0;}
        if(++_blocked<3)return null;
        _blocked=0;return "连续三次左键疑似被拦截";
    }

    internal string? Sample(long now,bool down)
    {
        if(_rawDown.Count==3&&now-_rawDown.Peek()<=5000&&now-_rawDown.Last()>=400)
        { _rawDown.Clear();return "多次原始输入未见低级事件"; }
        if(!down)
        {
            _held=_released=null;_reportedHold=false;_samples=0;
            if(_stuck){_stuck=false;return "按住状态恢复";}
            return null;
        }
        _held??=now;
        if(!_stuck&&_released.HasValue&&++_samples>=3&&now-_released>=500)
        { _stuck=true;return "已松开但系统仍按住"; }
        if(!_stuck&&!_reportedHold&&now-_held>=30000)
        { _reportedHold=true;return "持续按住30秒（可能拖动）"; }
        return null;
    }
}

internal sealed class InputDiagnostics : IDisposable
{
    internal static string DirectoryPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NekoBridge","InputDiagnostics");
    private readonly Channel<InputTrace> _events=Channel.CreateBounded<InputTrace>(new BoundedChannelOptions(2048){SingleReader=true});
    private readonly Queue<InputTrace> _history=new();
    private readonly MacroWatch _macros=new();
    private readonly ButtonWatch[] _buttons={new(),new()};
    private readonly Dictionary<string,long> _cooldowns=new();
    private readonly Action<string> _log;
    private readonly string _directory;
    private readonly Func<string> _route;
    private readonly CancellationTokenSource _stop=new();
    private readonly Task _worker;
    private readonly WindowWatch? _windows;
    internal void Press(int x,int y,bool left)=>_windows?.Press(x,y,left);
    private void WindowEvent(long at,string stage,string detail)
    {
        if(!_events.Writer.TryWrite(new(at,stage,Source:detail)))Interlocked.Increment(ref _lost);
    }
    private int _lost,_activity,_manual;
    private long? _deleteSince;
    private long _mark,_until,_lastSave,_lastKey=-1,_captureSince,_busySince;
    private string? _path,_lastState,_initialProcesses;
    private DateTimeOffset _markedAt;
    private bool _dirty;
    private nint _capture;
    private bool _trimmed,_busyReported,_captureReported;
    private readonly List<InputTrace> _markers=new();
    private static long Now=>Environment.TickCount64;

    internal InputDiagnostics(string directory,Func<string> route,Action<string> log,bool start=true)
    {
        _directory=directory;_route=route;_log=log;
        if(start)_windows=new WindowWatch(WindowEvent);
        _worker=start?Task.Run(Run):Task.CompletedTask;
    }
    private int _shortcut=DefaultShortcut;
    internal const int DefaultShortcut=(3<<8)|0x77;
    internal void SetShortcut(uint modifiers,uint key)=>Volatile.Write(ref _shortcut,(int)((modifiers<<8)|key));
    internal bool IsMark(int key,HashSet<int> held)
    {
        int shortcut=Volatile.Read(ref _shortcut);
        if(key!=(shortcut&255))return false;
        int modifiers=0;
        if(held.Contains(0xA4)||held.Contains(0xA5)||held.Contains(0x12))modifiers|=1;
        if(held.Contains(0xA2)||held.Contains(0xA3)||held.Contains(0x11))modifiers|=2;
        if(held.Contains(0xA0)||held.Contains(0xA1)||held.Contains(0x10))modifiers|=4;
        if(held.Contains(0x5B)||held.Contains(0x5C))modifiers|=8;
        return modifiers==(shortcut>>8);
    }
    internal void KeyActivity()=>Interlocked.Exchange(ref _activity,1);
    internal void Mark()=>Interlocked.Exchange(ref _manual,1);
    internal void Record(string stage,int button=0,bool up=false,long seq=0,string source="",int result=0)
    {
        if(!_events.Writer.TryWrite(new(Now,stage,button,up,seq,source,result)))Interlocked.Increment(ref _lost);
    }
    private readonly Dictionary<(string,int),RepeatCounter> _repeats=new();
    private readonly Dictionary<nint,string> _devices=new(); // raw input thread only
    private string DeviceLabel(nint device)
    {
        if(device==0)return "unknown";
        if(_devices.TryGetValue(device,out var label))return label;
        if(_devices.Count>=32)return "other";
        return _devices[device]="D"+(_devices.Count+1);
    }
    internal void RawKey(nint device,int key,bool up)
    {
        if(key is 0x41 or 0x43 or 0x56 or 0x2E||MacroWatch.Name(key)!=null)
            Key("key-raw-"+DeviceLabel(device),key,up,false);
    }
    internal void RawSide(nint device,int bit)=>Record("侧键",up:(bit&1)!=0,source:DeviceLabel(device)+(bit<8?" X1":" X2"));
    internal void Key(string stage,int key,bool up,bool ctrl,long seq=0)
    {
        if(key is 0x41 or 0x43 or 0x56 or 0x2E)
        {
            // Producers include the hook, router and async sender. No disk work in this lock.
            lock(_repeats)
            {
                var id=(stage,key);
                if(!_repeats.TryGetValue(id,out var counter))_repeats[id]=counter=new();
                string label=key switch{0x41=>"A",0x43=>"C",0x56=>"V",_=>"Delete"};
                var summary=counter.Update(Now,up,seq,label);
                if(summary!=null)Record(up?"重复松开":"重复预警",seq:up?seq:0,source:stage+" "+summary);
            }
        }
        if(MacroWatch.Name(key,ctrl) is {} name)Record(stage,up:up,seq:seq,source:name);
    }
    internal void Packet(string stage,ControlMessage m)
    {
        if(m.Kind=="key")Key("key-"+stage,m.X,(m.Flags&1)!=0,false,m.InputSequence);
        else if(m.Kind=="button"&&m.Data is 1 or 2)Record(stage,m.Data,m.Flags==1,m.InputSequence);
        else if(m.Kind is "enter" or "leave" or "yield")Record(stage,seq:m.InputSequence,source:m.Kind);
    }
    private async Task Run()
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while(await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    var gui=new NativeMethods.GuiThreadInfo{Size=Marshal.SizeOf<NativeMethods.GuiThreadInfo>()};
                    bool known=NativeMethods.GetGUIThreadInfo(0,ref gui);
                    uint pid=0;
                    if(known&&gui.Capture!=0)NativeMethods.GetWindowThreadProcessId(gui.Capture,out pid);
                    Step(Now,NativeMethods.GetAsyncKeyState(1)<0,NativeMethods.GetAsyncKeyState(2)<0,
                        known?gui.Capture:0,known?pid.ToString():"?",NativeMethods.GetSystemMetrics(23)!=0,NativeMethods.GetAsyncKeyState(0x2E)<0);
                }
                catch(Exception ex){_log($"输入诊断失败：{ex.GetType().Name}；暂停诊断，键鼠共享不受影响。");return;}
            }
        }
        catch(OperationCanceledException)when(_stop.IsCancellationRequested){}
    }
    private void Add(InputTrace e)
    {
        if(_history.Count>=8192){_history.Dequeue();_trimmed=true;}
        _history.Enqueue(e);
    }
    internal void Step(long now,bool left,bool right,nint capture,string pid,bool swapped,bool deleteDown=false)
    {
        bool mark=false;
        void Flag(string name)
        {
            var marker=new InputTrace(now,"标记",Source:name);
            _markers.Add(marker);Add(marker);mark=true;
        }
        void Alert(string? reason,string prefix="")
        {
            if(reason==null)return;
            string name=prefix+reason;
            if(_cooldowns.TryGetValue(name,out long next)&&now<next)return;
            _cooldowns[name]=now+60000;Flag(name);
        }
        while(_history.TryPeek(out var old)&&now-old.Time>180000)_history.Dequeue();
        for(int i=0;i<2048&&_events.Reader.TryRead(out var e);i++)
        {
            Add(e);
            if(e.Stage=="重复预警")Alert(e.Source.Split(' ')[1]+" 高频重复，详见重复预警");
            if(e.Stage=="左击时Delete按住")Alert(e.Stage);
            Alert(_macros.Observe(e));
            if(e.Button is 1 or 2)Alert(_buttons[e.Button-1].Observe(e),e.Button==1?"左键":"右键");
            if(e.Stage=="焦点预警")Alert("前台反复切换或多次点击未激活");
            if(e.Stage=="history-flash")Alert("剪贴板激活失败或快速失焦");
            if(e.Stage is "queue-full" or "send-error" or "inject-error" or "timeout" or "reject-owner" or "hook-error" or "receive-error")Alert(e.Stage);
        }
        if(now/1000!=_lastKey&&Interlocked.Exchange(ref _activity,0)!=0)
        { _lastKey=now/1000;Add(new(now,"键盘活动")); }
        if(deleteDown)
        {
            _deleteSince??=now;
            if(now-_deleteSince>=2000)Alert("系统 Delete 已按住至少2秒（可能正常长按）");
        }
        else _deleteSince=null;
        string route=_route();
        string state=$"L={left} R={right} swap={swapped} capturePid={pid} {route}";
        if(state!=_lastState){Add(new(now,"状态",Source:state));_lastState=state;}
        if(route!="busy"){_busySince=0;_busyReported=false;}
        else if(_busySince==0)_busySince=now;
        else if(!_busyReported&&now-_busySince>=2000){_busyReported=true;Alert("连续采样路由锁忙");}
        if(capture==0||capture!=_capture||left||right){_captureSince=now;_captureReported=false;}
        else if(!_captureReported&&now-_captureSince>=10000){_captureReported=true;Alert("双键空闲仍持续捕获");}
        _capture=capture;
        Alert(_buttons[0].Sample(now,left),"左键");Alert(_buttons[1].Sample(now,right),"右键");
        if(Interlocked.Exchange(ref _manual,0)!=0)Flag("手动");
        if(mark)
        {
            _dirty=true;
            if(_path==null)
            {
                _mark=now;_markedAt=DateTimeOffset.Now;
                _path=Path.Combine(_directory,$"input-{_markedAt:yyyyMMdd-HHmmss-fff}.txt");
                _initialProcesses=Processes();
            }
            _until=Math.Min(_mark+30000,now+15000);
        }
        if(_path==null)return;
        bool finish=now>=_until;
        if(!finish&&(!_dirty||(_lastSave!=0&&now-_lastSave<1000)))return;
        _dirty=false;_lastSave=now;
        try{Save(_path,finish);}
        catch(Exception ex){_log($"输入诊断保存失败：{ex.GetType().Name}");}
        if(finish){_path=null;_lastSave=0;_markers.Clear();}
    }
    private static string Processes()
    {
        var text=new StringBuilder();
        foreach(string name in new[]{"NekoBridge","StarPie","GameViewer","lghub_agent"})
        {
            try{foreach(var p in Process.GetProcessesByName(name))using(p)text.AppendLine($"{name} PID={p.Id}");}
            catch(Exception){text.AppendLine($"{name} 状态未知");}
        }
        return text.ToString().Trim();
    }
    private void Save(string path,bool finish)
    {
        Directory.CreateDirectory(_directory);
        var text=new StringBuilder();
        text.AppendLine($"NekoBridge {typeof(InputDiagnostics).Assembly.GetName().Version} 输入诊断 {(finish?"结束":"快照")} 首标记={_markedAt:O}");
        text.AppendLine(WindowWatch.Legend);
        text.AppendLine($"窗口监听={_windows?.Status} 点击后前台不同={_history.Count(e=>e.Stage=="点击后"&&e.Source.Contains("前台与命中不同"))}");
        foreach(var e in _history.Where(e=>e.Stage is "焦点预警" or "history-flash").TakeLast(6))text.AppendLine($"线索 {e.Time-_mark}ms {e.Source}");
        text.AppendLine($"当前 {_lastState} 队列丢弃(累计)={Volatile.Read(ref _lost)} 曾超容量={_trimmed}");
        foreach(var e in _markers)text.AppendLine($"重点 {e.Time-_mark}ms {e.Source}");
        text.AppendLine($"首标记进程：{_initialProcesses}");
        if(finish)text.AppendLine($"结束进程：{Processes()}");
        text.AppendLine("相对首个标记(ms)；+按下 -松开。hook result=1 表示下游返回非零，不能识别拦截者。routed=本程序接管；sent≠收到，injected≠目标应用响应。序号也用于移动等未记录事件。");
        foreach(var e in _history.Where(e=>e.Stage=="重复预警").TakeLast(6))text.AppendLine($"线索 {e.Time-_mark}ms {e.Source}");
        text.AppendLine("key-raw-D编号=本次运行的原始输入接口，非设备身份；unknown=来源不明。重复按下之间未见松开也可能是正常长按。各阶段独立计数，不能相加。");
        text.AppendLine("key-local=本地未标注注入 key-injected=其他注入 key-remote=远端注入成功。复制/粘贴/全选仅表示 Ctrl 组合按下，不代表操作成功。Delete 和修饰键记录按松。");
        foreach(var group in _history.Where(e=>e.Stage is "key-local" or "key-injected" or "key-remote").Where(e=>!e.Up&&e.Source is ("Delete" or "复制" or "粘贴" or "全选")).GroupBy(e=>(e.Stage,e.Source)))
            text.AppendLine($"操作 {group.Key.Stage} {group.Key.Source} 按下={group.Count()}");
        foreach(var group in _history.Where(e=>e.Button!=0).GroupBy(e=>(e.Stage,e.Button)))
            text.AppendLine($"{group.Key.Stage} {(group.Key.Button==1?"左":"右")} 按/松 {group.Count(e=>!e.Up)}/{group.Count(e=>e.Up)}");
        foreach(var e in _history.OrderBy(e=>e.Time))
        {
            text.Append($"{e.Time-_mark,8} {e.Stage} {e.Source}");
            if(e.Button!=0)text.Append($" {(e.Button==1?'L':'R')}{(e.Up?'-':'+')}");
            if(e.Stage=="侧键"||e.Stage.StartsWith("key-",StringComparison.Ordinal))text.Append(e.Up?'-':'+');
            if(e.Sequence!=0)text.Append($" seq={e.Sequence}");
            if(e.Stage=="hook")text.Append($" result={e.Result}");
            text.AppendLine();
        }
        string temp=path+".tmp";
        try
        {
            File.WriteAllText(temp,text.ToString(),Encoding.UTF8);
            File.Move(temp,path,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
        _log($"输入诊断已保存：{path}");
        try
        {
            var older=Directory.EnumerateFiles(_directory,"input-????????-??????-???.txt")
                .Where(file=>file!=path&&DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file)[6..],"yyyyMMdd-HHmmss-fff",
                    System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _));
            foreach(var old in older.OrderByDescending(x=>x,StringComparer.Ordinal).Skip(19))File.Delete(old);
        }
        catch(Exception ex){_log($"输入诊断旧报告清理失败：{ex.GetType().Name}");}
    }
    public void Dispose()
    {
        _windows?.Dispose();
        _stop.Cancel();
        try{if(_worker.Wait(500))_stop.Dispose();}
        catch(AggregateException ex){Debug.WriteLine(ex);}
    }
}

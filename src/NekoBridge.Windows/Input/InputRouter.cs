using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.Input;

internal sealed class InputRouter : IDisposable
{
    private readonly BridgeNode _node;
    private readonly Action<string> _log;
    private readonly object _gate=new();
    private readonly Channel<(Guid Peer,ControlMessage Message)> _outbox=Channel.CreateBounded<(Guid,ControlMessage)>(new BoundedChannelOptions(512){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
    private readonly CancellationTokenSource _stop=new();
    private readonly InputHooks _hooks;
    private readonly InputDiagnostics? _trace;
    internal void SetDiagnosticShortcut(uint modifiers,uint key)=>_trace?.SetShortcut(modifiers,key);
    internal void HistoryEvent(string reason,bool alert)=>_trace?.Record(alert?"history-flash":"history",source:reason);
    private string InputState()
    {
        if(!Monitor.TryEnter(_gate))return "busy";
        try
        {
            var role=_paused?"paused":_active!=_node.LocalId?"controller":_owner!=Guid.Empty?"receiver":"local";
            return $"role={role} physicalLR={_physicalButtons.Contains(1)}/{_physicalButtons.Contains(2)} receivedLR={_receivedButtons.Contains(1)}/{_receivedButtons.Contains(2)} drag={_fileDragId!=Guid.Empty} parked={_parkController!=Guid.Empty}";
        }
        finally{Monitor.Exit(_gate);}
    }
    private readonly System.Threading.Timer _timer;
    private readonly Task _sender;
    private readonly HashSet<int> _receivedKeys=new();
    private readonly HashSet<int> _receivedButtons=new();
    private readonly Dictionary<int,(int Scan,bool Extended)> _physicalKeys=new();
    private readonly HashSet<int> _physicalButtons=new();
    private long _generation;
    internal long Generation {get{lock(_gate)return _generation;}}
    private Guid[] _layout=Array.Empty<Guid>();
    private LayoutCell[] _cells=Array.Empty<LayoutCell>();
    private Guid _active;
    private Guid _owner;
    private DateTime _lastIncoming;
    private double _x,_y;
    private int _targetWidth,_targetHeight;
    private bool _leftDown;
    private bool _edgePending;
    private LayoutSide _pendingLocalEdge;
    private bool _edgeRetreated;
    private bool _dragStarting;
    private bool _dragCrossingBlocked;
    private Guid _fileDragSource;
    private Guid _fileDragId;
    private bool _fileDragSessionProtocol;
    private Guid _capturedSourceId;
    private Guid _localSourcePress;
    private bool _localSourceEnded;
    private Guid _heldSourceOwner;
    private Guid _heldSourceId;
    private bool _heldSessionSource, _heldSessionCancelPending;
    private bool _dropPending;
    private NativeMethods.Point? _localReturnPoint;
    private bool _paused;
    private bool _disposed;
    private bool _reportedReceiverReplay;
    private NativeMethods.Point? _localPointer;
    private long _inputSequence, _lastLocalInputSequence;
    private readonly Dictionary<Guid,(Guid Scope,long Sequence)> _incomingSequences=new();
    private (Guid Peer,ControlMessage Message)? _move;
    private long _lastKeepAlive;
    private readonly CursorParking _parking;
    private Guid _parkController;
    private DateTime _parkHeartbeat;
    internal event Action<Guid,Guid,int,int,bool>? EdgeCrossing;
    internal event Action<Guid,Guid,Guid>? FileDragCrossed;
    internal event Action? DragEdgeRetreated;
    internal event Action<Guid>? ActiveChanged;
    internal event Action<bool>? RemoteLeftChanged;
    internal event Action<bool>? PhysicalLeftChanged;
    internal event Action<int,int>? LocalPointerMoved;
    internal event Action<FileDragReleaseSnapshot>? FileDragReleased;
    internal event Action? CancelDragRequested;
    internal event Action<Guid,Guid>? SessionSourceHeld;
    internal event Action<Guid,Guid>? SessionSourceCancelRequested;
    internal event Action? EmergencyReturned;
    internal int Left=>NativeMethods.GetSystemMetrics(76);
    internal int Top=>NativeMethods.GetSystemMetrics(77);
    internal int Width=>Math.Max(1,NativeMethods.GetSystemMetrics(78));
    internal int Height=>Math.Max(1,NativeMethods.GetSystemMetrics(79));
    internal Guid ActiveId { get {lock(_gate)return _active;} }
    internal Guid OwnerId { get {lock(_gate)return _owner;} }
    internal bool LeftDown { get {lock(_gate)return _leftDown;} }
    internal bool Paused {get{lock(_gate)return _paused;}}
    internal string DiagnosticState=>CaptureDiagnostics().State;
    internal (Guid Session,string State,bool Available) CaptureDiagnostics()
    {
        if(!Monitor.TryEnter(_gate))return(Guid.Empty,"stateLockBusy=True",false);
        try{return(_fileDragId!=Guid.Empty?_fileDragId:_heldSourceId!=Guid.Empty?_heldSourceId:_localSourcePress,
            $"active={_active:N} owner={_owner:N} gesture={_fileDragId:N} source={_fileDragSource:N} sessionProtocol={_fileDragSessionProtocol} left={_leftDown} receivedButtons={_receivedButtons.Count} receivedKeys={_receivedKeys.Count} physicalButtons={_physicalButtons.Count} sourcePress={_localSourcePress:N} heldSource={_heldSourceId:N} dropPending={_dropPending} edgePending={_edgePending} starting={_dragStarting} paused={_paused} input={_inputSequence}",true);}
        finally{Monitor.Exit(_gate);}
    }
    internal bool EdgeRetreated {get{lock(_gate)return _edgeRetreated;}}
    internal Task Ready=>_hooks.Ready;
    internal InputRouter(BridgeNode node,Action<string> log,string? diagnostics=null)
    {
        _node=node;_log=log;_active=node.LocalId;
        _node.PeersChanged+=OnPeersChanged;
        _parking=new CursorParking(log);
        if(diagnostics!=null&&!File.Exists(Path.Combine(diagnostics,"disabled")))
            _trace=new InputDiagnostics(diagnostics,InputState,log);
        _hooks=new InputHooks(HandlePhysical,log,_trace);
        _sender=Task.Run(SendLoopAsync);
        _timer=new System.Threading.Timer(Tick,null,100,100);
    }
    internal void SetLayout(IEnumerable<Guid> layout)=>SetLayout(layout.Select((id,i)=>new LayoutCell(id,i,0)));
    private void OnPeersChanged()
    {
        lock(_gate)
            if(!_disposed&&_active!=_node.LocalId&&!_node.IsConnected(_active))ReturnLocalLocked();
    }
    internal void SetLayout(IEnumerable<LayoutCell> layout)
    {
        lock(_gate)
        {
            var cells=layout.ToArray();
            if(!LayoutSync.ValidCells(cells)||!cells.Any(c=>c.Id==_node.LocalId))throw new ArgumentException("本机屏幕位置无效。");
            _cells=cells;
            _layout=cells.Where(c=>c.Id==_node.LocalId||_node.IsConnected(c.Id)).Select(c=>c.Id).ToArray();
            if(!_layout.Contains(_active))ReturnLocalLocked();
        }
    }
    internal void SetPaused(bool value)
    {
        lock(_gate){_paused=value;if(value)ReclaimLocalLocked();}
    }
    internal static bool IsParkedReplay(PhysicalInput input,bool parked)
        => parked&&input.SourceInjected&&input.Kind=="move";

    internal static bool IsReceiverReplay(PhysicalInput input,bool hasRemoteOwner)
        => hasRemoteOwner && input.SourceInjected;

    internal static bool IsLocalTakeover(PhysicalInput input,bool hasRemoteOwner)
        => hasRemoteOwner&&!input.SourceInjected
           &&(input.Kind is "move" or "key" or "wheel" || input.Kind=="button"&&input.Flags==0);
    internal static bool RecordButton(HashSet<int> held,int button,bool up)
        => up?held.Remove(button):held.Add(button);

    private void ObserveLeftButton(PhysicalInput input)
    {
        if(input.Data!=1)return;
        _leftDown=input.Flags==0;
        if(_leftDown){_localSourcePress=Guid.Empty;_localSourceEnded=false;}
        if(!_leftDown)_dragCrossingBlocked=false;
        PhysicalLeftChanged?.Invoke(_leftDown);
    }

    private bool RepeatsLocalRelease(PhysicalInput input) => input.Kind switch
    {
        "move" => _localPointer is {} point && point.X==input.X && point.Y==input.Y,
        "button" => input.Data==1 && input.Flags==1 && !_physicalButtons.Contains(1),
        _ => false
    };

    private bool HandlePhysical(PhysicalInput e)
    {
        lock(_gate)
        {
            if(_disposed)return false;
            // A receiver has no remote owner after leave, but must still reject
            // software-replayed moves until a real local input or enter restores it.
            // Our own marked parking/enter injections bypass this hook entirely.
            if(IsParkedReplay(e,_parkController!=Guid.Empty))return true;
            if(e.Kind=="rawButtonUp")
            {
                // Raw UP is authoritative for held-state bookkeeping even when
                // a gesture hook consumed the ordinary UP. Local delivery must
                // not inject a second UP into Windows.
                if(_active==_node.LocalId&&_fileDragSource==Guid.Empty)
                {
                    if(RecordButton(_physicalButtons,e.Data,true))ObserveLeftButton(e);
                    return false;
                }
                if(!_physicalButtons.Contains(e.Data))return false;
                e=e with {Kind="button"};
            }
            // Receiver-side gesture tools may replay our input with a different marker.
            if(IsReceiverReplay(e,_owner!=Guid.Empty))
            {
                if(!_reportedReceiverReplay)
                {
                    _reportedReceiverReplay=true;
                    _log($"输入诊断：接收端软件事件保持远端控制，kind={e.Kind}, injected=true, extra=0x{e.SourceExtraInfo:X}。");
                }
                return false;
            }
            long physicalSequence=checked(++_inputSequence);
            // The UI thread can still be processing a local release when the
            // mouse reports the same point or repeats the button-up.
            if(_active==_node.LocalId&&(!_dropPending||!RepeatsLocalRelease(e)))
                _lastLocalInputSequence=physicalSequence;
            if(e.Kind=="emergency")
            {
                _leftDown=false;ReclaimLocalLocked();
                EmergencyReturned?.Invoke();return false;
            }
            if(!_paused&&IsLocalTakeover(e,_owner!=Guid.Empty))
            {
                CancelHeldRemoteSourceLocked();
                var owner=_owner;_owner=Guid.Empty;
                RestoreParking();
                Queue(owner,new ControlMessage{Kind="yield"});
                CancelDragRequested?.Invoke();
                // The physical DOWN already establishes this button's state;
                // injecting a remote UP here would cancel that very first click.
                if(e.Kind=="button"&&e.Flags==0)_receivedButtons.Remove(e.Data);
                if(e.Kind=="key"&&(e.Flags&1)==0)_receivedKeys.Remove(e.X);
                ReleaseReceivedLocked();
                ActiveChanged?.Invoke(_node.LocalId);
            }
            if(_heldSourceOwner!=Guid.Empty&&_owner==Guid.Empty&&!e.SourceInjected)
                CancelHeldRemoteSourceLocked();
            if(_dropPending&&e.Kind=="button"&&e.Flags==0)CancelPendingDrop();
            if(e.Kind=="key")
            {
                if(e.X==0x1B&&e.Flags==0)CancelDragRequested?.Invoke();
                if((e.Flags&1)==0)_physicalKeys[e.X]=(e.Y,(e.Flags&2)!=0);else _physicalKeys.Remove(e.X);
            }
            if(e.Kind=="button")
            {
                bool changed=RecordButton(_physicalButtons,e.Data,e.Flags!=0);
                if(e.Flags!=0&&!changed)return _active!=_node.LocalId;
                if(e.Data==1&&e.Flags==1&&_fileDragSource!=Guid.Empty)
                {
                    _leftDown=false;_dragCrossingBlocked=false;_edgePending=false;
                    FlushMoveLocked();
                    _dropPending=_active!=_node.LocalId||_fileDragSource!=_node.LocalId;
                    int x=(int)Math.Round(_x),y=(int)Math.Round(_y);
                    if(_active==_node.LocalId&&NativeMethods.GetCursorPos(out var point))
                    {x=point.X-Left;y=point.Y-Top;}
                    long finalSequence;
                    if(_active==_node.LocalId)finalSequence=_lastLocalInputSequence=checked(++_inputSequence);
                    else finalSequence=Queue(_active,new ControlMessage{Kind="move",X=x,Y=y});
                    Guid geometry=_active==_node.LocalId?_node.LocalDevice.GeometryId:_node.RemoteDevice(_active)?.GeometryId??Guid.Empty;
                    FileDragReleased?.Invoke(new FileDragReleaseSnapshot(_fileDragId,_active,x,y,finalSequence,geometry,_node.LocalDevice.InputEpochId));
                    if(_dropPending)return true;
                    _localSourcePress=Guid.Empty;_localSourceEnded=false;
                    _fileDragSource=Guid.Empty;
                    return false;
                }
                ObserveLeftButton(e);
                if(e.Data==1&&e.Flags==1&&_localSourcePress!=Guid.Empty&&_localSourceEnded)
                {
                    _localSourcePress=Guid.Empty;_localSourceEnded=false;
                    return false; // The original source press receives its real UP.
                }
            }
            if(_paused)return false;
            if(_parkController!=Guid.Empty && !e.SourceInjected)
            {
                _log($"光标隐藏结束：本机输入 {e.Kind}。");RestoreParking();
            }
            // Keep the entry point stable until the destination OLE session starts.
            // Pre-switch coordinates can still be queued in the hook, and a move
            // at the destination can race between helper hit-testing and button-down.
            if(e.Kind=="move"&&_dragStarting)return true;
            if(_active==_node.LocalId)
            {
                if(e.Kind=="move")ObserveLocalPointer(e.X,e.Y);
                if(e.Kind=="move"&&_edgePending&&!_edgeRetreated
                    &&RetreatedFromEdge(_pendingLocalEdge,e.X-Left,e.Y-Top,Width,Height))
                {
                    _edgeRetreated=true;
                    DragEdgeRetreated?.Invoke();
                }
                if(e.Kind=="move"&&!_edgePending&&!_dragCrossingBlocked)
                {
                    var side=DetectSide(e.X-Left,e.Y-Top,Width,Height,true);
                    if(TryCross(side,e.X-Left,e.Y-Top,Width,Height))return true;
                }
                return false;
            }
            if(e.Kind=="move")
            {
                if(_edgePending&&_leftDown)return true;
                // Mouse Without Borders default absolute mode (MIT), PowerToys
                // f5f29e08b39cc7139ccbe4a2ec4eb4841779bc45: InputHook.MouseHookProc
                // uses hook.pt - actual parked cursor, NOT raw device counts.
                // Event.MouseEvent normalizes each axis by its source screen extent.
                // Accumulating in destination pixels is equivalent, retaining fractions.
                // Read the actual cursor each time so injected parking/return moves do
                // not become physical deltas. Suppression keeps the top-edge park fixed.
                NativeMethods.Point parked;
                if(e.PointerOriginX is {} originX&&e.PointerOriginY is {} originY)
                    parked=new NativeMethods.Point{X=originX,Y=originY};
                else if(!NativeMethods.GetCursorPos(out parked))
                {
                    _log("无法读取本机光标位置，已停止远程控制。");
                    ReturnLocalLocked();return false;
                }
                double nextX=_x+NormalizePointerDelta((double)e.X-parked.X,Width,_targetWidth);
                double nextY=_y+NormalizePointerDelta((double)e.Y-parked.Y,Height,_targetHeight);
                var side=DetectSide(nextX,nextY,_targetWidth,_targetHeight,false);
                if(!_edgePending&&!_dragCrossingBlocked&&TryCross(side,nextX,nextY,_targetWidth,_targetHeight))return true;
                _x=Math.Clamp(nextX,0,_targetWidth-1);
                _y=Math.Clamp(nextY,0,_targetHeight-1);
                _move=(_active,new ControlMessage{Kind="move",X=(int)Math.Round(_x),Y=(int)Math.Round(_y)});
                return true;
            }
            FlushMoveLocked();
            Queue(_active,new ControlMessage{Kind=e.Kind,X=e.X,Y=e.Y,Data=e.Data,Flags=e.Flags});
            return true;
        }
    }
    internal static LayoutSide DetectSide(double x,double y,int width,int height,bool local)
    {
        if(local?x<=0:x<0)return LayoutSide.Left;
        if(local?x>=width-1:x>width-1)return LayoutSide.Right;
        if(local?y<=0:y<0)return LayoutSide.Up;
        if(local?y>=height-1:y>height-1)return LayoutSide.Down;
        return LayoutSide.None;
    }
    internal static bool RetreatedFromEdge(LayoutSide side,int x,int y,int width,int height)
    {
        const int inset=8;
        return side switch
        {
            LayoutSide.Left=>x>=inset,
            LayoutSide.Right=>x<=width-1-inset,
            LayoutSide.Up=>y>=inset,
            LayoutSide.Down=>y<=height-1-inset,
            _=>false
        };
    }
    private bool TryCross(LayoutSide side,double x,double y,int width,int height)
    {
        var next=LayoutSync.Neighbor(_cells,_active,side);
        if(next==Guid.Empty||!_layout.Contains(next))return false;
        var size=Size(next);var entry=LayoutSync.Entry(side,x,y,width,height,size.W,size.H);
        if(_dropPending)CancelPendingDrop();
        if(_leftDown&&(_fileDragId!=Guid.Empty
            ||((_active==_node.LocalId||_node.SupportsFileDragProtocol(_active)||_node.SupportsCaptureAfterCrossing(_active))
            &&(next==_node.LocalId||_node.SupportsFileDragProtocol(next)||_node.SupportsCaptureAfterCrossing(next)))))
        {
            Guid from=_active,source=_fileDragSource==Guid.Empty?from:_fileDragSource;
            Guid id=_fileDragId==Guid.Empty?Guid.NewGuid():_fileDragId;
            if(!CompleteCrossing(next,entry.X,entry.Y,fileDragSource:source,fileDragId:id,captureInBackground:true))return false;
            FileDragCrossed?.Invoke(id,source,next);
            return true;
        }
        _edgePending=true;
        if(_leftDown)
        {
            _pendingLocalEdge=_active==_node.LocalId?side:LayoutSide.None;
            _edgeRetreated=false;
            EdgeCrossing?.Invoke(_active,next,entry.X,entry.Y,true);
            return true;
        }
        try{return CompleteCrossing(next,entry.X,entry.Y);}
        finally{_edgePending=false;}
    }
    private (int W,int H) Size(Guid id)
    {
        if(id==_node.LocalId)return(Width,Height);
        var p=_node.Peers.FirstOrDefault(p=>p.Id==id);
        return(Math.Max(1,p?.Width??Width),Math.Max(1,p?.Height??Height));
    }
    internal static double NormalizePointerDelta(double delta,int sourceExtent,int targetExtent)
        => delta/Math.Max(1,sourceExtent)*Math.Max(1,targetExtent);

    internal bool CompleteCrossing(Guid target,int x,int y,bool nativeDrag=false,long expectedGeneration=-1,ControlMessage? dragCommit=null,Action? beforeDragSwitch=null,Guid fileDragSource=default,Guid fileDragId=default,bool captureInBackground=false)
    {
        lock(_gate)
        {
            bool fileDrag=fileDragSource!=Guid.Empty;
            if(_paused || !_layout.Contains(target) || _dropPending || _edgeRetreated || ((nativeDrag||fileDrag)&&!_leftDown) || (expectedGeneration>=0&&expectedGeneration!=_generation))return false;
            bool sessionProtocol=fileDrag&&(_fileDragId==fileDragId?_fileDragSessionProtocol:
                _node.LocalDevice.FileDragProtocol==FileDragMessage.CurrentVersion
                &&(fileDragSource==_node.LocalId||_node.SupportsFileDragProtocol(fileDragSource))
                &&(target==_node.LocalId||_node.SupportsFileDragProtocol(target)));
            beforeDragSwitch?.Invoke();
            FlushMoveLocked();
            bool leavingLocal=_active==_node.LocalId;
            if(!leavingLocal)Queue(_active,new ControlMessage{Kind="leave",Flags=fileDrag&&_active==fileDragSource?(captureInBackground?3:2):1,Id=captureInBackground?fileDragId:Guid.Empty,
                FileGesture=sessionProtocol?new FileDragInput(fileDragId,fileDragSource,_active==fileDragSource):null});
            else
            {
                if(NativeMethods.GetCursorPos(out var point))_localReturnPoint=point;
                if(sessionProtocol&&fileDragSource==_node.LocalId)
                {
                    _localSourcePress=fileDragId;_localSourceEnded=false;
                    SessionSourceHeld?.Invoke(_node.LocalId,fileDragId);
                }
                foreach(var key in _physicalKeys)
                {
                    NativeMethods.InjectKey(key.Key,key.Value.Scan,true,key.Value.Extended);
                    _trace?.Key("key-depart",key.Key,true,false);
                }
                foreach(int button in _physicalButtons)if(!fileDrag||button!=1)InjectButton(button,true);
                if(captureInBackground&&fileDragSource==_node.LocalId&&_capturedSourceId==fileDragId)ParkCursor();
                else if(!nativeDrag&&target!=_node.LocalId&&!(captureInBackground&&fileDragSource==_node.LocalId))
                    ParkCursor(positionDirectly:true);
            }
            (_targetWidth,_targetHeight)=Size(target);
            _dragStarting=nativeDrag;
            _fileDragSource=fileDragSource;
            _fileDragId=fileDragId;
            _fileDragSessionProtocol=sessionProtocol;
            _active=target;_x=x;_y=y;_edgePending=false;
            int interval=target==_node.LocalId?100:8;_timer.Change(interval,interval);
            if(target==_node.LocalId)
            {
                RestoreParking();
                _lastLocalInputSequence=checked(++_inputSequence);
                NativeMethods.MoveCursor(Left+x,Top+y);
                ObserveLocalPointer(Left+x,Top+y);
                _localReturnPoint=null;
                foreach(var key in _physicalKeys)
                {
                    NativeMethods.InjectKey(key.Key,key.Value.Scan,false,key.Value.Extended);
                    _trace?.Key("key-restore",key.Key,false,false);
                }
                foreach(int button in _physicalButtons)if(!(nativeDrag||fileDrag)||button!=1)InjectButton(button,false);
            }
            else
            {
                Queue(target,new ControlMessage{Kind="enter",X=x,Y=y});
                if(dragCommit!=null)Queue(target,dragCommit);
                foreach(var key in _physicalKeys)Queue(target,new ControlMessage{Kind="key",X=key.Key,Y=key.Value.Scan,Flags=key.Value.Extended?2:0});
                foreach(int button in _physicalButtons)if(!(nativeDrag||fileDrag)||button!=1)Queue(target,new ControlMessage{Kind="button",Data=button});
                if(leavingLocal&&nativeDrag)ParkCursor();
            }
            ActiveChanged?.Invoke(target);return true;
        }
    }
    private void ParkCursor(bool positionDirectly=false)
    {
        var screen=System.Windows.Forms.Screen.AllScreens.OrderBy(s=>s.Bounds.Top).ThenByDescending(s=>s.Primary).FirstOrDefault();
        if(screen is null)return;
        var bounds=screen.Bounds;
        var point=CursorParking.ParkingPoint(bounds);
        int x=point.X,y=point.Y;
        if(positionDirectly)
        {
            // The source only needs a local cursor position before it starts forwarding input.
            if(!NativeMethods.SetCursorPos(x,y))
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),"无法停放本机光标。");
            if(!NativeMethods.GetCursorPos(out var actual)||!CursorParking.ContainsParkedPoint(x,y,actual.X,actual.Y))
                throw new InvalidOperationException("本机光标未到达停放位置，无法切换屏幕。");
        }
        _parking.Show(x,y,CursorParking.ShouldDeferShield(bounds,point));
        if(positionDirectly)return;
        try{NativeMethods.MoveCursor(x,y);}
        catch(System.ComponentModel.Win32Exception ex){RestoreParking();_log($"无法停放光标：{ex.Message}");}
    }
    private void RestoreParking(){_parkController=Guid.Empty;_parking.Hide();}
    internal void DragStarted(){lock(_gate)_dragStarting=false;}
    internal bool UsesSessionFileDrag(Guid id){lock(_gate)return _fileDragId==id&&_fileDragSessionProtocol;}
    internal void FinishFileDrag(bool cancelNativeSource=true)
    {
        lock(_gate)
        {
            var source=_fileDragSource;
            bool sessionOwnsNativeButton=_localSourcePress==_fileDragId&&_localSourcePress!=Guid.Empty;
            _fileDragSource=Guid.Empty;_fileDragId=Guid.Empty;_dropPending=false;
            _fileDragSessionProtocol=false;
            if(_capturedSourceId==_localSourcePress||source==_node.LocalId)_capturedSourceId=Guid.Empty;
            if(cancelNativeSource&&!sessionOwnsNativeButton&&source==_node.LocalId&&_active!=_node.LocalId)TryCancelSourceDrag();
        }
    }
    private void CancelPendingDrop()
    {
        FinishFileDrag();
        CancelDragRequested?.Invoke();
    }
    internal bool HasHeldRemoteSource(Guid peer,Guid id)
    {
        lock(_gate)return _heldSourceOwner==peer&&_heldSourceId==id&&_receivedButtons.Contains(1);
    }
    internal bool CanCaptureSessionSource(Guid peer,Guid id)
    {
        lock(_gate)return HasHeldRemoteSource(peer,id)||_owner==peer&&_receivedButtons.Contains(1);
    }
    internal void ForgetSessionSource(Guid peer,Guid id,bool releaseNativeButton=false)
    {
        lock(_gate)
        {
            if(_heldSourceOwner!=peer||_heldSourceId!=id)return;
            _heldSourceOwner=Guid.Empty;_heldSourceId=Guid.Empty;
            _heldSessionSource=false;_heldSessionCancelPending=false;
            if(_receivedButtons.Remove(1)&&releaseNativeButton)InjectButton(1,true);
        }
    }
    internal void ReleaseSessionSourceButton(Guid id)
    {
        lock(_gate)
        {
            if(_localSourcePress!=id)return;
            _localSourceEnded=true;
            if(_leftDown)return;
            // This UP matches the original source press which the file gesture
            // retained. The bound source OLE loop has already acknowledged exit.
            if((NativeMethods.GetAsyncKeyState(1)&0x8000)!=0)InjectButton(1,true);
            _localSourcePress=Guid.Empty;_localSourceEnded=false;
        }
    }
    internal void ReleaseSourceButtonsAfterExit()
    {
        lock(_gate)
        {
            if(_localSourcePress!=Guid.Empty)ReleaseSessionSourceButton(_localSourcePress);
            if(_heldSessionSource)ForgetSessionSource(_heldSourceOwner,_heldSourceId,releaseNativeButton:true);
        }
    }
    internal FileDragReleaseSnapshot? CurrentFileDragSnapshot(Guid sessionId,Guid target)
    {
        lock(_gate)
        {
            if(_fileDragId!=sessionId||_active!=target)return null;
            int x=(int)Math.Round(_x),y=(int)Math.Round(_y);
            long sequence=_inputSequence;
            if(target==_node.LocalId)
            {
                if(NativeMethods.GetCursorPos(out var point)){x=point.X-Left;y=point.Y-Top;}
                sequence=_lastLocalInputSequence;
            }
            var device=target==_node.LocalId?_node.LocalDevice:_node.RemoteDevice(target);
            return new(sessionId,target,x,y,sequence,device?.GeometryId??Guid.Empty,_node.LocalDevice.InputEpochId);
        }
    }
    internal void FinishCapturedSource(Guid peer,Guid id)
    {
        lock(_gate){if(HasHeldRemoteSource(peer,id))CancelHeldRemoteSourceLocked();}
    }
    internal void ParkAfterSourceCapture(Guid id,Guid peer=default)
    {
        lock(_gate)
        {
            bool current=peer==Guid.Empty?_fileDragId==id:HasHeldRemoteSource(peer,id);
            if(!current)return;
            _capturedSourceId=id;
            if(peer==Guid.Empty?_active!=_node.LocalId:_owner==Guid.Empty)ParkCursor();
        }
    }
    internal bool HoldRemoteSource(Guid peer)
    {
        lock(_gate)
        {
            if(_owner!=peer||!_receivedButtons.Contains(1))return false;
            _heldSourceOwner=peer;return true;
        }
    }
    internal void FinishRemoteSource(Guid peer)
    {
        lock(_gate){if(_heldSourceOwner==peer)CancelHeldRemoteSourceLocked();}
    }
    internal void AbortRemoteHandoff(Guid peer)
    {
        lock(_gate)
        {
            if(_heldSourceOwner!=peer)return;
            if(_owner==peer)_heldSourceOwner=Guid.Empty;
            else CancelHeldRemoteSourceLocked();
        }
    }
    private void ObserveLocalPointer(int x,int y)
    {
        _localPointer=new NativeMethods.Point{X=x,Y=y};
        LocalPointerMoved?.Invoke(x,y);
    }
    internal bool CanDropFile(Guid peer,int x,int y,long sequence=0,Guid geometry=default)
    {
        lock(_gate)
        {
            if(_paused||_active!=_node.LocalId||(peer==_node.LocalId?!_dropPending:_owner!=peer)
                ||x<0||x>=Width||y<0||y>=Height)return false;
            if(sequence>0)
            {
                long latest=peer==_node.LocalId?_lastLocalInputSequence:_incomingSequences.TryGetValue(peer,out var input)?input.Sequence:0;
                var screen=_node.LocalDevice;
                if(sequence!=latest||geometry!=screen.GeometryId||screen.Width!=Width||screen.Height!=Height)return false;
            }
            // Validate the ordered input position. A delayed drop request never
            // moves the pointer back or reconstructs a target from old coordinates.
            return _localPointer is {} actual&&Math.Abs((long)actual.X-(Left+x))<=1&&Math.Abs((long)actual.Y-(Top+y))<=1;
        }
    }
    private void CancelHeldRemoteSourceLocked()
    {
        if(_heldSourceOwner==Guid.Empty)return;
        if(_heldSessionSource)
        {
            if(!_heldSessionCancelPending)
            {
                _heldSessionCancelPending=true;
                SessionSourceCancelRequested?.Invoke(_heldSourceOwner,_heldSourceId);
            }
            return;
        }
        _heldSourceOwner=Guid.Empty;
        _heldSourceId=Guid.Empty;
        _receivedButtons.Remove(1);
        TryCancelSourceDrag();
    }
    private void TryCancelSourceDrag()
    {
        try{ReleaseSourceDrag();}
        catch(System.ComponentModel.Win32Exception ex){_log($"无法取消来源拖放：{ex.Message}");}
    }
    internal void CancelCrossing()
    {
        lock(_gate)
        {
            _generation++;_edgePending=false;_dragStarting=false;
            _dragCrossingBlocked=_leftDown&&!_edgeRetreated;
            _edgeRetreated=false;_pendingLocalEdge=LayoutSide.None;
        }
    }
    internal void ReturnLocal(){lock(_gate)ReturnLocalLocked();}
    private void ReclaimLocalLocked()
    {
        ReturnLocalLocked();
        var owner=_owner;
        _owner=Guid.Empty;
        ReleaseReceivedLocked();
        if(owner!=Guid.Empty)Queue(owner,new ControlMessage{Kind="yield"});
    }
    private void ReturnLocalLocked(bool notifyPeer=true)
    {
        _generation++;
        FinishFileDrag();
        CancelHeldRemoteSourceLocked();
        RestoreParking();
        bool returning=_active!=_node.LocalId;
        // Do not recurse through Queue on a full channel during recovery.
        if(returning&&notifyPeer)
        {
            var leave=NextInput(new ControlMessage{Kind="leave"},ref _inputSequence);
            if(_outbox.Writer.TryWrite((_active,leave)))_trace?.Packet("queued",leave);
            else{_trace?.Record("queue-full");_log("无法发送离开通知：输入队列已满或已关闭。");}
        }
        _active=_node.LocalId;_edgePending=false;_dragStarting=false;_move=null;_dragCrossingBlocked=_leftDown;
        _edgeRetreated=false;_pendingLocalEdge=LayoutSide.None;
        _timer.Change(100,100);
        CancelDragRequested?.Invoke();
        if(returning&&_localReturnPoint is {} point)
        {
            try{NativeMethods.MoveCursor(Math.Clamp(point.X,Left,Left+Width-1),Math.Clamp(point.Y,Top,Top+Height-1));}
            catch(System.ComponentModel.Win32Exception ex){_log($"无法恢复本机光标位置：{ex.Message}");}
        }
        _localReturnPoint=null;
        ActiveChanged?.Invoke(_active);
    }
    internal void ReleaseSourceDrag()
    {
        NativeMethods.InjectKey(0x1B,0,false,false);
        NativeMethods.InjectKey(0x1B,0,true,false);
        NativeMethods.InjectMouse(0,0,4);
    }
    // A connected peer can keep suppressing local clicks after we lost ownership.
    // Reject a fresh press explicitly, never feed back on yield/leave or idle traffic.
    internal static bool ShouldYield(bool paused,Guid owner,Guid peer,ControlMessage m)
        => m.Kind=="enter" ? paused || (owner!=Guid.Empty&&owner!=peer)
            : (paused||owner!=peer) && (m.Kind is "button" or "key") && (m.Flags&1)==0;

    internal void Accept(Guid peer,ControlMessage m)
    {
        _trace?.Packet("received",m);
        try{AcceptCore(peer,m);}
        catch{_trace?.Record("receive-error",seq:m.InputSequence);throw;}
    }
    private void AcceptCore(Guid peer,ControlMessage m)
    {
        lock(_gate)
        {
            if(m.Kind is "enter" or "leave" or "move" or "button" or "key" or "wheel" or "yield"
                &&_node.RemoteDevice(peer) is {FileDragProtocol:FileDragMessage.CurrentVersion} controller)
            {
                Guid scope=controller.InputEpochId;
                if(m.InputSequence<=0)throw new InvalidDataException("输入缺少序号。");
                if(_incomingSequences.TryGetValue(peer,out var previous)&&previous.Scope==scope&&m.InputSequence<=previous.Sequence){_trace?.Packet("stale",m);return;}
                if((!_incomingSequences.TryGetValue(peer,out previous)||previous.Scope!=scope)&&m.Kind is not ("enter" or "yield"))
                    throw new InvalidDataException("新的输入实例必须先进入屏幕。");
                _incomingSequences[peer]=(scope,m.InputSequence);
            }
            if(m.Kind=="yield") { if(_active==peer)ReturnLocalLocked(); return; }
            if(ShouldYield(_paused,_owner,peer,m)){_trace?.Record("reject-owner",seq:m.InputSequence);Queue(peer,new ControlMessage{Kind="yield"});return;}
            if(_paused)return;
            if(m.Kind=="keepalive"&&_parkController==peer){_parkHeartbeat=DateTime.UtcNow;return;}
            if(m.Kind=="enter")
            {
                if(_heldSourceOwner!=Guid.Empty&&_heldSourceOwner!=peer)CancelHeldRemoteSourceLocked();
                if(_active!=_node.LocalId)ReturnLocalLocked();
                if(_owner!=peer)_reportedReceiverReplay=false;
                RestoreParking();
                _owner=peer;_lastIncoming=DateTime.UtcNow;
                NativeMethods.MoveCursor(Left+Math.Clamp(m.X,0,Width-1),Top+Math.Clamp(m.Y,0,Height-1));
                ObserveLocalPointer(Left+Math.Clamp(m.X,0,Width-1),Top+Math.Clamp(m.Y,0,Height-1));
                return;
            }
            if(_owner!=peer){_trace?.Packet("not-owner",m);return;}
            _lastIncoming=DateTime.UtcNow;
            switch(m.Kind)
            {
                case "keepalive":break;
                case "leave":
                    bool typedSource=m.FileGesture is {PreserveSource:true} source&&source.SourceId==_node.LocalId
                        &&_node.SupportsFileDragProtocol(peer)&&_receivedButtons.Contains(1);
                    if(typedSource)
                    {
                        _heldSourceOwner=peer;_heldSourceId=m.FileGesture!.SessionId;
                        _heldSessionSource=true;_heldSessionCancelPending=false;
                        SessionSourceHeld?.Invoke(peer,_heldSourceId);
                    }
                    else if(m.Flags==3&&m.Id!=Guid.Empty&&_node.SupportsCaptureAfterCrossing(peer)&&_receivedButtons.Contains(1))
                    {_heldSourceOwner=peer;_heldSourceId=m.Id;}
                    bool preserve=(typedSource||m.Flags is 2 or 3)&&_heldSourceOwner==peer;
                    if(!preserve){CancelHeldRemoteSourceLocked();CancelDragRequested?.Invoke();}
                    ReleaseReceivedLocked(preserve);_owner=Guid.Empty;
                    _parkController=peer;_parkHeartbeat=DateTime.UtcNow;
                    if(typedSource?_capturedSourceId==_heldSourceId:m.Flags!=3||!preserve)ParkCursor();
                    _log("收到离开消息：被控端进入光标隐藏状态。");
                    break;
                case "move":
                    NativeMethods.MoveCursor(Left+Math.Clamp(m.X,0,Width-1),Top+Math.Clamp(m.Y,0,Height-1));
                    ObserveLocalPointer(Left+Math.Clamp(m.X,0,Width-1),Top+Math.Clamp(m.Y,0,Height-1));
                    break;
                case "key":
                    if(m.X is <1 or >254||m.Y is <0 or >65535||m.Flags is <0 or >3)throw new InvalidOperationException("远端键盘事件无效");
                    if((m.Flags&1)==0)
                    {
                        if(_receivedKeys.Add(m.X)&&_trace?.IsMark(m.X,_receivedKeys)==true)_trace?.Mark();
                    }
                    else _receivedKeys.Remove(m.X);
                    try{NativeMethods.InjectKey(m.X,m.Y,(m.Flags&1)!=0,(m.Flags&2)!=0);}
                    catch{_trace?.Record("inject-error",seq:m.InputSequence);throw;}
                    _trace?.Key("key-remote",m.X,(m.Flags&1)!=0,(m.Flags&1)==0&&
                        (_receivedKeys.Contains(0x11)||_receivedKeys.Contains(0xA2)||_receivedKeys.Contains(0xA3)),m.InputSequence);
                    break;
                case "button":
                    if(m.Data is <1 or >5||m.Flags is <0 or >1)throw new InvalidOperationException("远端鼠标事件无效");
                    bool up=m.Flags==1;
                    if(m.Data==1&&!up)_capturedSourceId=Guid.Empty;
                    if(m.Data==1&&!up&&_heldSessionCancelPending)
                    {
                        _heldSourceOwner=Guid.Empty;_heldSourceId=Guid.Empty;
                        _heldSessionSource=false;_heldSessionCancelPending=false;
                        _receivedButtons.Remove(1);
                    }
                    if(m.Data==1&&up&&_heldSourceOwner==peer)
                    {_heldSourceOwner=Guid.Empty;_heldSourceId=Guid.Empty;_heldSessionSource=false;_heldSessionCancelPending=false;}
                    if(up)_receivedButtons.Remove(m.Data);else _receivedButtons.Add(m.Data);
                    try{InjectButton(m.Data,up);_trace?.Packet("injected",m);}
                    catch{_trace?.Packet("inject-error",m);throw;}
                    finally{if(m.Data==1)RemoteLeftChanged?.Invoke(!up);}
                    break;
                case "wheel":if(m.Data is >=-32768 and <=32767)NativeMethods.InjectMouse(0,0,m.Flags==1?0x1000u:0x800u,unchecked((uint)m.Data));break;
            }
        }
    }
    private static void InjectButton(int b,bool up)
    {
        uint flags=b switch{1=>up?4u:2u,2=>up?16u:8u,3=>up?64u:32u,_=>up?256u:128u};
        NativeMethods.InjectMouse(0,0,flags,b>=4?(uint)(b-3):0);
    }
    private void ReleaseReceivedLocked(bool preserveLeft=false)
    {
        foreach(int key in _receivedKeys.ToArray())
        {
            try{NativeMethods.InjectKey(key,0,true,key is 0xA3 or 0xA5 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x24 or 0x23 or 0x21 or 0x22);_trace?.Key("key-cleanup",key,true,false);}catch(Exception ex){_log(ex.Message);}
        }
        foreach(int button in _receivedButtons.ToArray())
        {
            if((preserveLeft||_heldSessionSource)&&button==1)continue;
            _receivedButtons.Remove(button);
            try{InjectButton(button,true);if(button<=2)_trace?.Record("cleanup",button,true);}
            catch(Exception ex){_trace?.Record("inject-error");_log(ex.Message);}
        }
        _receivedKeys.Clear();
        if(!preserveLeft)RemoteLeftChanged?.Invoke(false);
    }
    internal void SendOrdered(Guid peer,ControlMessage message){lock(_gate){FlushMoveLocked();Queue(peer,message);}}
    internal static ControlMessage NextInput(ControlMessage message,ref long sequence)
        => message with {InputSequence=checked(++sequence)};
    private long Queue(Guid peer,ControlMessage message)
    {
        if(message.Kind is "enter" or "leave" or "move" or "button" or "key" or "wheel" or "yield")
        {
            message=NextInput(message,ref _inputSequence);
            if(message.FileGesture==null&&_fileDragId!=Guid.Empty)
                message=message with {FileGesture=new FileDragInput(_fileDragId,_fileDragSource)};
        }
        if(!_outbox.Writer.TryWrite((peer,message)))
        {
            _trace?.Record("queue-full");
            _log("输入队列已满，已停止远程控制以避免粘键。");
            ReturnLocalLocked(notifyPeer:false);
            return 0;
        }
        _trace?.Packet("queued",message);
        return message.InputSequence;
    }
    private void FlushMoveLocked(){if(_move is {} m){Queue(m.Peer,m.Message);_move=null;}}
    private void Tick(object? state)
    {
        lock(_gate)
        {
            if(_disposed)return;
            FlushMoveLocked();
            long now=Environment.TickCount64;
            if(!_paused&&now-_lastKeepAlive>400)
            {
                foreach(var id in _layout)if(id!=_node.LocalId&&_node.IsConnected(id))Queue(id,new ControlMessage{Kind="keepalive"});
                _lastKeepAlive=now;
            }
            if(_parkController!=Guid.Empty&&((DateTime.UtcNow-_parkHeartbeat).TotalSeconds>2||!_node.IsConnected(_parkController)))
            {
                CancelHeldRemoteSourceLocked();RestoreParking();
            }
            if(_active!=_node.LocalId&&!_node.IsConnected(_active))ReturnLocalLocked();
            if(_owner!=Guid.Empty&&((DateTime.UtcNow-_lastIncoming).TotalSeconds>2||!_node.IsConnected(_owner)))
            {
                _trace?.Record("timeout");
                CancelHeldRemoteSourceLocked();CancelDragRequested?.Invoke();ReleaseReceivedLocked();_owner=Guid.Empty;RestoreParking();_log("输入心跳超时，已释放所有远端按键。");
            }
        }
    }
    private async Task SendLoopAsync()
    {
        try
        {
            await foreach(var item in _outbox.Reader.ReadAllAsync(_stop.Token))
            {
                try{await _node.SendAsync(item.Peer,item.Message,_stop.Token).ConfigureAwait(false);_trace?.Packet("sent",item.Message);}
                catch(OperationCanceledException)when(_stop.IsCancellationRequested){break;}
                catch(Exception ex)
                {
                    _trace?.Record("send-error",seq:item.Message.InputSequence);
                    lock(_gate){if(_active==item.Peer)ReturnLocalLocked();}
                    _log($"控制连接失败：{ex.Message}");
                }
            }
        }
        catch(OperationCanceledException)when(_stop.IsCancellationRequested){}
    }
    public void Dispose()
    {
        lock(_gate){if(_disposed)return;ReturnLocalLocked();ReleaseReceivedLocked();_disposed=true;}
        _timer.Dispose();_hooks.Dispose();_trace?.Dispose();_parking.Dispose();_outbox.Writer.TryComplete();
        _node.PeersChanged-=OnPeersChanged;
        _stop.Cancel();
        try{_sender.GetAwaiter().GetResult();}catch(OperationCanceledException){}
        _stop.Dispose();
    }
}

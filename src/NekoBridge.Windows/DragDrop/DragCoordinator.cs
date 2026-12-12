using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows.Input;

namespace NekoBridge.Windows.DragDrop;

// All gesture state is owned here. UI supplies a serial dispatcher and status
// callbacks; input callbacks only post work or wake the native adapter.
internal sealed partial class DragCoordinator : IDisposable
{
    private readonly BridgeNode _node;
    private readonly InputRouter _router;
    private readonly NativeDragBridge _drag;
    private readonly CancellationToken _lifetime;
    private readonly Action<Action> _post;
    private readonly Action<string> _log, _status;
    private readonly Action<Guid,ControlMessage> _send;
    internal event Action<Guid,Guid>? DiagnosticsRequested;
    private void CollectSessionDiagnostics(FileDragMessage packet)
    {
        var peers=new HashSet<Guid>{packet.ControllerId,packet.SourceId,packet.TargetId};
        foreach(var peer in peers)
            if(peer!=_node.LocalId&&_node.SupportsFileDragProtocol(peer))DiagnosticsRequested?.Invoke(peer,packet.SessionId);
    }
    private bool _busyCrossing;
    private volatile bool _disposed;
    private bool _stopping;
    private Task? _stopTask;
    private bool _quitting => _disposed || _stopping || _lifetime.IsCancellationRequested;
    internal bool IsWorking => _sessionController!=null||_sessionCopies.Count>0||_sessionSources.Count>0||_busyCrossing || _dropOnRelease || _incoming != null || _sourceCapture.Peer != Guid.Empty;
    private const int PreserveSource=2;
    private CancellationTokenSource? _crossStop;
    private CancellationTokenSource? _sourceCaptureStop;
    private bool _crossCommitted;
    private readonly Dictionary<(Guid,Guid,string),TaskCompletionSource<ControlMessage>> _dragReplies=new();
    private IncomingDrag? _incoming;
    private Guid _targetSession => _gesture?.Hover?.OperationId ?? Guid.Empty;
    private (Guid Peer,Guid Session,Guid Offer) _sourceCapture;
    private IReadOnlyList<string>? _sourceCapturePaths;
    private (Guid Peer,Guid Session,Guid Offer,IReadOnlyList<string> Paths,DateTime Expires)? _resumableSource;
    private readonly Dictionary<Guid, FileOffer> _dragOffers=new();
    private sealed class IncomingDrag(Guid peer,Guid id,CancellationToken lifetime)
    {
        internal readonly Guid Peer=peer, Id=id;
        internal Guid DiagnosticId=id;
        internal readonly CancellationTokenSource Stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal readonly TaskCompletionSource Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Commit=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DropCompleted=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool DropRequested;
        internal readonly TaskCompletionSource<NativeCopyResult> CopyEnded=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? CancelReason { get; private set; }
        private bool _closed;
        internal void Cancel(string reason)
        {
            if(_closed)return;
            CancelReason??=reason;
            Stop.Cancel();
        }
        internal void Close(){_closed=true;Stop.Dispose();Closed.TrySetResult();}
    }
    private FileDragGesture? _gesture;
    private Guid _logicalSource => _gesture?.SourceId ?? Guid.Empty;
    private Guid _logicalOffer;
    private IReadOnlyList<string>? _logicalPaths;
    private Guid _currentDragTarget => _gesture?.Hover?.PeerId ?? Guid.Empty;
    private Task? _targetStartup;
    private CancellationTokenSource? _targetStartupStop;
    private bool _dropOnRelease;
    private Guid _fileDragId => _gesture?.SessionId ?? Guid.Empty;
    private Task<(IReadOnlyList<string>? Paths,Guid Offer)>? _backgroundCapture;
    private CancellationTokenSource? _backgroundCaptureStop;

    internal DragCoordinator(BridgeNode node,InputRouter router,NativeDragBridge drag,Action<Action> post,
        Action<string> log,Action<string> status,Action<Guid,ControlMessage> send,CancellationToken lifetime)
    {
        _node=node;_router=router;_drag=drag;_post=post;_log=log;_status=status;_send=send;_lifetime=lifetime;
        _router.LocalPointerMoved+=_drag.UpdatePointer;
        _router.EdgeCrossing+=OnEdgeCrossing;
        _router.FileDragCrossed+=OnCrossed;
        _router.DragEdgeRetreated+=OnRetreated;
        _router.RemoteLeftChanged+=OnRemoteLeftChanged;
        _router.PhysicalLeftChanged+=OnPhysicalLeftChanged;
        _router.FileDragReleased+=OnReleased;
        _router.CancelDragRequested+=OnCancelRequested;
        _node.PeersChanged+=OnSessionPeersChanged;
        _router.SessionSourceHeld+=OnSessionSourceHeld;
        _router.SessionSourceCancelRequested+=OnSessionSourceCancelRequested;
    }
    private void UI(Action action) => _post(() => { if(!_disposed&&!_stopping)action(); });
    private void Log(string message) => _log(message);
    private void LogOnly(string message) => _log(message);
    private void ShowOperationStatus(string message) => _status(message);
    private void OnEdgeCrossing(Guid from,Guid to,int x,int y,bool left) => UI(()=>CrossEdge(from,to,x,y,left));
    private void OnCrossed(Guid id,Guid source,Guid target) => UI(()=>
    {
        if(!CrossSession(id,source,target))OnFileDragCrossed(id,source,target);
    });
    private void OnRetreated() => UI(()=>{if(_router.EdgeRetreated)_crossStop?.Cancel();});
    private void OnReleased(FileDragReleaseSnapshot released) => UI(()=>
    {
        if(_sessionController?.Gesture.SessionId==released.SessionId)ReleaseControllerSession(released);
        else FinishFileDrag(released.SessionId,released.TargetId,released.X,released.Y);
    });
    private void OnRemoteLeftChanged(bool down)
    {
        if(down)_drag.ObserveSourcePress();
        _drag.UpdateRemoteButton(down);
        if(!down)UI(()=>{if(_sourceCapture.Peer!=Guid.Empty)AbortSourceCapture();});
    }
    private void OnPhysicalLeftChanged(bool down)
    {
        if(down)_drag.ObserveSourcePress();
        if(_router.ActiveId==_node.LocalId)_drag.UpdateRemoteButton(down);
        if(!down)UI(()=>{if(!_crossCommitted)_crossStop?.Cancel();ClearLogicalDrag();});
    }
    private void OnCancelRequested()
    {
        // The native loop must observe cancellation before ReleaseReceived
        // publishes the logical UP. This only posts a message; it never injects
        // input or reads mutable coordinator state on the hook thread.
        _drag.CancelRemoteDrag();
        // Router callbacks are posted in input order. No coordinator state is
        // inspected on the hook/network thread, and no reentrant transition runs
        // inside InputRouter's lock.
        UI(CancelDrag);
    }
    internal bool Receive(Guid peer,ControlMessage message)
    {
        if(message.Kind=="filedrag1")
        {
            var packet=message.FileDrag??throw new InvalidDataException("文件拖放消息为空。");
            packet.Validate();
            if(!packet.AuthorizedSender(peer,_node.LocalId))throw new UnauthorizedAccessException("文件拖放消息的所有者不匹配。");
            UI(()=>HandleSessionMessage(peer,packet));
            return true;
        }
        if(message.Kind is not ("capture2" or "captured2" or "dragready" or "started2" or "released2" or "dropped4"
            or "prepare2" or "prepare-source3" or "commit2" or "release2" or "finish-source3" or "finish-source4"
            or "drop4" or "abort2" or "capture" or "dragoffer" or "dragcancel")) return false;
        UI(()=>HandleMessage(peer,message));
        return true;
    }
    private async void HandleMessage(Guid peer,ControlMessage m)
    {
        try
        {
            switch(m.Kind)
            {
                case "capture2":await CaptureRemoteSource(peer,m);break;
                case "captured2":case "dragready":case "started2":case "released2":case "dropped4":
                    if(_dragReplies.TryGetValue((peer,m.Id,m.Kind),out var reply))reply.TrySetResult(m);
                    break;
                case "prepare2":case "prepare-source3":await PrepareTarget(peer,m);break;
                case "commit2":
                    if(_incoming is { } incoming&&incoming.Peer==peer&&incoming.Id==m.Id&&_router.OwnerId==peer)
                        CommitTarget(incoming);
                    break;
                case "release2":
                    if(_sourceCapture.Peer==peer&&_sourceCapture.Session==m.Id&&_router.OwnerId==peer)
                    {
                        try
                        {
                            if(_sourceCapture.Offer==Guid.Empty||!NativeDragBridge.SystemLeftDown)
                                throw new IOException("源端左键已松开，无法交接。");
                            var paths=_sourceCapturePaths??throw new IOException("源端缺少本地拖放路径。");
                            var offer=_sourceCapture.Offer;
                            SaveResumableSource(peer,m.Id,offer,paths,m.Flags==PreserveSource&&_node.SupportsDropOnRelease(peer));
                            _send(peer,new ControlMessage{Kind="released2",Id=m.Id});
                        }
                        catch(Exception ex)
                        {
                            LogOnly($"源端交接失败：{ex.Message}");
                            AbortSourceCapture();
                            _send(peer,new ControlMessage{Kind="released2",Id=m.Id,Flags=1,Text="源端未能交接拖放。"});
                        }
                    }
                    break;
                case "finish-source3":
                    if(_resumableSource is {} finished&&finished.Peer==peer&&finished.Offer==m.Id)_resumableSource=null;
                    break;
                case "finish-source4":
                    _router.FinishCapturedSource(peer,m.Id);
                    if(_sourceCapture.Peer==peer&&_sourceCapture.Session==m.Id)AbortSourceCapture();
                    if(_resumableSource is {} captured&&captured.Peer==peer&&captured.Session==m.Id)_resumableSource=null;
                    if(_resumableSource is {} held&&held.Peer==peer&&held.Offer==m.Id)
                    {
                        _router.FinishRemoteSource(peer);
                        _resumableSource=null;
                    }
                    break;
                case "drop4":
                    if(_incoming is {} dropping&&dropping.Peer==peer&&dropping.Id==m.Id
                        &&!dropping.DropRequested&&dropping.Started.Task.IsCompletedSuccessfully&&_router.CanDropFile(peer,m.X,m.Y))
                    {
                        dropping.DropRequested=true;
                        _drag.UpdateRemoteButton(false);
                        bool completed=await WaitForDrop(dropping);
                        _send(peer,new ControlMessage{Kind="dropped4",Id=m.Id,Flags=completed?0:1,
                            Text=completed?null:"目标端未确认文件投放。"});
                    }
                    else _send(peer,new ControlMessage{Kind="dropped4",Id=m.Id,Flags=1,Text="松手时的目标已无法接收拖放。"});
                    break;
                case "abort2":
                    if(_resumableSource is {} abandoned&&abandoned.Peer==peer&&abandoned.Session==m.Id)
                    {
                        _router.AbortRemoteHandoff(peer);_resumableSource=null;
                    }
                    if(_incoming is { } aborted&&aborted.Peer==peer&&aborted.Id==m.Id)aborted.Cancel("主控端取消交接");
                    if(_sourceCapture.Peer==peer&&_sourceCapture.Session==m.Id)
                    AbortSourceCapture();
                    break;
                case "capture":case "dragoffer":case "dragcancel":
                    ShowOperationStatus("跨屏拖放已拒绝：请更新两端版本。");break;
            }
        }
        catch(OperationCanceledException){LogOnly("拖放操作已取消。");}
        catch(Exception ex){DragDiagnostics.Failure("remote-"+m.Kind,ex);ShowOperationStatus($"远端拖放失败 [{m.Kind}, 0x{ex.HResult:X8}]：{ex.Message}");}
    }
    private async Task<ControlMessage> RequestDrag(Guid peer,Guid id,string kind,Action send,CancellationToken ct)
    {
        var key=(peer,id,kind);
        var reply=new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dragReplies.Add(key,reply);
        try
        {
            send();
            DragDiagnostics.Stage(id,"request-"+kind);
            var response=await reply.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
            DragDiagnostics.Stage(id,"reply-"+kind+"-"+response.Flags);
            if(response.Flags!=0)throw new IOException(response.Text??"对端拒绝拖放。");
            return response;
        }
        catch(TimeoutException ex)
        {
            DragDiagnostics.Failure("reply-timeout-"+kind,ex,id);
            string phase=kind switch
            {
                "captured2"=>"来源文件捕获",
                "dragready"=>"目标准备",
                "released2"=>"来源释放",
                "started2"=>"目标原生拖放启动",
                _=>"拖放交接"
            };
            throw new IOException($"{phase}超时：未收到对端确认。",ex);
        }
        finally{_dragReplies.Remove(key);}
    }
    private async Task<IReadOnlyList<string>> CaptureSource(Guid session,CancellationToken ct)
    {
        if(!NativeDragBridge.SystemLeftDown||!NativeMethods.GetCursorPos(out var point))
        {
            DragDiagnostics.Stage(session,"local-source-no-held-pointer");
            throw new IOException("源端未检测到按住的左键。");
        }
        bool elevated=DragSourceAccess.Elevated;
        DragDiagnostics.Stage(session,$"local-source-capture-begin elevated={elevated}");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(elevated?TimeSpan.FromSeconds(4):TimeSpan.FromSeconds(2));
        try
        {
            var paths=await _drag.CaptureAtEdgeAsync(point.X,point.Y,timeout.Token);
            DragDiagnostics.Stage(session,"local-source-capture-ok");
            return paths;
        }
        catch(OperationCanceledException ex) when(!ct.IsCancellationRequested)
        {
            DragDiagnostics.Stage(session,"local-source-capture-timeout");
            throw new NoFileDragException(ex);
        }
    }
    private async void CrossEdge(Guid from,Guid to,int x,int y,bool left)
    {
        if(_busyCrossing){_router.CancelCrossing();return;}
        _busyCrossing=true;
        long generation=_router.Generation;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _crossStop=stop;
        var ct=stop.Token;
        Guid id=Guid.NewGuid(),capture=Guid.Empty;
        FileOffer? offer=null;
        IncomingDrag? local=null;
        bool preparing=false,switched=false,success=false,sourcePreserved=false;
        try
        {
            if(!left){if(!_router.CompleteCrossing(to,x,y,false,generation))_router.CancelCrossing();return;}
            Held();
            var source=_logicalSource;
            var paths=_logicalPaths;
            var sourceOffer=_logicalOffer;
            bool fresh=source==Guid.Empty;
            if(fresh)
            {
                source=from;
                if(from==_node.LocalId)paths=await CaptureSource(id,ct);
                else
                {
                    capture=Guid.NewGuid();
                    bool preserve=_node.SupportsDropOnRelease(from)&&(to==_node.LocalId||_node.SupportsDropOnRelease(to));
                    var response=await RequestDrag(from,capture,"captured2",()=>_router.SendOrdered(from,new ControlMessage{Kind="capture2",Id=capture,Flags=preserve?PreserveSource:0}),ct);
                    if(!Guid.TryParse(response.Payload,out sourceOffer)||sourceOffer==Guid.Empty)throw new IOException("源端未返回有效清单。");
                    sourcePreserved=preserve&&response.Data==PreserveSource;
                }
            }
            Held();
            bool dropOnRelease=_dropOnRelease||sourcePreserved||fresh
                &&(source==_node.LocalId||_node.SupportsDropOnRelease(source))
                &&(to==_node.LocalId||_node.SupportsDropOnRelease(to));
            if(dropOnRelease)
            {
                if(to!=_node.LocalId&&!_node.SupportsDropOnRelease(to))
                    throw new IOException("请更新目标电脑后再拖放。");
                if(capture!=Guid.Empty&&!sourcePreserved)
                {
                    await RequestDrag(from,capture,"released2",()=>_router.SendOrdered(from,new ControlMessage{Kind="release2",Id=capture,Flags=PreserveSource}),ct);
                    Held();
                }
                if(!_router.CompleteCrossing(to,x,y,expectedGeneration:generation,
                    beforeDragSwitch:StopTargetStartup,fileDragSource:source,fileDragId:fresh?id:_fileDragId))
                    throw new OperationCanceledException();
                if(fresh)_gesture=new FileDragGesture(id,_node.LocalId,source);
                _logicalPaths=paths;_logicalOffer=sourceOffer;_dropOnRelease=true;
                if(to!=source)
                {
                    _gesture!.Enter(to,id);
                    var targetStop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                    _targetStartupStop=targetStop;
                    _targetStartup=PrepareFileDrop(to,id,source,sourceOffer,paths,targetStop.Token);
                    _= _targetStartup.ContinueWith(task=>{_ = task.Exception;},TaskContinuationOptions.OnlyOnFaulted);
                }
                success=true;
                return;
            }
            if(to==_node.LocalId)
            {
                local=await StartTargetAsync(_node.LocalId,id,source,sourceOffer,to==source?paths:null,ct);
                await local.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
            }
            else
            {
                bool returning=to==source;
                if(!returning&&!_dragOffers.TryGetValue(to,out offer))
                    offer=paths!=null?await Task.Run(()=>_node.CreateOffer(to,paths,DragSourceAccess.WithDesktopFileAccess),ct):_node.CreateRelayOffer(to,source,await _node.GetOfferAsync(source,sourceOffer,ct));
                Held();preparing=true;
                await RequestDrag(to,id,"dragready",()=>_router.SendOrdered(to,new ControlMessage{Kind=returning?"prepare-source3":"prepare2",Id=id,Payload=(returning?sourceOffer:offer!.Id).ToString()}),ct);
            }
            Held();
            if(capture!=Guid.Empty)
            {
                await RequestDrag(from,capture,"released2",()=>_router.SendOrdered(from,new ControlMessage{Kind="release2",Id=capture}),ct);
                Held();
            }
            void BeforeSwitch()
            {
                if(fresh&&from==_node.LocalId)
                {
                    if(!NativeDragBridge.SystemLeftDown)throw new OperationCanceledException();
                    _router.ReleaseSourceDrag();
                }
                else if(from==_node.LocalId)_drag.CancelRemoteDrag();
            }
            void Switch(ControlMessage? commit)
            {
                if(!_router.CompleteCrossing(to,x,y,true,generation,commit,beforeDragSwitch:BeforeSwitch))throw new OperationCanceledException();
                switched=true;_crossCommitted=true;
            }
            if(local!=null)
            {
                DragDiagnostics.Cursor(id,$"local-before-switch entry=({_router.Left+x},{_router.Top+y})");
                Switch(null);CommitTarget(local);
                await local.Started.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
                DragDiagnostics.Cursor(id,"local-started");
            }
            else await RequestDrag(to,id,"started2",()=>Switch(new ControlMessage{Kind="commit2",Id=id}),ct);
            _gesture??=new FileDragGesture(id,_node.LocalId,source);
            _logicalPaths=paths;_logicalOffer=sourceOffer;
            if(offer!=null)_dragOffers[to]=offer;
            _gesture.Enter(to,id);_gesture.Ready(id);success=true;
            if(!_router.LeftDown){ClearLogicalDrag();}
        }
        catch(OperationCanceledException){if(!_quitting)LogOnly("跨屏拖放已取消：按钮已松开或控制会话已改变。");}
        catch(Exception ex){DragDiagnostics.Failure("cross-edge",ex,id);if(!_quitting&&!_router.EdgeRetreated)ShowOperationStatus($"跨屏拖放失败：{ex.Message}");}
        finally
        {
            if(left&&!success)
            {
                DragDiagnostics.Cursor(id,switched?"cross-abort-after-switch":"cross-abort-before-switch");
                if(_router.Generation==generation)_router.CancelCrossing();
                if(local!=null&&ReferenceEquals(_incoming,local))local.Cancel("主控端交接未完成");
                if(preparing)_router.SendOrdered(to,new ControlMessage{Kind="abort2",Id=id});
                if(offer!=null){_dragOffers.Remove(to);_node.RevokeOffer(offer.Id);}
                if(capture!=Guid.Empty)_router.SendOrdered(from,new ControlMessage{Kind="abort2",Id=capture});
                if(switched&&_router.ActiveId==to)
                {
                    DragDiagnostics.Cursor(id,"cross-before-return-local");
                    _router.ReturnLocal();CancelDrag();
                    DragDiagnostics.Cursor(id,"cross-after-return-local");
                }
            }
            _crossStop=null;_crossCommitted=false;_busyCrossing=false;
            _router.DragStarted();
        }
        void Held()
        {
            ct.ThrowIfCancellationRequested();
            if(!_router.LeftDown||_router.EdgeRetreated||_router.Generation!=generation)throw new OperationCanceledException();
        }
    }
    private void OnFileDragCrossed(Guid id,Guid source,Guid target)
    {
        StopTargetStartup();
        if(_fileDragId!=id)
        {
            StopBackgroundCapture();
            _gesture=new FileDragGesture(id,_node.LocalId,source);_dropOnRelease=true;
        }
        if(target==source)
        {
            _gesture!.ReturnToSource();
            if(source==_node.LocalId&&_backgroundCapture?.IsCompletedSuccessfully!=true)StopBackgroundCapture();
            return;
        }
        if(_backgroundCapture==null)
        {
            _backgroundCaptureStop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            _backgroundCapture=CaptureInBackground(id,source,_backgroundCaptureStop.Token);
            _= _backgroundCapture.ContinueWith(task=>{_ = task.Exception;},TaskContinuationOptions.OnlyOnFaulted);
        }
        if(!_gesture!.Enter(target,Guid.NewGuid()))return;
        _targetStartupStop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _targetStartup=PrepareCapturedDrop(target,_targetSession,source,_backgroundCapture,_targetStartupStop.Token);
        _= _targetStartup.ContinueWith(task=>{_ = task.Exception;},TaskContinuationOptions.OnlyOnFaulted);
    }
    private async Task<(IReadOnlyList<string>? Paths,Guid Offer)> CaptureInBackground(Guid id,Guid source,CancellationToken ct)
    {
        if(source==_node.LocalId)
        {
            try{return (await CaptureSource(id,ct),Guid.Empty);}
            catch(IOException ex) when(ex.InnerException is OperationCanceledException){return default;}
            finally{if(!ct.IsCancellationRequested)_router.ParkAfterSourceCapture(id);}
        }
        var response=await RequestDrag(source,id,"captured2",
            ()=>_router.SendOrdered(source,new ControlMessage{Kind="capture2",Id=id,Flags=3}),ct);
        if(response.Data==0)return default;
        if(!Guid.TryParse(response.Payload,out var offer)||offer==Guid.Empty)
            throw new IOException("源端未返回有效文件清单。");
        return (null,offer);
    }
    private async Task PrepareCapturedDrop(Guid target,Guid id,Guid source,Task<(IReadOnlyList<string>? Paths,Guid Offer)> capture,CancellationToken ct)
    {
        var (paths,offer)=await capture.WaitAsync(ct);
        if(paths==null&&offer==Guid.Empty)return;
        await PrepareFileDrop(target,id,source,offer,paths,ct);
    }
    private void StopBackgroundCapture()
    {
        _backgroundCaptureStop?.Cancel();_backgroundCaptureStop?.Dispose();
        _backgroundCaptureStop=null;_backgroundCapture=null;
    }
    private async Task PrepareFileDrop(Guid target,Guid id,Guid source,Guid sourceOffer,IReadOnlyList<string>? paths,CancellationToken ct)
    {
        try
        {
            if(target==_node.LocalId)
            {
                var incoming=await StartTargetAsync(target,id,source,sourceOffer,null,ct);
                await incoming.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
                ct.ThrowIfCancellationRequested();
                CommitTarget(incoming);
                await incoming.Started.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
                _gesture?.Ready(id);
                return;
            }
            if(!_dragOffers.TryGetValue(target,out var offer))
            {
                offer=paths!=null?await Task.Run(()=>_node.CreateOffer(target,paths,DragSourceAccess.WithDesktopFileAccess),ct)
                    :_node.CreateRelayOffer(target,source,await _node.GetOfferAsync(source,sourceOffer,ct));
                if(ct.IsCancellationRequested){_node.RevokeOffer(offer.Id);ct.ThrowIfCancellationRequested();}
                _dragOffers[target]=offer;
            }
            await RequestDrag(target,id,"dragready",()=>_router.SendOrdered(target,new ControlMessage{Kind="prepare2",Id=id,Payload=offer.Id.ToString()}),ct);
            ct.ThrowIfCancellationRequested();
            await RequestDrag(target,id,"started2",()=>_router.SendOrdered(target,new ControlMessage{Kind="commit2",Id=id}),ct);
            _gesture?.Ready(id);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception ex){DragDiagnostics.Failure("drop-target-startup",ex,id);throw;}
    }
    private async void FinishFileDrag(Guid fileDragId,Guid target,int x,int y)
    {
        if(!_dropOnRelease||_fileDragId!=fileDragId)return;
        Guid id=_targetSession;
        var stop=_targetStartupStop;
        var token=stop?.Token??CancellationToken.None;
        var release=_gesture!.Release(target);
        if(release==FileDragRelease.Duplicate)return;
        bool completed=false;
        try
        {
            if(target==_logicalSource)
            {
                if(target!=_node.LocalId)
                    _router.SendOrdered(target,new ControlMessage{Kind="button",Data=1,Flags=1});
                completed=true;
                return;
            }
            if(stop==null||_targetStartup==null||target!=_currentDragTarget)
                throw new IOException("文件未能交给松手时的目标电脑。");
            if(_backgroundCapture is { IsCompletedSuccessfully:true } capture&&capture.Result==(null,Guid.Empty))
            {completed=true;return;}
            if(release!=FileDragRelease.Remote||!_targetStartup.IsCompletedSuccessfully)
                throw new IOException("松手时目标尚未建立原生拖放，本次未复制文件。");
            token.ThrowIfCancellationRequested();
            if(target==_node.LocalId)
            {
                if(_incoming is not {} dropping||dropping.Id!=id||!_router.CanDropFile(target,x,y))
                    throw new IOException("松手时的本机落点已失效。");
                dropping.DropRequested=true;
                _drag.UpdateRemoteButton(false);
                if(!await WaitForDrop(dropping))throw new IOException("本机目标未确认文件投放。");
            }
            else await RequestDrag(target,id,"dropped4",()=>_router.SendOrdered(target,new ControlMessage{Kind="drop4",Id=id,X=x,Y=y}),token);
            completed=true;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_quitting)ShowOperationStatus($"跨屏拖放失败：{ex.Message}");}
        finally
        {
            if(_fileDragId==fileDragId&&ReferenceEquals(stop,_targetStartupStop))
            {
                if(!completed)StopTargetStartup();
                if(_backgroundCapture!=null&&_logicalSource!=_node.LocalId)
                    _router.SendOrdered(_logicalSource,new ControlMessage{Kind="finish-source4",Id=fileDragId});
                else if(_logicalSource!=_node.LocalId&&_logicalSource!=Guid.Empty)
                    _router.SendOrdered(_logicalSource,new ControlMessage{Kind=target==_logicalSource?"finish-source3":"finish-source4",Id=_logicalOffer});
                _router.FinishFileDrag();
                StopBackgroundCapture();
                _targetStartupStop?.Dispose();_targetStartupStop=null;_targetStartup=null;
                _gesture=null;
                _dropOnRelease=false;
                _logicalPaths=null;_logicalOffer=Guid.Empty;_dragOffers.Clear();
            }
        }
    }
    private static async Task<bool> WaitForDrop(IncomingDrag incoming)
    {
        try{await incoming.DropCompleted.Task.WaitAsync(TimeSpan.FromSeconds(4));return true;}
        catch(TimeoutException){return false;}
        catch(OperationCanceledException){return false;}
    }
    private void StopTargetStartup()
    {
        if(_targetStartupStop==null)return;
        _targetStartupStop.Cancel();
        _targetStartupStop.Dispose();_targetStartupStop=null;
        if(_targetStartup?.IsFaulted==true)_= _targetStartup.Exception;
        _targetStartup=null;
        if(_currentDragTarget==_node.LocalId&&_incoming is {} incoming&&incoming.Id==_targetSession)
            incoming.Cancel("鼠标已离开目标屏幕");
        else if(_currentDragTarget!=Guid.Empty&&_currentDragTarget!=_node.LocalId)
            _router.SendOrdered(_currentDragTarget,new ControlMessage{Kind="abort2",Id=_targetSession});
        _gesture?.Leave();
    }
    private async Task CaptureRemoteSource(Guid peer,ControlMessage request)
    {
        bool background=request.Flags==3&&_node.SupportsCaptureAfterCrossing(peer);
        if((background?!_router.HasHeldRemoteSource(peer,request.Id):_router.OwnerId!=peer)
            ||request.Id==Guid.Empty||_sourceCapture!=default||_sourceCaptureStop!=null)return;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        stop.CancelAfter(TimeSpan.FromSeconds(12));
        _sourceCaptureStop=stop;
        _sourceCapture=(peer,request.Id,Guid.Empty);
        FileOffer? offer=null;
        try
        {
            var paths=await CaptureSource(request.Id,stop.Token);
            offer=await Task.Run(()=>_node.CreateOffer(peer,paths,DragSourceAccess.WithDesktopFileAccess),stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if(_sourceCapture!=(peer,request.Id,Guid.Empty)
                ||(background?!_router.HasHeldRemoteSource(peer,request.Id):_router.OwnerId!=peer)
                ||!NativeDragBridge.SystemLeftDown)throw new OperationCanceledException();
            bool preserve=request.Flags==PreserveSource&&_node.SupportsDropOnRelease(peer);
            if(background)
            {
                _sourceCapture=default;
                _resumableSource=(peer,request.Id,offer.Id,paths,DateTime.UtcNow.AddHours(1));
            }
            else if(preserve)SaveResumableSource(peer,request.Id,offer.Id,paths,preserve:true);
            else {_sourceCapture=(peer,request.Id,offer.Id);_sourceCapturePaths=paths;}
            await _node.SendAsync(peer,new ControlMessage{Kind="captured2",Id=request.Id,Payload=offer.Id.ToString(),Data=preserve||background?PreserveSource:0},_lifetime);
        }
        catch(Exception ex)
        {
            if(offer!=null)_node.RevokeOffer(offer.Id);
            if(_sourceCapture.Session==request.Id){_sourceCapture=default;_sourceCapturePaths=null;}
            if(_resumableSource is {} saved&&saved.Peer==peer&&saved.Session==request.Id)
            {
                _router.AbortRemoteHandoff(peer);_resumableSource=null;
            }
            DragDiagnostics.Failure("source-capture",ex);
            LogOnly($"源端拖放失败 [0x{ex.HResult:X8}]：{ex.Message}");
            bool noFile=background&&ex is IOException{InnerException:OperationCanceledException};
            _send(peer,new ControlMessage{Kind="captured2",Id=request.Id,Flags=noFile?0:1,Text=noFile?null:"源端未能准备文件，请检查文件是否仍可访问。"});
        }
        finally
        {
            if(background&&!stop.IsCancellationRequested)_router.ParkAfterSourceCapture(request.Id,peer);
            _sourceCaptureStop=null;
        }
    }
    private void SaveResumableSource(Guid peer,Guid session,Guid offer,IReadOnlyList<string> paths,bool preserve)
    {
        if(preserve)
        {
            if(!_router.HoldRemoteSource(peer))throw new IOException("无法保留来源拖放。");
        }
        else _router.ReleaseSourceDrag();
        _sourceCapture=default;_sourceCapturePaths=null;
        _resumableSource=(peer,session,offer,paths,DateTime.UtcNow.AddHours(1));
    }
    private void AbortSourceCapture()
    {
        _sourceCaptureStop?.Cancel();
        if(_sourceCapture.Offer!=Guid.Empty)_node.RevokeOffer(_sourceCapture.Offer);
        _sourceCapture=default;_sourceCapturePaths=null;
    }
    private async Task<IncomingDrag> StartTargetAsync(Guid peer,Guid id,Guid source,Guid offer,IReadOnlyList<string>? localPaths,CancellationToken ct,Guid diagnosticSession=default,FileOffer? preparedOffer=null)
    {
        ct.ThrowIfCancellationRequested();
        var previous=_incoming;
        if(previous!=null&&!previous.Stop.IsCancellationRequested)throw new IOException("目标已有拖放会话。");
        var incoming=new IncomingDrag(peer,id,_lifetime){DiagnosticId=diagnosticSession==Guid.Empty?id:diagnosticSession};
        _incoming=incoming; // Make the new request cancellable while the old OLE loop unwinds.
        incoming.Stop.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var readyStop=CancellationTokenSource.CreateLinkedTokenSource(ct,incoming.Stop.Token);
            if(previous!=null)await previous.Closed.Task.WaitAsync(TimeSpan.FromSeconds(2),readyStop.Token);
            readyStop.Token.ThrowIfCancellationRequested();
            if(peer!=_node.LocalId&&(_router.Paused||_router.ActiveId!=_node.LocalId||(_router.OwnerId!=Guid.Empty&&_router.OwnerId!=peer)))
                throw new IOException("等待期间目标控制权已变化。");
            RunTarget(incoming,source,offer,localPaths,preparedOffer);
            return incoming;
        }
        catch
        {
            if(ReferenceEquals(_incoming,incoming))_incoming=previous is { }&& !previous.Closed.Task.IsCompleted?previous:null;
            incoming.Close();
            throw;
        }
    }
    private async void RunTarget(IncomingDrag incoming,Guid source,Guid offer,IReadOnlyList<string>? localPaths,FileOffer? preparedOffer)
    {
        try
        {
            var operation=_drag.BeginRemoteDragAsync(source,offer,incoming.Ready,incoming.Commit.Task,incoming.Started,incoming.Stop.Token,localPaths,incoming.DiagnosticId,
                result=>incoming.CopyEnded.TrySetResult(result),preparedOffer);
            try
            {
                await incoming.Started.Task;
                incoming.Stop.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            finally
            {
                if(await operation)incoming.DropCompleted.TrySetResult();
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            DragDiagnostics.Failure("native-target",ex,incoming.DiagnosticId);
            if(!_quitting&&incoming.Started.Task.IsCompletedSuccessfully&&!incoming.Stop.IsCancellationRequested)
                ShowOperationStatus($"原生拖放失败：{ex.Message}");
            else LogOnly($"原生拖放失败 [0x{ex.HResult:X8}]：{ex.Message}");
        }
        finally
        {
            incoming.Ready.TrySetCanceled();incoming.Started.TrySetCanceled();
            incoming.DropCompleted.TrySetCanceled();
            if(ReferenceEquals(_incoming,incoming))_incoming=null;
            incoming.Close();
        }
    }
    private void CommitTarget(IncomingDrag incoming)
    {
        if(!incoming.Ready.Task.IsCompletedSuccessfully||incoming.Stop.IsCancellationRequested||incoming.Commit.Task.IsCompleted)return;
        DragDiagnostics.Cursor(incoming.DiagnosticId,"target-commit");
        incoming.Commit.TrySetResult();
    }
    private async Task PrepareTarget(Guid peer,ControlMessage m)
    {
        IncomingDrag? incoming=null;
        bool ready=false;
        try
        {
            if(_router.Paused||(_router.OwnerId!=Guid.Empty&&_router.OwnerId!=peer)||_router.ActiveId!=_node.LocalId||m.Id==Guid.Empty||!Guid.TryParse(m.Payload,out var offer)||offer==Guid.Empty)
                throw new IOException("目标端不可接管拖放或请求无效。");
            DragDiagnostics.Stage(m.Id,"target-prepare");
            IReadOnlyList<string>? localPaths=null;
            if(m.Kind=="prepare-source3")
            {
                if(_resumableSource is not {} saved||saved.Peer!=peer||saved.Offer!=offer||saved.Expires<=DateTime.UtcNow)
                    throw new IOException("没有与本次拖放匹配的来源文件。");
                localPaths=saved.Paths;
            }
            incoming=await StartTargetAsync(peer,m.Id,peer,offer,localPaths,_lifetime);
            var startupToken=incoming.Stop.Token;
            await incoming.Ready.Task;
            DragDiagnostics.Stage(m.Id,"target-ready");
            await _node.SendAsync(peer,new ControlMessage{Kind="dragready",Id=m.Id},_lifetime);
            ready=true;
            // A startup failure or cancellation can complete Started before Commit.
            await Task.WhenAny(incoming.Commit.Task,incoming.Started.Task).WaitAsync(startupToken);
            // Once committed, use a shorter local deadline than the controller
            // so a stalled native startup can report failure instead of leaving
            // the controller waiting with reverse crossing disabled.
            try{await incoming.Started.Task.WaitAsync(TimeSpan.FromSeconds(2),startupToken);}
            catch(TimeoutException ex){throw new IOException("目标端原生拖放启动超时。",ex);}
            DragDiagnostics.Cursor(m.Id,"target-started");
            await _node.SendAsync(peer,new ControlMessage{Kind="started2",Id=m.Id},_lifetime);
        }
        catch(OperationCanceledException) when(_quitting||incoming?.CancelReason!=null)
        {
            LogOnly("目标端拖放已取消："+(incoming?.CancelReason??"程序退出"));
        }
        catch(Exception ex)
        {
            if(incoming!=null&&ReferenceEquals(_incoming,incoming))incoming.Cancel("目标端启动失败");
            var failure=ex is OperationCanceledException
                ?new OperationCanceledException("目标拖放在启动确认前已结束；请保持左键按住到跨屏完成。",ex):ex;
            DragDiagnostics.Failure(ready?"target-start":"target-prepare",failure,m.Id);
            LogOnly($"目标端拖放失败 [0x{failure.HResult:X8}]：{failure.Message}");
            string text=ready?(failure.InnerException is TimeoutException?"目标端原生拖放启动超时。":"目标端未能启动原生拖放。")
                :"目标端未能准备原生拖放。";
            _send(peer,new ControlMessage{Kind=ready?"started2":"dragready",Id=m.Id,Flags=1,Text=text});
        }
    }
    private void ClearLogicalDrag()
    {
        if(_logicalSource!=Guid.Empty&&_logicalSource!=_node.LocalId&&_logicalOffer!=Guid.Empty)
            _router.SendOrdered(_logicalSource,new ControlMessage{Kind="finish-source3",Id=_logicalOffer});
        _logicalPaths=null;_logicalOffer=Guid.Empty;_gesture=null;_dragOffers.Clear();
    }
    private void CancelDrag()
    {
        _feedbackStop?.Cancel();_feedbackStop?.Dispose();_feedbackStop=null;_feedbackRequest=null;
        if(_sessionController is {} current)
        {
            CancelControllerSession(current);
            _router.FinishFileDrag(cancelNativeSource:false);
        }
        _router.CancelCrossing();_crossStop?.Cancel();_incoming?.Cancel("本机取消操作");_drag.CancelRemoteDrag();
        if(_dropOnRelease)
        {
            StopTargetStartup();
            if(_logicalSource!=Guid.Empty&&_logicalSource!=_node.LocalId)
                _router.SendOrdered(_logicalSource,new ControlMessage{Kind="finish-source4",Id=_backgroundCapture==null?_logicalOffer:_fileDragId});
            StopBackgroundCapture();
            _router.FinishFileDrag();_dropOnRelease=false;
        }
        AbortSourceCapture();_resumableSource=null;
        if(_currentDragTarget!=Guid.Empty&&_currentDragTarget!=_node.LocalId)
            _router.SendOrdered(_currentDragTarget,new ControlMessage{Kind="abort2",Id=_targetSession});
        ClearLogicalDrag();
    }

    internal void Cancel() => CancelDrag();
    internal Task StopAsync()=>_stopTask??=StopCore();
    private async Task StopCore()
    {
        if(_disposed)return;
        _stopping=true;
        // Capture the live native source before cancellation continuations can
        // retire their logical records. Its actual OLE exit remains observable.
        Task nativeExit=_drag.EndCurrentSourceAsync(_lifetime);
        foreach(var source in _sessionSources.Values)source.Stop.Cancel();
        _router.SetPaused(true);
        CancelDrag();
        await nativeExit;
        _router.ReleaseSourceButtonsAfterExit();
        // Flush accepted-copy authorization releases while the transport still
        // exists. InputRouter.Dispose deliberately stops its queued sends.
        foreach(var copy in new List<SessionCopy>(_sessionCopies.Values))
        {
            if(copy.Request.SourceId==_node.LocalId||copy.SourceOffer==Guid.Empty)continue;
            try
            {
                await _node.SendAsync(copy.Request.SourceId,new ControlMessage{Kind="filedrag1",FileDrag=copy.Request with
                    {Action=FileDragAction.ReleaseOffer,OfferId=copy.SourceOffer}},_lifetime);
            }
            catch(Exception ex){DragDiagnostics.Failure("shutdown-copy-release",ex,copy.Request.SessionId);}
        }
        Dispose();
    }
    public void Dispose()
    {
        if(_disposed)return;
        _disposed=true;
        CancelDrag();
        foreach(var copy in _sessionCopies.Values)copy.Authorization?.Dispose();
        _sessionCopies.Clear();
        foreach(var source in _sessionSources.Values)
        {
            try{_drag.EndSource(source.Request.SessionId,source.Request.ControllerId,false);}catch(Exception ex){LogOnly(ex.Message);}
            if(source.Offer is {} offer)_node.RevokeOffer(offer.Id);
            source.Dispose();
        }
        _sessionSources.Clear();
        _router.LocalPointerMoved-=_drag.UpdatePointer;
        _router.EdgeCrossing-=OnEdgeCrossing;
        _router.FileDragCrossed-=OnCrossed;
        _router.DragEdgeRetreated-=OnRetreated;
        _router.RemoteLeftChanged-=OnRemoteLeftChanged;
        _router.PhysicalLeftChanged-=OnPhysicalLeftChanged;
        _router.FileDragReleased-=OnReleased;
        _router.CancelDragRequested-=OnCancelRequested;
        _node.PeersChanged-=OnSessionPeersChanged;
        _router.SessionSourceHeld-=OnSessionSourceHeld;
        _router.SessionSourceCancelRequested-=OnSessionSourceCancelRequested;
    }
}

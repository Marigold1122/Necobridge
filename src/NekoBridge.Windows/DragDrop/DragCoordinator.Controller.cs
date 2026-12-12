using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

internal sealed partial class DragCoordinator
{
    private sealed record SessionFiles(IReadOnlyList<string>? Paths,FileOffer? Offer);
    private sealed class SessionController(FileDragGesture gesture,CancellationToken lifetime) : IDisposable
    {
        internal readonly FileDragGesture Gesture=gesture;
        internal readonly long StartedAt=Stopwatch.GetTimestamp();
        internal readonly CancellationTokenSource Stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal Task<SessionFiles>? Files;
        internal CancellationTokenSource? HoverStop;
        internal FileDragMessage? Hover;
        internal FileDragMessage? Feedback;
        internal int ItemCount;
        internal readonly Dictionary<Guid,FileOffer> Offers=new();
        private bool disposed;
        public void Dispose(){if(disposed)return;disposed=true;HoverStop?.Cancel();HoverStop?.Dispose();Stop.Cancel();Stop.Dispose();}
    }
    private sealed class SessionCopy(FileDragMessage request,Guid sourceOffer,IDisposable? authorization)
    {
        internal readonly FileDragMessage Request=request;
        internal readonly Guid SourceOffer=sourceOffer;
        internal readonly IDisposable? Authorization=authorization;
        internal FileDragMessage? Result;
        internal bool OwnershipTransferred;
        internal bool DecisionUnknown;
        internal bool LastConnected;
    }
    private SessionController? _sessionController;
    private readonly Dictionary<Guid,SessionCopy> _sessionCopies=new();
    private readonly Dictionary<(Guid Session,long Epoch,FileDragAction Action),(FileDragMessage Request,TaskCompletionSource<FileDragMessage> Reply)> _sessionReplies=new();

    private bool SessionCapable(Guid peer)=>peer==_node.LocalId
        ?_node.LocalDevice.FileDragProtocol==FileDragMessage.CurrentVersion:_node.SupportsFileDragProtocol(peer);

    private bool CrossSession(Guid id,Guid source,Guid target)
    {
        if(_sessionController==null&&!_router.UsesSessionFileDrag(id))return false;
        var current=_sessionController;
        if(current==null||current.Gesture.SessionId!=id)
        {
            if(current!=null)CancelControllerSession(current);
            current=new SessionController(new FileDragGesture(id,_node.LocalId,source),_lifetime);
            _sessionController=current;
            DragDiagnostics.DesktopContext(id,"controller");
        }
        LeaveControllerHover(current);
        if(target==source){current.Gesture.ReturnToSource();TraceController(current,"crossed",target);return true;}
        if(!current.Gesture.Enter(target,Guid.NewGuid()))return true;
        TraceController(current,"crossed",target);
        if(!SessionCapable(target))
        {
            ShowOperationStatus($"目标电脑“{_node.RemoteDevice(target)?.Name??target.ToString("N")}”需要更新后才能接收新版文件拖放。");return true;
        }
        current.Files??=ReadSessionFiles(current);
        var hover=current.Gesture.Hover!;
        current.HoverStop=CancellationTokenSource.CreateLinkedTokenSource(current.Stop.Token);
        PublishFeedback(current);
        _=PrepareControllerHover(current,hover,current.HoverStop.Token);
        return true;
    }

    private async Task<SessionFiles> ReadSessionFiles(SessionController current)
    {
        var gesture=current.Gesture;
        var token=current.Stop.Token;
        if(gesture.SourceId==_node.LocalId)
        {
            try
            {
                var paths=await CaptureSource(gesture.SessionId,token);
                token.ThrowIfCancellationRequested();
                if(!gesture.ConfirmFiles())throw new OperationCanceledException();
                _drag.BindSource(gesture.SessionId,_node.LocalId);
                TraceController(current,"files-identified",current.Gesture.Hover?.PeerId??Guid.Empty);
                current.ItemCount=paths.Count;PublishFeedback(current);
                return new(paths,null);
            }
            catch(NoFileDragException) when(!token.IsCancellationRequested)
            {return new(null,null);}
            finally{if(!token.IsCancellationRequested)_router.ParkAfterSourceCapture(gesture.SessionId);}
        }
        var request=BaseSession(gesture) with {Action=FileDragAction.CaptureSource};
        var reply=await RequestSession(request,FileDragAction.SourceFiles,token);
        if(!reply.FilesFound)return new(null,null);
        if(!gesture.ConfirmFiles())throw new OperationCanceledException();
        TraceController(current,"files-identified",current.Gesture.Hover?.PeerId??Guid.Empty);
        var offer=await _node.GetOfferAsync(gesture.SourceId,reply.OfferId,token);
        TraceController(current,"manifest-ready",gesture.Hover?.PeerId??Guid.Empty);
        return new(null,offer);
    }

    private async Task PrepareControllerHover(SessionController current,FileDragHover hover,CancellationToken token)
    {
        try
        {
            var files=await current.Files!.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if(files.Paths==null&&files.Offer==null)return;
            if(current.ItemCount==0)current.ItemCount=files.Paths?.Count??files.Offer!.ItemCount;
            PublishFeedback(current);
            Guid provider,offerId;
            if(hover.PeerId==_node.LocalId)
            {
                provider=current.Gesture.SourceId;
                offerId=files.Offer!.Id;
            }
            else
            {
                if(!current.Offers.TryGetValue(hover.PeerId,out var offer))
                {
                    offer=files.Paths!=null
                        ?await Task.Run(()=>_node.CreateOffer(hover.PeerId,files.Paths,DragSourceAccess.WithDesktopFileAccess,token),token)
                        :_node.CreateRelayOffer(hover.PeerId,current.Gesture.SourceId,files.Offer!);
                    if(token.IsCancellationRequested){_node.RevokeOffer(offer.Id);token.ThrowIfCancellationRequested();}
                    current.Offers.Add(hover.PeerId,offer);
                }
                provider=_node.LocalId;offerId=offer.Id;
            }
            if(!ReferenceEquals(_sessionController,current)||current.Gesture.Hover?.OperationId!=hover.OperationId)return;
            var snapshot=_router.CurrentFileDragSnapshot(current.Gesture.SessionId,hover.PeerId);
            if(snapshot==null||snapshot.InputSequence<=0)return;
            var request=BaseSession(current.Gesture) with
            {
                Action=FileDragAction.PrepareHover,TargetId=hover.PeerId,HoverEpoch=hover.Epoch,ProviderId=provider,OfferId=offerId,
                InputSequence=snapshot.InputSequence,GeometryId=snapshot.GeometryId,X=snapshot.X,Y=snapshot.Y
            };
            current.Hover=request;
            await RequestSession(request,FileDragAction.HoverReady,token);
            token.ThrowIfCancellationRequested();
            if(ReferenceEquals(_sessionController,current))current.Gesture.Ready(hover.OperationId);
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(!token.IsCancellationRequested&&ReferenceEquals(_sessionController,current)&&current.Gesture.Hover?.OperationId==hover.OperationId)
            {
                DragDiagnostics.Failure("prepare-hover",ex,current.Gesture.SessionId);
                if(current.Gesture.FilesIdentified)ShowOperationStatus("目标拖放准备失败："+ex.Message);
                else LogOnly("文件观察结束："+ex.Message);
                CollectSessionDiagnostics(BaseSession(current.Gesture) with {TargetId=hover.PeerId});
            }
        }
    }

    private async void ReleaseControllerSession(FileDragReleaseSnapshot released)
    {
        var current=_sessionController;
        if(current==null||current.Gesture.SessionId!=released.SessionId)return;
        var result=current.Gesture.Release(released.TargetId);
        if(result==FileDragRelease.Duplicate)return;
        DragDiagnostics.Session(_node.LocalId,BaseSession(current.Gesture) with {TargetId=released.TargetId,
            HoverEpoch=current.Gesture.HoverEpoch,InputSequence=released.InputSequence,GeometryId=released.GeometryId,
            FilesFound=current.Gesture.FilesIdentified},"released",Stopwatch.GetElapsedTime(current.StartedAt).TotalMilliseconds);
        SessionCopy? copy=null;
        bool accepted=false;
        bool unknown=false;
        try
        {
            if(result==FileDragRelease.Source)
            {
                if(released.TargetId!=_node.LocalId)
                    _router.SendOrdered(released.TargetId,new ControlMessage{Kind="button",Data=1,Flags=1});
                return;
            }
            if(current.Files is {IsCompletedSuccessfully:true} filesTask&&filesTask.Result is {Paths:null,Offer:null})return;
            if(!current.Gesture.FilesIdentified)return;
            if(result!=FileDragRelease.Remote||current.Hover is not {} hover)
                throw new IOException("松手时目标尚未建立原生拖放，本次未复制文件。");
            var request=hover with {Action=FileDragAction.RequestDrop,DropId=Guid.NewGuid(),X=released.X,Y=released.Y,
                InputSequence=released.InputSequence,GeometryId=released.GeometryId};
            IDisposable? authorization=hover.ProviderId==_node.LocalId?_node.RetainOffer(hover.OfferId):null;
            copy=new SessionCopy(request,current.Files!.Result.Offer?.Id??Guid.Empty,authorization);
            copy.LastConnected=_node.IsConnected(request.TargetId);
            _sessionCopies.Add(request.DropId,copy);
            var reply=await RequestSession(request,FileDragAction.DropResult,current.Stop.Token);
            accepted=reply.State is FileCopyState.Accepted or FileCopyState.Succeeded or FileCopyState.Failed;
            unknown=reply.State is FileCopyState.Unknown or FileCopyState.Pending;
            if(!accepted)throw new IOException(reply.Error??"目标未接受本次投放。");
            if(reply.State is FileCopyState.Succeeded or FileCopyState.Failed)copy.Result=reply;
        }
        catch(OperationCanceledException){unknown=copy!=null;}
        catch(Exception ex)
        {
            unknown=unknown||copy!=null&&ex is TimeoutException;
            if(!_quitting)ShowOperationStatus("跨屏投放未完成："+ex.Message);
            CollectSessionDiagnostics(BaseSession(current.Gesture) with {TargetId=released.TargetId});
        }
        finally
        {
            await EndControllerSource(current,released.TargetId==current.Gesture.SourceId,accepted||unknown);
            if(ReferenceEquals(_sessionController,current))
            {
                _sessionController=null;
                _router.FinishFileDrag(cancelNativeSource:false);
            }
            if(!accepted&&!unknown)LeaveControllerHover(current);
            foreach(var offer in current.Offers.Values)_node.RetireOffer(offer.Id);
            current.Dispose();
            TraceController(current,"gesture-cleaned",released.TargetId);
            if(copy!=null)
            {
                copy.OwnershipTransferred=true;
                copy.DecisionUnknown=unknown;
                if(!accepted&&!unknown)_sessionCopies.Remove(copy.Request.DropId);
                if(!accepted&&!unknown)copy.Authorization?.Dispose();
                else FinishControllerCopy(copy);
            }
        }
    }

    private void FinishControllerCopy(SessionCopy copy)
    {
        if(!copy.OwnershipTransferred||copy.Result is not {} result)return;
        if(!_sessionCopies.Remove(copy.Request.DropId))return;
        copy.Authorization?.Dispose();
        if(copy.Request.SourceId!=_node.LocalId&&copy.SourceOffer!=Guid.Empty)
            SendSession(copy.Request with {Action=FileDragAction.ReleaseOffer,OfferId=copy.SourceOffer});
        if(result.State!=FileCopyState.Succeeded)ShowOperationStatus(result.Error??"目标文件提取失败；来源文件保留。");
    }

    private async Task EndControllerSource(SessionController current,bool returned,bool accepted)
    {
        try
        {
            if(current.Gesture.SourceId==_node.LocalId)
            {
                await _drag.EndSourceAsync(current.Gesture.SessionId,_node.LocalId,returned,_lifetime);
                if(!returned)_router.ReleaseSessionSourceButton(current.Gesture.SessionId);
            }
            else SendSession(BaseSession(current.Gesture) with {Action=FileDragAction.EndSource,ReturnedToSource=returned,State=accepted?FileCopyState.Accepted:FileCopyState.None});
        }
        catch(Exception ex){DragDiagnostics.Failure("source-end",ex,current.Gesture.SessionId);ShowOperationStatus("来源拖动未能结束："+ex.Message);}
    }

    private void LeaveControllerHover(SessionController current)
    {
        current.HoverStop?.Cancel();current.HoverStop?.Dispose();current.HoverStop=null;
        if((current.Hover??current.Feedback) is {} hover)SendSession(hover with {Action=FileDragAction.LeaveHover});
        current.Feedback=null;current.Hover=null;
        current.Gesture.Leave();
    }

    private void CancelControllerSession(SessionController current)
    {
        TraceController(current,"cancel-request",current.Gesture.Hover?.PeerId??Guid.Empty);
        if(current.Gesture.Released)
        {
            // The pending decision owns its authorization until it is known or
            // classified unknown. New input can end the gesture immediately.
            if(ReferenceEquals(_sessionController,current))_sessionController=null;
            current.Stop.Cancel();
            return;
        }
        LeaveControllerHover(current);
        _=EndControllerSource(current,false,false);
        foreach(var offer in current.Offers.Values)_node.RetireOffer(offer.Id);
        if(ReferenceEquals(_sessionController,current))_sessionController=null;
        current.Dispose();
    }

    private FileDragMessage BaseSession(FileDragGesture gesture)=>new()
    {
        Version=FileDragMessage.CurrentVersion,SessionId=gesture.SessionId,ControllerId=_node.LocalId,
        SourceId=gesture.SourceId,InputEpochId=_node.LocalDevice.InputEpochId
    };
    private void TraceController(SessionController current,string stage,Guid target)
        =>DragDiagnostics.Session(_node.LocalId,(current.Hover??BaseSession(current.Gesture)) with {
            TargetId=target,HoverEpoch=current.Gesture.HoverEpoch,FilesFound=current.Gesture.FilesIdentified},stage,
            Stopwatch.GetElapsedTime(current.StartedAt).TotalMilliseconds);

    private async Task<FileDragMessage> RequestSession(FileDragMessage request,FileDragAction response,CancellationToken token)
    {
        var key=(request.SessionId,request.HoverEpoch,response);
        var reply=new TaskCompletionSource<FileDragMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sessionReplies.Add(key,(request,reply));
        try
        {
            SendSession(request);
            var result=await reply.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
            if(result.State==FileCopyState.Rejected&&response!=FileDragAction.DropResult)throw new IOException(result.Error??"对端拒绝本次拖放。");
            return result;
        }
        finally{_sessionReplies.Remove(key);}
    }

    private void ReceiveControllerSession(FileDragMessage packet)
    {
        if(packet.ControllerId!=_node.LocalId)return;
        if(packet.State is FileCopyState.Rejected or FileCopyState.Failed or FileCopyState.Unknown)CollectSessionDiagnostics(packet);
        if(_sessionReplies.TryGetValue((packet.SessionId,packet.HoverEpoch,packet.Action),out var pending)
            &&Matches(pending.Request,packet)&&(packet.Action==FileDragAction.SourceFiles||pending.Request.OfferId==packet.OfferId)
            &&(packet.Action!=FileDragAction.DropResult||pending.Request.DropId==packet.DropId))pending.Reply.TrySetResult(packet);
        if(packet.Action is FileDragAction.CopyResult or FileDragAction.DropResult&&_sessionCopies.TryGetValue(packet.DropId,out var copy)
            &&Matches(copy.Request,packet)&&copy.Request.OfferId==packet.OfferId)
        {
            if(packet.State is FileCopyState.Succeeded or FileCopyState.Failed or FileCopyState.Rejected or FileCopyState.Unknown)
            {copy.Result=packet;FinishControllerCopy(copy);}
            else if(packet.State==FileCopyState.Accepted)copy.DecisionUnknown=false;
        }
    }

    private void OnSessionPeersChanged()=>UI(CheckSessionPeers);
    private void CheckSessionPeers()
    {
        if(_feedbackRequest is {} feedback&&feedback.ControllerId!=_node.LocalId&&!_node.IsConnected(feedback.ControllerId))
            HideTargetFeedback(feedback);
        if(_sessionController is {} gesture&&(!SessionCapable(gesture.Gesture.SourceId)
            ||gesture.Hover is {} hover&&!SessionCapable(hover.TargetId)))
        {
            CancelControllerSession(gesture);
            _router.FinishFileDrag(cancelNativeSource:false);
        }
        foreach(var copy in new List<SessionCopy>(_sessionCopies.Values))
        {
            bool connected=_node.IsConnected(copy.Request.TargetId);
            if(!connected)copy.DecisionUnknown=true;
            else if(!copy.LastConnected&&SessionCapable(copy.Request.TargetId))
            {
                // Reconnection only queries the original DropId. It never sends
                // RequestDrop again and cannot create another copy.
                SendSession(copy.Request with {Action=FileDragAction.QueryDrop});
            }
            copy.LastConnected=connected;
        }
        foreach(var source in new List<SessionSource>(_sessionSources.Values))
        {
            if(_node.IsConnected(source.Request.ControllerId))continue;
            if(!source.Ended)_=EndDisconnectedSource(source);
            else
            {
                // The task's controller can no longer report completion. Close
                // new reads; Retire/lease release leaves an already opened file
                // stream intact, rather than deleting or moving source data.
                if(source.Offer is {} offer)_node.RetireOffer(offer.Id);
                _sessionSources.Remove(source.Request.SessionId);source.Dispose();
            }
        }
    }
    private async Task EndDisconnectedSource(SessionSource source)
    {
        try{await EndSessionSource(source.Request.ControllerId,source.Request with {Action=FileDragAction.EndSource});}
        catch(Exception ex){DragDiagnostics.Failure("source-disconnect",ex,source.Request.SessionId);}
    }
}

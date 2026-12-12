using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

internal sealed partial class DragCoordinator
{
    private sealed record TargetHover(FileDragMessage Request, IncomingDrag Native);
    private TargetHover? _sessionTarget;
    private readonly FileDropJournal _dropResults = new();
    private readonly Dictionary<Guid,(Guid Scope,Guid Session,long Epoch,long Sequence,bool Left,bool Preview)> _hoverEpochs = new();

    private async void HandleSessionMessage(Guid peer,FileDragMessage message)
    {
        DragDiagnostics.Session(_node.LocalId,message,"receive");
        try
        {
            switch(message.Action)
            {
                case FileDragAction.SourceFeedback:
                    if(_sessionController is {} current&&current.Gesture.SessionId==message.SessionId&&current.Gesture.SourceId==message.SourceId&&!current.Gesture.Released)
                    {current.ItemCount=message.ItemCount;PublishFeedback(current);}
                    break;
                case FileDragAction.HoverFeedback:ShowTargetFeedback(peer,message);break;
                case FileDragAction.SourceFiles:case FileDragAction.HoverReady:case FileDragAction.DropResult:case FileDragAction.CopyResult:
                    ReceiveControllerSession(message);break;
                case FileDragAction.CaptureSource:await CaptureSessionSource(peer,message);break;
                case FileDragAction.EndSource:await EndSessionSource(peer,message);break;
                case FileDragAction.ReleaseOffer:ReleaseSessionOffer(peer,message);break;
                case FileDragAction.PrepareHover: await PrepareSessionTarget(peer,message); break;
                case FileDragAction.LeaveHover:
                    HideTargetFeedback(message);
                    if(_hoverEpochs.TryGetValue(peer,out var pending)&&pending.Scope==message.InputEpochId
                        &&pending.Session==message.SessionId&&pending.Epoch==message.HoverEpoch)
                        _hoverEpochs[peer]=(pending.Scope,pending.Session,pending.Epoch,pending.Sequence,true,false);
                    if(_sessionTarget is {} leaving&&Matches(leaving.Request,message))
                    {
                        if(!leaving.Native.DropRequested)leaving.Native.Cancel("已离开当前悬停代次");
                        _sessionTarget=null;
                    }
                    break;
                case FileDragAction.RequestDrop: await DropSessionTarget(peer,message); break;
                case FileDragAction.QueryDrop:
                    var result=_dropResults.Find(message);
                    ReplySession(message,FileDragAction.DropResult,result?.State??FileCopyState.Unknown,result?.Error??"当前进程没有该投放的结果，未重新执行复制。");
                    break;
                default:
                    throw new InvalidDataException("当前文件拖放事件尚未接入会话协调器。");
            }
        }
        catch(OperationCanceledException){LogOnly("文件拖放会话已取消。");}
        catch(Exception ex)
        {
            DragDiagnostics.Failure("session-"+message.Action,ex,message.SessionId);
            LogOnly("文件拖放会话失败："+ex.Message);
            if(message.Action==FileDragAction.CaptureSource)
                SendSession(message with {Action=FileDragAction.SourceFiles,State=FileCopyState.Rejected,Error="来源无法接管本次文件手势。"});
            else if(message.Action==FileDragAction.RequestDrop)
            {
                var known=_dropResults.Find(message);
                ReplySession(message,FileDragAction.DropResult,known?.State??FileCopyState.Rejected,
                    known?.Error??"投放请求无法处理，未启动额外复制。");
            }
        }
    }

    private async Task PrepareSessionTarget(Guid peer,FileDragMessage request)
    {
        DragDiagnostics.DesktopContext(request.SessionId,"target");
        if(request.TargetId!=_node.LocalId||request.GeometryId!=_node.LocalDevice.GeometryId)
        {ReplySession(request,FileDragAction.HoverReady,FileCopyState.Rejected,"目标屏幕配置已变化。");return;}
        var scope=(peer==_node.LocalId?_node.LocalDevice:_node.RemoteDevice(peer))?.InputEpochId??Guid.Empty;
        if(scope==Guid.Empty||request.InputEpochId!=scope)
            throw new InvalidDataException("悬停输入实例不匹配。");
        if(_sessionTarget is {} repeated&&Matches(repeated.Request,request))
        {
            if(repeated.Request!=request)throw new InvalidDataException("同一悬停代次不能更换文件授权。");
            if(repeated.Native.Started.Task.IsCompletedSuccessfully)
                ReplySession(request,FileDragAction.HoverReady,FileCopyState.Accepted);
            return;
        }
        if(request.InputSequence<=0)throw new InvalidDataException("悬停缺少输入序号。");
        if(_hoverEpochs.TryGetValue(peer,out var latest)&&latest.Scope==scope
            &&(request.InputSequence<latest.Sequence||request.SessionId==latest.Session&&(request.HoverEpoch<latest.Epoch||request.HoverEpoch==latest.Epoch&&(!latest.Preview||latest.Left))))
        {ReplySession(request,FileDragAction.HoverReady,FileCopyState.Rejected,"悬停代次已过期。");return;}
        _hoverEpochs[peer]=(scope,request.SessionId,request.HoverEpoch,request.InputSequence,false,false);
        if(_sessionTarget is {} old&&!old.Native.DropRequested)old.Native.Cancel("切换悬停代次");
        IncomingDrag? incoming=null;
        TargetHover? hover=null;
        try
        {
            // A controller receiving the drop already fetched this manifest from
            // the source. Only its own current hover can reuse the local copy.
            FileOffer? manifest=null;
            if(peer==_node.LocalId)
            {
                if(_sessionController is not { Files: { IsCompletedSuccessfully:true } files } controller
                    ||controller.Hover!=request||request.ProviderId!=controller.Gesture.SourceId
                    ||files.Result.Offer is not {} offer||offer.Id!=request.OfferId)
                    throw new OperationCanceledException();
                manifest=offer;
            }
            incoming=await StartTargetAsync(peer,Guid.NewGuid(),request.ProviderId==Guid.Empty?peer:request.ProviderId,
                request.OfferId,null,_lifetime,diagnosticSession:request.SessionId,preparedOffer:manifest);
            if(!Current())
                throw new OperationCanceledException();
            hover=new TargetHover(request,incoming);
            _sessionTarget=hover;
            await incoming.Ready.Task;
            if(!ReferenceEquals(_sessionTarget,hover)||!Current())throw new OperationCanceledException();
            CommitTarget(incoming);
            await incoming.Started.Task;
            if(!ReferenceEquals(_sessionTarget,hover)||!Current())throw new OperationCanceledException();
            ReplySession(request,FileDragAction.HoverReady,FileCopyState.Accepted);
        }
        catch(Exception ex)
        {
            if(incoming!=null&&!incoming.DropRequested)incoming.Cancel("悬停未能建立");
            if(ReferenceEquals(_sessionTarget,hover))_sessionTarget=null;
            ReplySession(request,FileDragAction.HoverReady,FileCopyState.Rejected,ex is OperationCanceledException?"悬停已离开。":"目标未能建立原生拖放。");
        }
        bool Current()=>_hoverEpochs.TryGetValue(peer,out var installed)&&installed.Scope==scope
            &&installed.Session==request.SessionId&&installed.Epoch==request.HoverEpoch&&!installed.Left;
    }

    private async Task DropSessionTarget(Guid peer,FileDragMessage request)
    {
        if(!_dropResults.Begin(request,out var result))
        {ReplySession(request,FileDragAction.DropResult,result.State,result.Error);return;}
        var hover=_sessionTarget;
        bool validInput=_router.CanDropFile(peer,request.X,request.Y,request.InputSequence,request.GeometryId);
        if(hover==null||!Matches(hover.Request,request)||hover.Request.OfferId!=request.OfferId
            ||!hover.Native.Started.Task.IsCompletedSuccessfully||hover.Native.DropRequested||!validInput)
        {
            DragDiagnostics.Stage(request.SessionId,validInput?"session-drop-hover-rejected":"session-drop-input-rejected");
            result=_dropResults.Complete(request.DropId,FileCopyState.Rejected,"松手时的原生悬停或输入位置已失效。");
            ReplySession(request,FileDragAction.DropResult,result.State,result.Error);
            return;
        }
        hover.Native.DropRequested=true;
        _drag.UpdateRemoteButton(false);
        if(!await WaitForDrop(hover.Native))
        {
            hover.Native.Cancel("原生投放未被确认");
            if(hover.Native.Closed.Task.IsCompleted)
            {
                result=_dropResults.Complete(request.DropId,FileCopyState.Rejected,"Windows 未接受本次投放。");
                ReplySession(request,FileDragAction.DropResult,result.State,result.Error);
            }
            else
            {
                ReplySession(request,FileDragAction.DropResult,FileCopyState.Pending,"Windows 投放尚未结束，正在等待取消或接受结果，未重新执行复制。");
                _=FinishPendingDecision(request,hover);
            }
            return;
        }
        _dropResults.Complete(request.DropId,FileCopyState.Accepted);
        if(ReferenceEquals(_sessionTarget,hover))_sessionTarget=null;
        ReplySession(request,FileDragAction.DropResult,FileCopyState.Accepted);
        _=ObserveSessionCopy(request,hover.Native.CopyEnded.Task);
    }

    private async Task FinishPendingDecision(FileDragMessage request,TargetHover hover)
    {
        try
        {
            await hover.Native.Closed.Task.WaitAsync(_lifetime);
            bool accepted=hover.Native.DropCompleted.Task.IsCompletedSuccessfully;
            var state=accepted?FileCopyState.Accepted:FileCopyState.Rejected;
            _dropResults.Complete(request.DropId,state);
            if(ReferenceEquals(_sessionTarget,hover))_sessionTarget=null;
            ReplySession(request,FileDragAction.DropResult,state);
            if(accepted)await ObserveSessionCopy(request,hover.Native.CopyEnded.Task);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){DragDiagnostics.Failure("pending-drop",ex,request.SessionId);}
    }

    private async Task ObserveSessionCopy(FileDragMessage request,Task<NativeCopyResult> extraction)
    {
        // Awaiting this result never retains the input gesture or cancels when
        // the pointer leaves. Only process lifetime ends this observation.
        try
        {
            var outcome=await extraction.WaitAsync(_lifetime);
            var state=outcome.Succeeded?FileCopyState.Succeeded:FileCopyState.Failed;
            string? error=outcome.Succeeded?null:$"Windows 文件提取失败，0x{outcome.HResult:X8}；可能已有部分项目完成。";
            _dropResults.Complete(request.DropId,state,error);
            ReplySession(request,FileDragAction.CopyResult,state,error);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){DragDiagnostics.Failure("copy-result",ex,request.SessionId);}
    }

    private void ReplySession(FileDragMessage request,FileDragAction action,FileCopyState state,string? error=null)
        => SendSession(request with {Action=action,State=state,Error=error});

    private static bool Matches(FileDragMessage current,FileDragMessage incoming)
        => current.SessionId==incoming.SessionId&&current.ControllerId==incoming.ControllerId
            &&current.SourceId==incoming.SourceId&&current.TargetId==incoming.TargetId
            &&current.HoverEpoch==incoming.HoverEpoch&&current.InputEpochId==incoming.InputEpochId;
}

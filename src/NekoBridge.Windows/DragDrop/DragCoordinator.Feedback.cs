using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

internal sealed partial class DragCoordinator
{
    private FileDragMessage? _feedbackRequest;
    private CancellationTokenSource? _feedbackStop;
    private bool SupportsEarlyFeedback(Guid peer)=>_node.LocalDevice.EarlyDragFeedback
        &&(peer==_node.LocalId||_node.RemoteDevice(peer)?.EarlyDragFeedback==true);

    private void PublishFeedback(SessionController current)
    {
        if(current.Gesture.Released||current.ItemCount<1||current.Gesture.Hover is not {} hover
            ||!SupportsEarlyFeedback(hover.PeerId)||current.Feedback?.HoverEpoch==hover.Epoch)return;
        var snapshot=_router.CurrentFileDragSnapshot(current.Gesture.SessionId,hover.PeerId);
        if(snapshot==null||snapshot.InputSequence<=0)return;
        current.Feedback=BaseSession(current.Gesture) with
        {
            Action=FileDragAction.HoverFeedback,TargetId=hover.PeerId,HoverEpoch=hover.Epoch,ItemCount=current.ItemCount,
            InputSequence=snapshot.InputSequence,GeometryId=snapshot.GeometryId,X=snapshot.X,Y=snapshot.Y
        };
        SendSession(current.Feedback);
    }
    private void ShowTargetFeedback(Guid peer,FileDragMessage request)
    {
        if(!SupportsEarlyFeedback(peer)||request.TargetId!=_node.LocalId||request.GeometryId!=_node.LocalDevice.GeometryId
            ||request.InputSequence<=0||_router.Paused||_router.ActiveId!=_node.LocalId
            ||peer!=_node.LocalId&&_router.OwnerId!=peer)return;
        Guid scope=(peer==_node.LocalId?_node.LocalDevice:_node.RemoteDevice(peer))?.InputEpochId??Guid.Empty;
        if(scope==Guid.Empty||request.InputEpochId!=scope)throw new InvalidDataException("Feedback input epoch mismatch.");
        if(_hoverEpochs.TryGetValue(peer,out var latest)&&latest.Scope==scope
            &&(request.InputSequence<latest.Sequence||request.SessionId==latest.Session&&request.HoverEpoch<=latest.Epoch))return;
        _hoverEpochs[peer]=(scope,request.SessionId,request.HoverEpoch,request.InputSequence,false,true);
        _feedbackStop?.Cancel();_feedbackStop?.Dispose();
        _feedbackRequest=request;
        _feedbackStop=CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _=ShowFeedback(request,_feedbackStop.Token);
    }
    private async Task ShowFeedback(FileDragMessage request,CancellationToken token)
    {
        try{await _drag.ShowFeedbackPreviewAsync(request.SessionId,request.ItemCount,token);}
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception ex){DragDiagnostics.Failure("early-feedback",ex,request.SessionId);LogOnly("Drag feedback failed: "+ex.Message);}
    }
    private void HideTargetFeedback(FileDragMessage request)
    {
        if(_feedbackRequest is not {} showing||!Matches(showing,request))return;
        _feedbackStop?.Cancel();_feedbackStop?.Dispose();_feedbackStop=null;_feedbackRequest=null;
    }
}

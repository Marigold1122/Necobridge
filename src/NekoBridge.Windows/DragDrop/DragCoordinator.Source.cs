using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

internal sealed partial class DragCoordinator
{
    private sealed class SessionSource(FileDragMessage request,CancellationToken lifetime) : IDisposable
    {
        internal readonly FileDragMessage Request=request;
        internal readonly CancellationTokenSource Stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal FileOffer? Offer;
        internal FileDragMessage? Result;
        internal IDisposable? CopyLease;
        internal bool Ended;
        private bool disposed;
        public void Dispose(){if(disposed)return;disposed=true;Stop.Cancel();Stop.Dispose();CopyLease?.Dispose();CopyLease=null;}
    }
    private readonly Dictionary<Guid,SessionSource> _sessionSources=new();

    private void OnSessionSourceHeld(Guid controller,Guid id)
    {
        try{_drag.BindSource(id,controller);}
        catch(IOException){ /* An ordinary held button need not own native capture. */ }
        catch(Exception ex){DragDiagnostics.Failure("source-hold",ex,id);}
    }
    private void OnSessionSourceCancelRequested(Guid controller,Guid id)
    {
        try{_drag.RequestSourceCancel(id,controller);}
        catch(Exception ex){DragDiagnostics.Failure("source-cancel-request",ex,id);}
        UI(()=>EndSourceAfterInputCancellation(controller,id));
    }
    private async void EndSourceAfterInputCancellation(Guid controller,Guid id)
    {
        try
        {
            if(_sessionSources.TryGetValue(id,out var source))
                await EndSessionSource(controller,source.Request with {Action=FileDragAction.EndSource});
            else
            {
                await _drag.EndSourceAsync(id,controller,false,_lifetime);
                _router.ForgetSessionSource(controller,id,releaseNativeButton:true);
            }
        }
        catch(Exception ex){DragDiagnostics.Failure("source-input-cancel",ex,id);ShowOperationStatus("来源按键释放失败："+ex.Message);}
    }

    private async Task CaptureSessionSource(Guid controller,FileDragMessage request)
    {
        if(_sessionSources.TryGetValue(request.SessionId,out var repeated))
        {
            if(repeated.Request!=request)throw new InvalidDataException("同一来源会话不能更换所有者。");
            if(repeated.Result is {} result)SendSession(result);
            return;
        }
        if(_sessionSources.Count>=64)throw new IOException("有效来源拖动过多。");
        if(!_router.CanCaptureSessionSource(controller,request.SessionId))
            throw new IOException("来源未保留本次左键手势。");
        var source=new SessionSource(request,_lifetime);
        _sessionSources.Add(request.SessionId,source);
        DragDiagnostics.DesktopContext(request.SessionId,"source");
        try
        {
            var paths=await CaptureSource(request.SessionId,source.Stop.Token);
            source.Stop.Token.ThrowIfCancellationRequested();
            if(source.Ended||!_router.CanCaptureSessionSource(controller,request.SessionId))throw new OperationCanceledException();
            _drag.BindSource(request.SessionId,controller);
            if(SupportsEarlyFeedback(controller))
                SendSession(request with {Action=FileDragAction.SourceFeedback,ItemCount=paths.Count});
            var offer=await Task.Run(()=>_node.CreateOffer(controller,paths,DragSourceAccess.WithDesktopFileAccess,source.Stop.Token),source.Stop.Token);
            source.Offer=offer;
            source.Stop.Token.ThrowIfCancellationRequested();
            if(source.Ended)throw new OperationCanceledException();
            source.Result=request with {Action=FileDragAction.SourceFiles,FilesFound=true,OfferId=offer.Id,ProviderId=_node.LocalId};
            SendSession(source.Result);
        }
        catch(NoFileDragException) when(!source.Stop.IsCancellationRequested)
        {
            source.Result=request with {Action=FileDragAction.SourceFiles,FilesFound=false};
            SendSession(source.Result);
        }
        catch(Exception ex)
        {
            if(source.Offer is {} offer)_node.RevokeOffer(offer.Id);
            _drag.EndSource(request.SessionId,controller,false);
            if(!source.Ended)
            {
                source.Result=request with {Action=FileDragAction.SourceFiles,State=FileCopyState.Rejected,Error=ex is OperationCanceledException?"来源手势已结束。":"来源未能准备文件。"};
                SendSession(source.Result);
            }
        }
        finally
        {
            if(source.Ended)
            {
                if(source.Offer is {} offer)_node.RetireOffer(offer.Id);
                if(_sessionSources.TryGetValue(request.SessionId,out var current)&&ReferenceEquals(current,source))_sessionSources.Remove(request.SessionId);
                source.Dispose();
            }
            else _router.ParkAfterSourceCapture(request.SessionId,controller);
        }
    }

    private async Task EndSessionSource(Guid controller,FileDragMessage request)
    {
        if(!_sessionSources.TryGetValue(request.SessionId,out var source)||source.Request.ControllerId!=controller)return;
        if(source.Ended)return;
        source.Ended=true;
        bool retain=request.State==FileCopyState.Accepted&&source.Offer!=null;
        if(retain)
        {
            source.CopyLease=_node.RetainOffer(source.Offer!.Id);
            _node.RetireOffer(source.Offer.Id);
        }
        source.Stop.Cancel();
        await _drag.EndSourceAsync(request.SessionId,controller,request.ReturnedToSource,_lifetime);
        _router.ForgetSessionSource(controller,request.SessionId,releaseNativeButton:!request.ReturnedToSource);
        DragDiagnostics.Session(_node.LocalId,request,"source-ended");
        if(!retain&&!request.ReturnedToSource&&source.Result?.FilesFound==true)
            CollectSessionDiagnostics(request);
        if(source.Result==null)return; // Capture continuation owns cleanup.
        if(source.Offer is {} offer)
        {
            if(retain)return; // Accepted copy owns the remaining authorization.
            _node.RetireOffer(offer.Id);
        }
        _sessionSources.Remove(request.SessionId);source.Dispose();
    }

    private void ReleaseSessionOffer(Guid controller,FileDragMessage request)
    {
        if(!_sessionSources.TryGetValue(request.SessionId,out var source)||source.Request.ControllerId!=controller
            ||source.Offer?.Id!=request.OfferId||!source.Ended)return;
        _sessionSources.Remove(request.SessionId);source.Dispose();
    }

    private void SendSession(FileDragMessage packet)
    {
        packet.Validate();
        DragDiagnostics.Session(_node.LocalId,packet,"send");
        if(packet.State is FileCopyState.Rejected or FileCopyState.Failed or FileCopyState.Unknown)CollectSessionDiagnostics(packet);
        Guid recipient=packet.Action switch
        {
            FileDragAction.CaptureSource or FileDragAction.EndSource or FileDragAction.ReleaseOffer=>packet.SourceId,
            FileDragAction.HoverFeedback or FileDragAction.PrepareHover or FileDragAction.LeaveHover or FileDragAction.RequestDrop or FileDragAction.QueryDrop=>packet.TargetId,
            _=>packet.ControllerId
        };
        if(recipient==_node.LocalId)UI(()=>HandleSessionMessage(_node.LocalId,packet));
        else _router.SendOrdered(recipient,new ControlMessage{Kind="filedrag1",FileDrag=packet});
    }
}

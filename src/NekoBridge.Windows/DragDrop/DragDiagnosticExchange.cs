using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

// A paired peer can ask only for this product's bounded, session-filtered
// diagnostic snapshot. There is no requested path or command to execute.
internal sealed class DragDiagnosticExchange : IDisposable
{
    internal const int MaximumText=16384;
    private readonly BridgeNode node;
    private readonly Func<Guid,string> snapshot;
    private readonly Action<Guid,Guid,string> save;
    private readonly CancellationTokenSource stop;
    private readonly CancellationToken token;
    private readonly object gate=new();
    private readonly Dictionary<(Guid Peer,Guid Id),(Guid Session,TaskCompletionSource<string> Reply)> pending=new();
    private readonly Dictionary<Guid,DateTime> requested=new(),served=new();
    private bool disposed;

    internal DragDiagnosticExchange(BridgeNode node,Func<Guid,string> snapshot,Action<Guid,Guid,string> save,CancellationToken lifetime)
    {
        this.node=node;this.snapshot=snapshot;this.save=save;
        stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        token=stop.Token;
        node.MessageReceived+=Receive;
    }
    internal async void Request(Guid peer,Guid session)
    {
        try
        {
            string? result=await CollectAsync(peer,session).ConfigureAwait(false);
            if(result!=null)save(peer,session,result);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){DragDiagnostics.Failure("diagnostic-collect",ex,session);}
    }
    internal async Task<string?> CollectAsync(Guid peer,Guid session)
    {
        if(session==Guid.Empty)throw new ArgumentException("A diagnostic request requires a file gesture.",nameof(session));
        if(peer==node.LocalId||!node.SupportsFileDragProtocol(peer))return null;
        var reply=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid id=Guid.NewGuid();
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(pending.Count>=8||!Permit(requested,peer))return null;
            pending.Add((peer,id),(session,reply));
        }
        try
        {
            await node.SendAsync(peer,new ControlMessage{Kind="dragdiag-request1",Id=id,Payload=session.ToString("N")},token).ConfigureAwait(false);
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
        }
        finally{lock(gate)pending.Remove((peer,id));}
    }
    private async void Receive(Guid peer,ControlMessage message)
    {
        if(message.Kind is not ("dragdiag-request1" or "dragdiag-result1"))return;
        if(!node.SupportsFileDragProtocol(peer)||!Guid.TryParseExact(message.Payload,"N",out Guid session))return;
        if(message.Kind=="dragdiag-result1")
        {
            lock(gate)
                if(pending.TryGetValue((peer,message.Id),out var request)&&request.Session==session)
                    request.Reply.TrySetResult(message.Text!);
            return;
        }
        lock(gate){if(disposed||!Permit(served,peer))return;}
        try
        {
            // Snapshot reads local state/logs on a task, never the input hook or
            // the peer's control-channel reader.
            string text=await Task.Run(()=>snapshot(session),token).ConfigureAwait(false);
            if(text.Length>MaximumText)throw new InvalidOperationException("Diagnostic snapshot exceeds its fixed limit.");
            await node.SendAsync(peer,new ControlMessage{Kind="dragdiag-result1",Id=message.Id,Payload=message.Payload,Text=text},token).ConfigureAwait(false);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){DragDiagnostics.Failure("diagnostic-serve",ex,session);}
    }
    private static bool Permit(Dictionary<Guid,DateTime> times,Guid peer)
    {
        var now=DateTime.UtcNow;
        if(times.TryGetValue(peer,out var previous)&&now-previous<TimeSpan.FromSeconds(2))return false;
        if(times.Count>=64&&!times.ContainsKey(peer))times.Clear();
        times[peer]=now;return true;
    }
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;disposed=true;
            node.MessageReceived-=Receive;stop.Cancel();
            foreach(var request in pending.Values)request.Reply.TrySetCanceled();
            pending.Clear();
            stop.Dispose();
        }
    }
}

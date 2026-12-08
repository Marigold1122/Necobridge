using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows;
using NekoBridge.Windows.DragDrop;

internal static class DiagnosticExchangeSmoke
{
    internal static async Task Check(BridgeNode controller,BridgeNode target,CancellationToken ct)
    {
        Guid session=Guid.NewGuid(),other=Guid.NewGuid();
        const string secret="private-source-path-and-exception-message";
        var packet=ProtocolSmoke.Request(controller.LocalId,controller.LocalId,target.LocalId,target.LocalDevice.GeometryId,controller.LocalDevice.InputEpochId);
        DragDiagnostics.Session(controller.LocalId,packet with {SessionId=session},"diagnostic-smoke-marker");
        DragDiagnostics.Session(controller.LocalId,packet with {SessionId=other},"unrelated-session-marker");
        DragDiagnostics.Stage(session,"unstructured-private-message-"+secret);
        DragDiagnostics.Failure("diagnostic-smoke-error",new IOException(secret),session);
        var requestSeen=new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forgedSeen=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume=new ManualResetEventSlim();
        int snapshots=0;
        using var collector=new DragDiagnosticExchange(controller,_=>"local fixture",(peer,id,text)=>
        {
            if(peer!=target.LocalId||id!=session)saved.TrySetException(new Exception("Diagnostic report changed identity"));
            else saved.TrySetResult(text);
        },ct);
        using var responder=new DragDiagnosticExchange(target,id=>
        {
            Interlocked.Increment(ref snapshots);
            if(!resume.Wait(TimeSpan.FromSeconds(2)))throw new TimeoutException("Diagnostic fixture was not resumed");
            return DragDiagnostics.Snapshot(id,"receivedButtons=0 receivedKeys=0","sourceCaptured=False");
        },(_,_,_)=>{},ct);
        void Request(Guid peer,ControlMessage message)
        {if(peer==controller.LocalId&&message.Kind=="dragdiag-request1")requestSeen.TrySetResult(message);}
        void Response(Guid peer,ControlMessage message)
        {if(peer==target.LocalId&&message.Kind=="dragdiag-result1"&&message.Text=="forged")forgedSeen.TrySetResult();}
        target.MessageReceived+=Request;controller.MessageReceived+=Response;
        try
        {
            collector.Request(target.LocalId,session);
            var request=await requestSeen.Task.WaitAsync(ct);
            await target.SendAsync(controller.LocalId,new ControlMessage{Kind="dragdiag-result1",Id=request.Id,Payload=other.ToString("N"),Text="forged"},ct);
            await forgedSeen.Task.WaitAsync(ct);
            if(saved.Task.IsCompleted)throw new Exception("A result for another session completed the diagnostic request");
            resume.Set();
            string report=await saved.Task.WaitAsync(ct);
            if(report.Length>DragDiagnosticExchange.MaximumText||!report.Contains("diagnostic-smoke-marker",StringComparison.Ordinal)
                ||report.Contains("unrelated-session-marker",StringComparison.Ordinal)||report.Contains(secret,StringComparison.Ordinal)
                ||!report.Contains("failure-diagnostic-smoke-error",StringComparison.Ordinal)
                ||!report.Contains("receivedButtons=0",StringComparison.Ordinal)||snapshots!=1)
                throw new Exception("Session diagnostic snapshot leaked unrelated data or lost its input state");
            if(await collector.CollectAsync(target.LocalId,session)!=null||snapshots!=1)
                throw new Exception("Repeated diagnostic collection bypassed its rate limit");
            foreach(var invalid in new[]{
                new ControlMessage{Kind="dragdiag-request1",Id=Guid.NewGuid(),Payload="../../settings.json"},
                new ControlMessage{Kind="dragdiag-request1",Id=Guid.NewGuid(),Payload=session.ToString("N"),Text="command"},
                new ControlMessage{Kind="dragdiag-result1",Id=Guid.NewGuid(),Payload=session.ToString("N"),Text=new string('x',DragDiagnosticExchange.MaximumText+1)}})
            {
                bool rejected=false;
                try{await controller.SendAsync(target.LocalId,invalid,ct);}catch(InvalidDataException){rejected=true;}
                if(!rejected)throw new Exception("Unbounded or path/command diagnostic input was sent");
            }
            Console.WriteLine("PASS paired TLS automatic diagnostic collection binds request/session, filters logs, excludes exception text, rate-limits requests and rejects paths, commands and oversized reports");
        }
        finally{resume.Set();target.MessageReceived-=Request;controller.MessageReceived-=Response;}
    }
}

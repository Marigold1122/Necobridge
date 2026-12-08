using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;
using Forms=System.Windows.Forms;

internal static class SourceCoordinatorSmoke
{
    internal static async Task Check(BridgeNode controller,BridgeNode source,CancellationToken ct,bool immediateRelease=false,bool heartbeatFailure=false,bool shutdown=false,bool disconnectAccepted=false)
    {
        string root=Path.Combine(Path.GetTempPath(),"NekoBridge-ExplorerSmoke-source-protocol-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);string file=Path.Combine(root,"NekoBridge-source.txt");
        File.WriteAllText(file,"Real Explorer source authorization remains alive for accepted copy");
        using var bridge=new NativeDragBridge(source,Console.WriteLine);
        using var router=new InputRouter(source,Console.WriteLine);
        int cancellations=0;
        router.SessionSourceCancelRequested+=(_,_)=>Interlocked.Increment(ref cancellations);
        await router.Ready.WaitAsync(ct);
        var ready=new TaskCompletionSource<Forms.Control>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response=new TaskCompletionSource<FileDragMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DragCoordinator? activeCoordinator=null;
        var thread=new Thread(()=>
        {
            try
            {
                using var dispatch=new Forms.Control();_ = dispatch.Handle;
                using var coordinator=new DragCoordinator(source,router,bridge,a=>dispatch.BeginInvoke(a),Console.WriteLine,Console.WriteLine,
                    (peer,message)=>_ = source.SendAsync(peer,message,ct),ct);
                activeCoordinator=coordinator;
                void Receive(Guid peer,ControlMessage message)
                {
                    if(message.Kind=="filedrag1")
                    {
                        coordinator.Receive(peer,message);
                        if(message.FileDrag?.Action==FileDragAction.EndSource)ended.TrySetResult();
                        if(message.FileDrag?.Action==FileDragAction.ReleaseOffer)released.TrySetResult();
                    }
                    else router.Accept(peer,message);
                }
                source.MessageReceived+=Receive;
                try{ready.TrySetResult(dispatch);Forms.Application.Run();}
                finally{source.MessageReceived-=Receive;}
                closed.TrySetResult();
            }
            catch(Exception ex){ready.TrySetException(ex);closed.TrySetException(ex);}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        void ReceiveSource(Guid peer,ControlMessage message)
        {if(peer==source.LocalId&&message.FileDrag is {Action:FileDragAction.SourceFiles} packet)response.TrySetResult(packet);}
        controller.MessageReceived+=ReceiveSource;
        Forms.Control? own=null;
        FileDragMessage? captured=null;
        using var heartbeat=new System.Threading.Timer(_=>router.Accept(controller.LocalId,new ControlMessage{Kind="keepalive"}),null,0,250);
        try
        {
            own=await ready.Task.WaitAsync(ct);
            Guid session=Guid.NewGuid();
            var request=new FileDragMessage{Version=1,Action=FileDragAction.CaptureSource,SessionId=session,
                ControllerId=controller.LocalId,SourceId=source.LocalId,InputEpochId=controller.LocalDevice.InputEpochId};
            await ExplorerSmoke.Run(file,async(point,token)=>
            {
                router.Accept(controller.LocalId,new ControlMessage{Kind="enter",InputSequence=1,X=point.X-router.Left,Y=point.Y-router.Top});
                // The Explorer fixture already injected the source press. Register
                // its owner without injecting a second press into the desktop.
                var buttons=(HashSet<int>)typeof(InputRouter).GetField("_receivedButtons",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(router)!;
                buttons.Add(1);
                router.Accept(controller.LocalId,new ControlMessage{Kind="leave",InputSequence=2,FileGesture=new FileDragInput(session,source.LocalId,true)});
                await controller.SendAsync(source.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=request},token);
                captured=await response.Task.WaitAsync(token);
                if(!captured.FilesFound||captured.OfferId==Guid.Empty||captured.State==FileCopyState.Rejected)
                    throw new IOException(captured.Error??"Real source did not publish file authorization");
            },()=>
            {
                if(shutdown)
                {
                    own.BeginInvoke(new Action(async()=>
                    {
                        try{await activeCoordinator!.StopAsync();stopped.TrySetResult();}
                        catch(Exception ex){stopped.TrySetException(ex);}
                    }));
                    return;
                }
                if(heartbeatFailure)
                {
                    var type=typeof(InputRouter);
                    lock(type.GetField("_gate",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(router)!)
                    {
                        type.GetField("_parkHeartbeat",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(router,DateTime.UtcNow.AddSeconds(-3));
                        type.GetMethod("Tick",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(router,new object?[]{null});
                    }
                    return;
                }
                controller.SendAsync(source.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=request with {Action=FileDragAction.EndSource,State=FileCopyState.Accepted}},ct).GetAwaiter().GetResult();
                ended.Task.WaitAsync(ct).GetAwaiter().GetResult();
                if(immediateRelease)
                    controller.SendAsync(source.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=request with {Action=FileDragAction.ReleaseOffer,OfferId=captured!.OfferId}},ct).GetAwaiter().GetResult();
            }).WaitAsync(ct);
            // EndSource is asynchronous: wait for the original source owner to
            // release before checking the accepted task's retained authorization.
            while(router.HasHeldRemoteSource(controller.LocalId,session))await Task.Delay(5,ct);
            if(shutdown)
            {
                await stopped.Task.WaitAsync(ct);
                while(NativeDragBridge.SystemLeftDown)await Task.Delay(5,ct);
                if(!router.Paused)throw new Exception("Coordinator shutdown still accepted new input");
                try{await controller.GetOfferAsync(source.LocalId,captured!.OfferId,ct);throw new Exception("Shutdown left source authorization readable");}catch(IOException){}
                Console.WriteLine("PASS asynchronous application shutdown waits for actual Explorer source exit, releases its original button and revokes source authorization");
                return;
            }
            if(heartbeatFailure)
            {
                while(NativeDragBridge.SystemLeftDown)await Task.Delay(5,ct);
                if(cancellations!=1)throw new Exception("Heartbeat failure did not dispatch one identified native source cancellation");
                try{await controller.GetOfferAsync(source.LocalId,captured!.OfferId,ct);throw new Exception("Failed gesture retained source authorization");}catch(IOException){}
                Console.WriteLine("PASS source heartbeat failure cancels its bound Explorer drag, releases the original button and retires unaccepted authorization");
                return;
            }
            if(immediateRelease)
            {
                await released.Task.WaitAsync(ct);
                var drained=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);own.BeginInvoke(new Action(()=>drained.TrySetResult()));
                await drained.Task.WaitAsync(ct);
                try{await controller.GetOfferAsync(source.LocalId,captured!.OfferId,ct);throw new Exception("A late EndSource continuation restored released authorization");}catch(IOException){}
                Console.WriteLine("PASS copy completion arriving during native source shutdown cannot restore released authorization");
                return;
            }
            var offer=await controller.GetOfferAsync(source.LocalId,captured!.OfferId,ct);
            await using(var remote=await controller.OpenRemoteFileAsync(source.LocalId,offer.Id,0,ct))
            {
                using var bytes=new MemoryStream();await remote.CopyToAsync(bytes,ct);
                if(!bytes.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(file)))throw new IOException("Accepted copy could not read real source file");
            }
            if(disconnectAccepted)
            {
                string address=controller.Peers.First(p=>p.Id==source.LocalId).Address;
                controller.Disconnect(source.LocalId);
                while(source.IsConnected(controller.LocalId))await Task.Delay(5,ct);
                while(true)
                {
                    var busy=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    own.BeginInvoke(new Action(()=>busy.TrySetResult(activeCoordinator!.IsWorking)));
                    if(!await busy.Task.WaitAsync(ct))break;
                    await Task.Delay(5,ct);
                }
                try{await controller.GetOfferAsync(source.LocalId,offer.Id,ct);throw new Exception("A disconnected controller left accepted source authorization active");}catch(IOException){}
                await controller.ConnectAsync(address,null,ct);
                try{await controller.GetOfferAsync(source.LocalId,offer.Id,ct);throw new Exception("Reconnection restored an expired source authorization");}catch(IOException){}
                Console.WriteLine("PASS accepted source authorization is retired when its controller disconnects and is not revived by reconnection");
                return;
            }
            await controller.SendAsync(source.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=request with {Action=FileDragAction.ReleaseOffer,OfferId=offer.Id}},ct);
            await released.Task.WaitAsync(ct);
            // Fence the dispatch queue so ReleaseOffer has executed before the read.
            var fence=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);own.BeginInvoke(new Action(()=>fence.TrySetResult()));
            await fence.Task.WaitAsync(ct);
            try{await controller.GetOfferAsync(source.LocalId,offer.Id,ct);throw new Exception("Copy completion left source authorization active");}catch(IOException){}
            Console.WriteLine("PASS real source coordinator and Explorer: typed capture, native source cancellation, accepted authorization transfer and final release");
        }
        finally
        {
            controller.MessageReceived-=ReceiveSource;
            if(own!=null)own.BeginInvoke(new Action(Forms.Application.ExitThread));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Directory.Delete(root,true);
        }
    }
}

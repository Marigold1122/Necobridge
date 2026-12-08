using System;
using System.IO;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows.Input;

internal static class ProtocolSmoke
{
    internal static FileDragMessage Request(Guid controller,Guid source,Guid target,Guid geometry,Guid inputEpoch) => new()
    {
        Version=FileDragMessage.CurrentVersion,Action=FileDragAction.RequestDrop,
        ControllerId=controller,SourceId=source,TargetId=target,SessionId=Guid.NewGuid(),HoverEpoch=1,
        InputEpochId=inputEpoch,InputSequence=10,GeometryId=geometry,OfferId=Guid.NewGuid(),DropId=Guid.NewGuid(),X=24,Y=42
    };
    internal static void Check()
    {
        var request=Request(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        request.Validate();
        var copy=JsonSerializer.Deserialize<FileDragMessage>(JsonSerializer.Serialize(request))!;
        if(copy!=request||!copy.AuthorizedSender(request.ControllerId,request.TargetId)
            ||copy.AuthorizedSender(request.SourceId,request.TargetId))throw new Exception("Drag identity did not survive serialization or sender binding");
        var feedback=request with {Action=FileDragAction.HoverFeedback,ItemCount=3,OfferId=Guid.Empty};
        feedback.Validate();
        if(!feedback.AuthorizedSender(request.ControllerId,request.TargetId)||feedback.AuthorizedSender(request.SourceId,request.TargetId))
            throw new Exception("Feedback sender binding failed");
        Invalid(()=> (feedback with {ItemCount=0}).Validate());
        Invalid(()=> (feedback with {ItemCount=10001}).Validate());
        Invalid(()=> (request with {Version=0}).Validate());
        Invalid(()=> (request with {Action=(FileDragAction)999}).Validate());
        Invalid(()=> (request with {HoverEpoch=-1}).Validate());
        Invalid(()=> (request with {InputEpochId=Guid.Empty}).Validate());
        Invalid(()=> (request with {InputSequence=0}).Validate());
        Invalid(()=> (request with {GeometryId=Guid.Empty}).Validate());
        Invalid(()=> (request with {DropId=Guid.Empty}).Validate());
        Invalid(()=> (request with {Error=new string('x',513)}).Validate());
        var journal=new FileDropJournal(1);
        if(!journal.Begin(request,out var receipt)||receipt.State!=FileCopyState.Pending)throw new Exception("A new request was not recorded");
        journal.Complete(request.DropId,FileCopyState.Accepted);
        if(journal.Begin(request,out receipt)||receipt.State!=FileCopyState.Accepted)throw new Exception("A repeated drop started another copy");
        Invalid(()=>journal.Begin(request with {X=request.X+1},out _));
        if(journal.Find(request with {ControllerId=Guid.NewGuid()})!=null)throw new Exception("A foreign controller read another drop result");
        var next=request with {SessionId=Guid.NewGuid(),DropId=Guid.NewGuid(),InputSequence=11};
        try{journal.Begin(next,out _);throw new Exception("Active copy was evicted");}catch(IOException){}
        journal.Complete(request.DropId,FileCopyState.Succeeded);
        if(journal.Complete(request.DropId,FileCopyState.Failed).State!=FileCopyState.Succeeded)throw new Exception("Terminal result was overwritten");
        if(!journal.Begin(next,out _))throw new Exception("Terminal result prevented a fresh copy");
        if(journal.Begin(request,out receipt)||receipt.State!=FileCopyState.Unknown)throw new Exception("Evicting a result authorized replaying a copy");
        Console.WriteLine("PASS typed drag identities, sender roles, invalid frames, bounded results and at-most-once drop after eviction");
    }
    private static void Invalid(Action action)
    {
        try{action();throw new Exception("Invalid drag message was accepted");}
        catch(InvalidDataException){}
    }

    internal static async Task Wire(BridgeNode controller,BridgeNode target,CancellationToken ct)
    {
        if(!controller.SupportsFileDragProtocol(target.LocalId)||!target.SupportsFileDragProtocol(controller.LocalId))
            throw new Exception("File drag protocol was not negotiated over TLS");
        var received=new TaskCompletionSource<FileDragMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(Guid peer,ControlMessage message)
        {if(peer==controller.LocalId&&message.FileDrag is {} drag)received.TrySetResult(drag);}
        target.MessageReceived+=Receive;
        try
        {
            var packet=Request(controller.LocalId,controller.LocalId,target.LocalId,target.LocalDevice.GeometryId,controller.LocalDevice.InputEpochId);
            await controller.SendAsync(target.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=packet},ct);
            if(await received.Task.WaitAsync(ct)!=packet)throw new Exception("TLS changed the fixed drag identity");
            try
            {
                await controller.SendAsync(target.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=packet with {ControllerId=Guid.NewGuid()}},ct);
                throw new Exception("Foreign controller identity was sent");
            }
            catch(AuthenticationException){}
            try
            {
                await controller.SendAsync(target.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=packet with {InputEpochId=Guid.NewGuid()}},ct);
                throw new Exception("Foreign input instance was sent");
            }
            catch(AuthenticationException){}
            Console.WriteLine("PASS paired TLS negotiates session protocol and rejects forged controller/input ownership");
        }
        finally{target.MessageReceived-=Receive;}
    }
    internal static async Task Compatibility(BridgeNode controller,BridgeNode modern,BridgeNode legacy,CancellationToken ct)
    {
        using var router=new InputRouter(controller,Console.WriteLine);
        await router.Ready.WaitAsync(ct);
        NativeMethods.GetCursorPos(out var original);
        var left=typeof(InputRouter).GetField("_leftDown",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        int retained=0;
        router.SessionSourceHeld+=(_,_)=>retained++;
        router.SetLayout(new[]{controller.LocalId,modern.LocalId,legacy.LocalId});
        try
        {
            foreach(bool modernFirst in new[]{false,true})
            {
                left.SetValue(router,true);
                Guid id=Guid.NewGuid(),first=modernFirst?modern.LocalId:legacy.LocalId,second=modernFirst?legacy.LocalId:modern.LocalId;
                if(!router.CompleteCrossing(first,2,2,fileDragSource:controller.LocalId,fileDragId:id,captureInBackground:true)
                    ||router.UsesSessionFileDrag(id)!=modernFirst||retained!=(modernFirst?1:0))
                    throw new Exception("First crossing selected the wrong protocol or native source owner");
                if(!router.CompleteCrossing(second,2,2,fileDragSource:controller.LocalId,fileDragId:id,captureInBackground:true)
                    ||router.UsesSessionFileDrag(id)!=modernFirst)
                    throw new Exception("A held gesture changed protocol when entering another version");
                if(!router.CompleteCrossing(controller.LocalId,original.X-router.Left,original.Y-router.Top,fileDragSource:controller.LocalId,fileDragId:id,captureInBackground:true)
                    ||router.UsesSessionFileDrag(id)!=modernFirst)
                    throw new Exception("Returning to the source changed the selected protocol");
                if(modernFirst)
                {
                    // Capture may finish after a rapid return to the source.
                    // Record completion there, then leave the same source again.
                    router.ParkAfterSourceCapture(id);
                    if(!router.CompleteCrossing(first,2,2,fileDragSource:controller.LocalId,fileDragId:id,captureInBackground:true))
                        throw new Exception("A captured local source could not leave again");
                    var parking=typeof(InputRouter).GetField("_parking",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(router)!;
                    if(!(bool)parking.GetType().GetField("_visible",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(parking)!)
                        throw new Exception("Leaving a captured local source again did not request cursor parking");
                    router.CompleteCrossing(controller.LocalId,original.X-router.Left,original.Y-router.Top,fileDragSource:controller.LocalId,fileDragId:id,captureInBackground:true);
                    Console.WriteLine("PASS local source capture finishing after return is reused and the second departure parks the source cursor again");
                }
                left.SetValue(router,false);
                router.ReleaseSessionSourceButton(id);
                router.FinishFileDrag(cancelNativeSource:false);
                if(router.UsesSessionFileDrag(id))throw new Exception("A finished gesture retained its protocol selection");
            }
            Console.WriteLine("PASS actual mixed-capability TLS peers select one drag protocol on first crossing, retain it through other versions and source return, and keep legacy source ownership separate");
        }
        finally{left.SetValue(router,false);router.ReturnLocal();NativeMethods.MoveCursor(original.X,original.Y);}
    }
    internal static async Task Input(BridgeNode controller,BridgeNode target,CancellationToken ct)
    {
        using var router=new InputRouter(target,Console.WriteLine);
        await router.Ready.WaitAsync(ct);
        NativeMethods.GetCursorPos(out var original);
        int x=Math.Clamp(original.X-router.Left,0,router.Width-1),y=Math.Clamp(original.Y-router.Top,0,router.Height-1);
        async Task Send(ControlMessage message)
        {
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Receive(Guid peer,ControlMessage incoming)
            {
                if(peer!=controller.LocalId||incoming.Kind!=message.Kind||incoming.InputSequence!=message.InputSequence)return;
                try{router.Accept(peer,incoming);done.TrySetResult();}catch(Exception ex){done.TrySetException(ex);}
            }
            target.MessageReceived+=Receive;
            try{await controller.SendAsync(target.LocalId,message,ct);await done.Task.WaitAsync(ct);}
            finally{target.MessageReceived-=Receive;}
        }
        try
        {
            await Send(new ControlMessage{Kind="enter",X=x,Y=y,InputSequence=1});
            await Send(new ControlMessage{Kind="move",X=x,Y=y,InputSequence=2});
            if(!router.CanDropFile(controller.LocalId,x,y,2,target.LocalDevice.GeometryId))throw new Exception("Current input position was rejected");
            await Send(new ControlMessage{Kind="move",X=router.Width-1,Y=y,InputSequence=1});
            if(!router.CanDropFile(controller.LocalId,x,y,2,target.LocalDevice.GeometryId))throw new Exception("Old input changed the current native position");
            await Send(new ControlMessage{Kind="move",X=x,Y=y,InputSequence=3});
            if(router.CanDropFile(controller.LocalId,x,y,2,target.LocalDevice.GeometryId)
                ||router.CanDropFile(controller.LocalId,x,y,3,Guid.NewGuid())
                ||!router.CanDropFile(controller.LocalId,x,y,3,target.LocalDevice.GeometryId))
                throw new Exception("A stale input sequence or geometry could bind a new drop");
            try{await Send(new ControlMessage{Kind="move",X=x,Y=y});throw new Exception("Unsequenced input was accepted");}
            catch(InvalidDataException){}
            Console.WriteLine("PASS real paired input rejects stale sequences, unsequenced events and old screen geometry without repositioning a drop");
        }
        finally
        {
            router.Accept(controller.LocalId,new ControlMessage{Kind="leave",InputSequence=4});
            NativeMethods.MoveCursor(original.X,original.Y);
        }
    }
}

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

internal static class CoordinatorSmoke
{
    internal static async Task Check(BridgeNode controller,BridgeNode target,CancellationToken ct,BridgeNode? sourcePeer=null,bool filesFound=true,bool releaseBeforeIdentification=false,bool loseAcceptance=false,bool failExtraction=false,bool resetTargetResults=false,bool earlyFeedback=false,bool moveAfterRelease=false)
    {
        if(failExtraction&&(sourcePeer==null||!filesFound||loseAcceptance))throw new ArgumentException("Native failure check requires a typed remote source and a delivered acceptance");
        if(resetTargetResults&&(!loseAcceptance||sourcePeer==null))throw new ArgumentException("Result reset requires a lost acceptance with a typed source");
        string root=Path.Combine(Path.GetTempPath(),"NekoBridge-CoordinatorSmoke-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source=Path.Combine(root,"source.txt"),destination=Path.Combine(root,"target");
        File.WriteAllText(source,"Coordinated native drop over paired TLS");Directory.CreateDirectory(destination);
        var expected=new Dictionary<string,byte[]?>{{"source.txt",File.ReadAllBytes(source)}};
        var offer=sourcePeer==null?controller.CreateOffer(target.LocalId,new[]{source}):sourcePeer.CreateOffer(controller.LocalId,new[]{source});
        bool localTarget=controller==target;
        using var controllerBridge=sourcePeer!=null&&!localTarget?new NativeDragBridge(controller,Console.WriteLine):null;
        using var separateRouter=controllerBridge!=null?new InputRouter(controller,Console.WriteLine):null;
        if(separateRouter!=null)await separateRouter.Ready.WaitAsync(ct);
        using var bridge=new NativeDragBridge(target,Console.WriteLine);
        using var router=new InputRouter(target,Console.WriteLine);
        await router.Ready.WaitAsync(ct);
        var controllerRouter=localTarget?router:separateRouter;
        var ready=new TaskCompletionSource<(Forms.Form Window,int X,int Y,DragCoordinator Coordinator)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var responses=new List<FileDragMessage>();
        DragCoordinator? control=null;
        Action? resetResults=null;
        int sourceEnded=0,sourceReleased=0,sourceCaptures=0;
        int userErrors=0;
        var permitSourceResponse=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? sourceResponse=null;
        int nativeDrops=0,lostAcceptance=0,resultQueries=0;
        var acceptanceLost=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowFailure=new ManualResetEventSlim();
        var failureStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failureReported=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string targetAddress=loseAcceptance?controller.Peers.First(p=>p.Id==target.LocalId).Address:string.Empty;
        var arrived=new SemaphoreSlim(0);
        var thread=new Thread(()=>
        {
            try
            {
                Marshal.ThrowExceptionForHR(OleNative.OleInitialize(0));
                try
                {
                    var screen=Forms.Screen.PrimaryScreen!.Bounds;
                    using var form=new Forms.Form{TopMost=true,ShowInTaskbar=false,FormBorderStyle=Forms.FormBorderStyle.None,
                        StartPosition=Forms.FormStartPosition.Manual,Bounds=new System.Drawing.Rectangle(screen.Width/2-100,screen.Height/2-60,200,120)};
                    nint handle=form.Handle;
                    var shell=ShellDrop.Open(destination);
                    var proxy=new ShellDrop.ObservedTarget(shell,new TaskCompletionSource(),new TaskCompletionSource(),new TaskCompletionSource(),()=>Interlocked.Increment(ref nativeDrops));
                    if(failExtraction)proxy.DeferredCopy=data=>
                    {
                        var asynchronous=(IDataObjectAsyncCapability)data;
                        Marshal.ThrowExceptionForHR(asynchronous.StartOperation(null));
                        failureStarted.TrySetResult();
                        var completion=new Thread(()=>
                        {
                            try
                            {
                                Marshal.ThrowExceptionForHR(OleNative.OleInitialize(0));
                                try{allowFailure.Wait(ct);asynchronous.EndOperation(unchecked((int)0x80004005),null,0);}
                                finally{OleNative.OleUninitialize();}
                                failureReported.TrySetResult();
                            }
                            catch(Exception ex){failureReported.TrySetException(ex);}
                        }){IsBackground=true};
                        completion.SetApartmentState(ApartmentState.STA);completion.Start();
                    };
                    DragCoordinator CreateTarget()=>new(target,router,bridge,a=>form.BeginInvoke(a),Console.WriteLine,Console.WriteLine,
                        (peer,message)=>_ = Send(peer,message),ct);
                    var coordinator=CreateTarget();
                    resetResults=()=>{coordinator.Dispose();coordinator=CreateTarget();};
                    using var controllerCoordinator=separateRouter!=null?new DragCoordinator(controller,separateRouter,controllerBridge!,a=>form.BeginInvoke(a),
                        Console.WriteLine,message=>{Interlocked.Increment(ref userErrors);Console.WriteLine(message);},(peer,message)=>_ = controller.SendAsync(peer,message,ct),ct):null;
                    control=localTarget?coordinator:controllerCoordinator;
                    async Task Send(Guid peer,ControlMessage message)
                    {try{await target.SendAsync(peer,message,ct);}catch(Exception ex){ready.TrySetException(ex);}}
                    void Receive(Guid peer,ControlMessage message)
                    {
                        if(message.FileDrag?.Action==FileDragAction.QueryDrop)Interlocked.Increment(ref resultQueries);
                        if(message.Kind=="filedrag1")coordinator.Receive(peer,message);
                        else router.Accept(peer,message);
                    }
                    if(!localTarget)target.MessageReceived+=Receive;
                    try
                    {
                        Marshal.ThrowExceptionForHR(RegisterDragDrop(handle,proxy));
                        form.Shown+=(_,_)=>ready.TrySetResult((form,form.Left+100,form.Top+60,coordinator));
                        Forms.Application.Run(form);
                    }
                    finally{target.MessageReceived-=Receive;coordinator.Dispose();RevokeDragDrop(handle);Marshal.ReleaseComObject(shell);GC.KeepAlive(proxy);}
                }
                finally{OleNative.OleUninitialize();}
                closed.TrySetResult();
            }
            catch(Exception ex){ready.TrySetException(ex);closed.TrySetException(ex);}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        void Response(Guid peer,ControlMessage message)
        {
            if(message.FileDrag is not {} packet)return;
            if(loseAcceptance&&packet.Action==FileDragAction.DropResult&&packet.State==FileCopyState.Accepted
                &&Interlocked.Exchange(ref lostAcceptance,1)==0)
            {
                // Lose the delivered acknowledgement before the controller's
                // coordinator consumes it; close the actual TLS connection so
                // the following CopyResult is also lost.
                controller.Disconnect(target.LocalId);
                acceptanceLost.TrySetResult();
                return;
            }
            if(control!=null)control.Receive(peer,message);
            lock(responses)responses.Add(packet);
            arrived.Release();
        }
        void SourceFixture(Guid peer,ControlMessage message)
        {
            if(peer!=controller.LocalId||message.FileDrag is not {} packet)return;
            if(packet.Action==FileDragAction.CaptureSource)
            {
                Interlocked.Increment(ref sourceCaptures);
                sourceResponse=ReplySource();
                async Task ReplySource()
                {
                    if(earlyFeedback&&filesFound)
                    {
                        await sourcePeer!.SendAsync(peer,new ControlMessage{Kind="filedrag1",FileDrag=packet with {Action=FileDragAction.SourceFeedback,ItemCount=1}},ct);
                        await permitSourceResponse.Task.WaitAsync(ct);
                    }
                    if(releaseBeforeIdentification)await permitSourceResponse.Task.WaitAsync(ct);
                    await sourcePeer!.SendAsync(peer,new ControlMessage{Kind="filedrag1",FileDrag=packet with {Action=FileDragAction.SourceFiles,FilesFound=filesFound,OfferId=filesFound?offer.Id:Guid.Empty,ProviderId=sourcePeer.LocalId}},ct);
                }
            }
            if(packet.Action==FileDragAction.EndSource)
            {
                if(!filesFound)sourcePeer!.RetireOffer(offer.Id);
                Interlocked.Increment(ref sourceEnded);
                permitSourceResponse.TrySetResult();
            }
            if(packet.Action==FileDragAction.ReleaseOffer){sourcePeer!.RetireOffer(offer.Id);Interlocked.Increment(ref sourceReleased);}
        }
        if(sourcePeer!=null)sourcePeer.MessageReceived+=SourceFixture;
        controller.MessageReceived+=Response;
        NativeMethods.GetCursorPos(out var original);
        Forms.Form? own=null;
        try
        {
            var fixture=await ready.Task.WaitAsync(ct);own=fixture.Window;
            if(sourcePeer!=null)
            {
                controllerRouter!.SetLayout(localTarget?new[]{controller.LocalId,sourcePeer.LocalId}
                    :new[]{sourcePeer.LocalId,target.LocalId,controller.LocalId});
                var type=typeof(InputRouter);
                void Set(string name,object value)=>type.GetField(name,System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(controllerRouter,value);
                var hook=type.GetMethod("HandlePhysical",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
                Set("_active",sourcePeer.LocalId);Set("_leftDown",true);Set("_x",localTarget?0d:(double)(controllerRouter.Width-1));Set("_y",(double)(fixture.Y-controllerRouter.Top));
                Set("_targetWidth",controllerRouter.Width);Set("_targetHeight",controllerRouter.Height);
                var buttons=(HashSet<int>)type.GetField("_physicalButtons",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(controllerRouter)!;
                buttons.Add(1);
                NativeMethods.GetCursorPos(out var parked);
                hook.Invoke(controllerRouter,new object[]{new PhysicalInput("move",parked.X+(localTarget?-2:2),parked.Y)});
                Guid gesture=(Guid)type.GetField("_fileDragId",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(controllerRouter)!;
                if(gesture==Guid.Empty||controllerRouter.ActiveId!=target.LocalId)throw new Exception("Controller did not cross before source capture");
                if(localTarget)
                {
                    NativeMethods.MoveCursor(fixture.X,fixture.Y);
                    hook.Invoke(router,new object[]{new PhysicalInput("move",fixture.X,fixture.Y)});
                }
                else DriveTo(fixture.X-controllerRouter.Left,fixture.Y-controllerRouter.Top);
                if(!filesFound)
                {
                    if(!releaseBeforeIdentification)await Next(FileDragAction.SourceFiles);
                    hook.Invoke(controllerRouter,new object[]{new PhysicalInput("button",Data:1,Flags:1)});
                    while(Volatile.Read(ref sourceEnded)==0)await Task.Delay(5,ct);
                    if(sourceResponse!=null)await sourceResponse.WaitAsync(ct);
                    if(userErrors!=0||sourceCaptures!=1||sourceReleased!=0||Directory.GetFileSystemEntries(destination).Length!=0)
                        throw new Exception("An ordinary held-button crossing started a file copy or displayed a file-drop failure");
                    Console.WriteLine("PASS ordinary held-button crossing without Windows file data ends without a copy or file-drop error");
                    if(releaseBeforeIdentification)Console.WriteLine("PASS early ordinary release ignores a deliberately late source classification without starting a native hover");
                    return;
                }
                if(earlyFeedback)
                {
                    await WaitPreview(true,ct);
                    if(sourceResponse?.IsCompleted!=false||nativeDrops!=0||Directory.GetFileSystemEntries(destination).Length!=0)
                        throw new IOException("Early preview waited for metadata or started a copy");
                    Console.WriteLine("PASS controller forwards source feedback before source metadata is available");
                    permitSourceResponse.TrySetResult();
                }
                if(!localTarget)
                {
                    var hoverReady=await Next(FileDragAction.HoverReady);
                    if(hoverReady.State!=FileCopyState.Accepted)throw new IOException(hoverReady.Error);
                }
                var controllerReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                long expectedEpoch=1;
                async void CheckReady()
                {
                    try
                    {
                        while(true)
                        {
                            var session=typeof(DragCoordinator).GetField("_sessionController",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(control);
                            var state=(FileDragGesture?)session?.GetType().GetField("Gesture",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(session);
                            if(state?.Hover is {Ready:true} active&&active.Epoch==expectedEpoch){controllerReady.TrySetResult();return;}
                            await Task.Delay(5,ct);
                        }
                    }
                    catch(Exception ex){controllerReady.TrySetException(ex);}
                }
                own.BeginInvoke(new Action(CheckReady));await controllerReady.Task.WaitAsync(ct);
                if(localTarget)
                {
                    own.Invoke(new Action(()=>{own.TopMost=false;own.TopMost=true;own.BringToFront();}));
                    NativeMethods.MoveCursor(fixture.X+3,fixture.Y);
                    hook.Invoke(router,new object[]{new PhysicalInput("move",fixture.X+3,fixture.Y)});
                    // Queue one more pointer report before the posted release runs.
                    own.Invoke(new Action(()=>
                    {
                        if(!NativeMethods.GetCursorPos(out var point)||WindowFromPoint(point)!=own.Handle)
                            throw new IOException("Controller test target is occluded");
                        hook.Invoke(router,new object[]{new PhysicalInput("rawButtonUp",Data:1,Flags:1)});
                        hook.Invoke(router,new object[]{new PhysicalInput("button",Data:1,Flags:1)});
                        hook.Invoke(router,new object[]{new PhysicalInput("move",moveAfterRelease?point.X+30:point.X,point.Y)});
                    }));
                    while(Volatile.Read(ref sourceEnded)==0)await Task.Delay(5,ct);
                    if(moveAfterRelease)
                    {
                        await VerifyControllerState(hasCopy:false);
                        if(nativeDrops!=0||sourceReleased!=0||Directory.GetFileSystemEntries(destination).Length!=0)
                            throw new IOException("A stale local drop reached the destination");
                        Console.WriteLine("PASS controller rejects a changed pointer position before dispatch");
                        return;
                    }
                    if(nativeDrops!=1)throw new IOException("Controller rejected its own release at the same position");
                    while(Volatile.Read(ref sourceReleased)==0)await Task.Delay(5,ct);
                    await VerifyControllerState(hasCopy:false);
                    ShellDrop.Verify(destination,expected);
                    if(sourceCaptures!=1||sourceEnded!=1||sourceReleased!=1||nativeDrops!=1||!File.ReadAllBytes(source).AsSpan().SequenceEqual(expected["source.txt"]!))
                        throw new Exception("Unexpected reverse copy or source cleanup count");
                    Console.WriteLine("PASS controlled source to controller: one native drop despite a queued pointer report, source intact, authorization released");
                    return;
                }
                DriveTo(0,fixture.Y-controllerRouter.Top);
                NativeMethods.GetCursorPos(out parked);
                hook.Invoke(controllerRouter,new object[]{new PhysicalInput("move",parked.X-3,parked.Y)});
                if(controllerRouter.ActiveId!=sourcePeer.LocalId)throw new Exception("Returning to original source waited for native hover cancellation");
                NativeMethods.GetCursorPos(out parked);
                hook.Invoke(controllerRouter,new object[]{new PhysicalInput("move",parked.X+5,parked.Y)});
                if(controllerRouter.ActiveId!=target.LocalId)throw new Exception("Re-entering target waited for source preparation");
                DriveTo(fixture.X-controllerRouter.Left,fixture.Y-controllerRouter.Top);
                var newHover=await Next(FileDragAction.HoverReady);
                if(newHover.State!=FileCopyState.Accepted||newHover.SessionId!=gesture||newHover.HoverEpoch!=3)
                    throw new Exception("Round trip changed source session or reused old hover epoch");
                expectedEpoch=3;
                controllerReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                own.BeginInvoke(new Action(CheckReady));await controllerReady.Task.WaitAsync(ct);
                var foreground=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                own.BeginInvoke(new Action(()=>{own.TopMost=false;own.TopMost=true;own.BringToFront();foreground.TrySetResult();}));
                await foreground.Task.WaitAsync(ct);
                DriveTo(fixture.X+3-controllerRouter.Left,fixture.Y-controllerRouter.Top);
                DriveTo(fixture.X-controllerRouter.Left,fixture.Y-controllerRouter.Top);
                while(!NativeMethods.GetCursorPos(out var pointer)||Math.Abs(pointer.X-fixture.X)>1||Math.Abs(pointer.Y-fixture.Y)>1)
                    await Task.Delay(5,ct);
                NativeMethods.GetCursorPos(out var finalPointer);
                if(WindowFromPoint(finalPointer)!=own.Handle)
                {
                    nint hit=WindowFromPoint(finalPointer);NativeMethods.GetWindowThreadProcessId(hit,out uint process);
                    string kind=System.Windows.Automation.AutomationElement.FromHandle(hit).Current.ClassName;
                    throw new IOException($"Dedicated coordinator test target is occluded by {kind}, PID={process}, HWND={hit}; expected={own.Handle}; refusing release");
                }
                hook.Invoke(controllerRouter,new object[]{new PhysicalInput("button",Data:1,Flags:1)});
                if(failExtraction)
                {
                    await failureStarted.Task.WaitAsync(ct);
                    var acceptedFailure=await Next(FileDragAction.DropResult);
                    if(acceptedFailure.State!=FileCopyState.Accepted)throw new IOException("Native failure target did not first accept the copy");
                    while(Volatile.Read(ref sourceEnded)==0)await Task.Delay(5,ct);
                    await VerifyControllerState(hasCopy:true);
                    await controller.GetOfferAsync(sourcePeer.LocalId,offer.Id,ct);
                    await target.GetOfferAsync(controller.LocalId,acceptedFailure.OfferId,ct);
                    allowFailure.Set();
                    await failureReported.Task.WaitAsync(ct);
                    var failed=await Next(FileDragAction.CopyResult);
                    if(failed.State!=FileCopyState.Failed)throw new Exception("A failed native extraction was reported as a successful copy");
                    while(Volatile.Read(ref sourceReleased)==0)await Task.Delay(5,ct);
                    await VerifyControllerState(hasCopy:false);
                    await MustRejectOffer(controller,sourcePeer.LocalId,offer.Id);
                    await MustRejectOffer(target,controller.LocalId,acceptedFailure.OfferId);
                    if(nativeDrops!=1||sourceCaptures!=1||sourceEnded!=1||sourceReleased!=1||userErrors==0
                        ||Directory.GetFileSystemEntries(destination).Length!=0||!File.ReadAllBytes(source).AsSpan().SequenceEqual(expected["source.txt"]!))
                        throw new Exception("Accepted native failure repeated a drop, retained resources, lost feedback or changed source data");
                    Console.WriteLine("PASS full controller/target coordinator accepts one native copy, releases input before extraction, receives actual OLE failure and releases source/relay authorization exactly once");
                    return;
                }
                if(loseAcceptance)
                {
                    await acceptanceLost.Task.WaitAsync(ct);
                    if(resetTargetResults)
                    {
                        var reset=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        own.BeginInvoke(new Action(()=>{try{resetResults!();reset.TrySetResult();}catch(Exception ex){reset.TrySetException(ex);}}));
                        await reset.Task.WaitAsync(ct);
                    }
                    await controller.ConnectAsync(targetAddress,null,ct);
                }
                var copyResult=await Next(loseAcceptance?FileDragAction.DropResult:FileDragAction.CopyResult);
                if(copyResult.State!=(resetTargetResults?FileCopyState.Unknown:FileCopyState.Succeeded))throw new IOException(copyResult.Error);
                while(Volatile.Read(ref sourceEnded)==0||Volatile.Read(ref sourceReleased)==0)await Task.Delay(5,ct);
                ShellDrop.Verify(destination,expected);
                if((!loseAcceptance&&controllerRouter.ActiveId!=target.LocalId)||sourceEnded!=1||sourceReleased!=1||sourceCaptures!=1||nativeDrops!=1)
                    throw new Exception("Controller changed input ownership or repeated source cleanup");
                if(loseAcceptance&&(resultQueries!=1||lostAcceptance!=1||controllerRouter.ActiveId!=controller.LocalId))
                    throw new Exception($"Connection recovery mismatch: queries={resultQueries}, lost={lostAcceptance}, active={controllerRouter.ActiveId}, local={controller.LocalId}, target={target.LocalId}");
                if(resetTargetResults)
                {
                    await VerifyControllerState(hasCopy:false);
                    await MustRejectOffer(controller,sourcePeer.LocalId,offer.Id);
                    if(userErrors==0)throw new Exception("Unknown target result was not reported to the user");
                    Console.WriteLine("PASS recreated target coordinator has no old result; controller queries once, reports unknown, releases source/copy holders and never repeats the native drop");
                    return;
                }
                Console.WriteLine("PASS controller crosses before preparation, returns to fixed source and re-enters target; one capture, epoch 3, one copy and one authorization release");
                if(loseAcceptance)Console.WriteLine("PASS lost acceptance over an actual closed TLS connection recovers by one result query, retains one native copy and releases its authorization");
                return;
                async Task VerifyControllerState(bool hasCopy)
                {
                    var inspected=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    own.BeginInvoke(new Action(()=>
                    {
                        try
                        {
                            var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                            var copies=(System.Collections.IDictionary)typeof(DragCoordinator).GetField("_sessionCopies",flags)!.GetValue(control)!;
                            if(typeof(DragCoordinator).GetField("_sessionController",flags)!.GetValue(control)!=null
                                ||copies.Count!=(hasCopy?1:0)||(bool)typeof(InputRouter).GetField("_dropPending",flags)!.GetValue(controllerRouter)!
                                ||controllerRouter.ActiveId!=(loseAcceptance?controller.LocalId:target.LocalId))
                                throw new Exception("Native copy lifetime retained the gesture/input or lost its independent copy holder");
                            inspected.TrySetResult();
                        }
                        catch(Exception ex){inspected.TrySetException(ex);}
                    }));
                    await inspected.Task.WaitAsync(ct);
                }
                async Task MustRejectOffer(BridgeNode reader,Guid provider,Guid id)
                {
                    try{await reader.GetOfferAsync(provider,id,ct);}
                    catch(IOException){return;}
                    throw new Exception("A failed copy left its file authorization readable");
                }
                void DriveTo(int x,int y)
                {
                    while(true)
                    {
                        var snapshot=controllerRouter.CurrentFileDragSnapshot(gesture,controllerRouter.ActiveId)!;
                        int dx=Math.Clamp(x-snapshot.X,-100,100),dy=Math.Clamp(y-snapshot.Y,-100,100);
                        if(dx==0&&dy==0)return;
                        NativeMethods.GetCursorPos(out var pointer);
                        hook.Invoke(controllerRouter,new object[]{new PhysicalInput("move",pointer.X+dx,pointer.Y+dy)});
                    }
                }
            }
            var request=ProtocolSmoke.Request(controller.LocalId,controller.LocalId,target.LocalId,target.LocalDevice.GeometryId,controller.LocalDevice.InputEpochId)
                with {OfferId=offer.Id,X=fixture.X-router.Left,Y=fixture.Y-router.Top,InputSequence=2};
            using var heartbeat=new System.Threading.Timer(_=>router.Accept(controller.LocalId,new ControlMessage{Kind="keepalive"}),null,0,250);
            await controller.SendAsync(target.LocalId,new ControlMessage{Kind="enter",InputSequence=1,X=request.X,Y=request.Y},ct);
            await controller.SendAsync(target.LocalId,new ControlMessage{Kind="move",InputSequence=2,X=request.X,Y=request.Y},ct);
            if(earlyFeedback)
            {
                var preview=request with {Action=FileDragAction.HoverFeedback,OfferId=Guid.Empty,ItemCount=1};
                var elapsed=System.Diagnostics.Stopwatch.StartNew();
                await Packet(preview);await WaitPreview(true,ct);
                Console.WriteLine($"First preview visible over paired TLS: {elapsed.Elapsed.TotalMilliseconds:F1} ms (no metadata/native preparation)");
                if(nativeDrops!=0||bridge.CaptureDiagnostics().State.Contains("targetActive=True")||Directory.GetFileSystemEntries(destination).Length!=0)
                    throw new IOException("Preview started native drag or wrote files");
                await Task.Delay(150,ct); // Deliberately withhold the metadata preparation request.
                await Packet(preview with {Action=FileDragAction.LeaveHover});await WaitPreview(false,ct);
                await Packet(preview);await Task.Delay(30,ct);
                if(PreviewVisible())throw new IOException("Late feedback resurrected a cancelled hover");
                request=request with {HoverEpoch=2,InputSequence=3};
                await controller.SendAsync(target.LocalId,new ControlMessage{Kind="move",InputSequence=3,X=request.X,Y=request.Y},ct);
                await Packet(request with {Action=FileDragAction.HoverFeedback,OfferId=Guid.Empty,ItemCount=1});await WaitPreview(true,ct);
                Console.WriteLine("PASS withheld metadata does not delay preview; leave clears it and stale preview cannot resurrect");
            }
            await Packet(request with {Action=FileDragAction.PrepareHover});
            var hover=await Next(FileDragAction.HoverReady);
            if(hover.State!=FileCopyState.Accepted)throw new IOException(hover.Error);
            if(earlyFeedback)
            {
                var foreground=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                own.BeginInvoke(new Action(()=>{own.TopMost=false;own.TopMost=true;own.BringToFront();foreground.TrySetResult();}));
                await foreground.Task.WaitAsync(ct);
                request=request with {InputSequence=4,X=request.X+3};
                await controller.SendAsync(target.LocalId,new ControlMessage{Kind="move",InputSequence=4,X=request.X,Y=request.Y},ct);
                while(!NativeMethods.GetCursorPos(out var pointer)||pointer.X!=fixture.X+3||pointer.Y!=fixture.Y)await Task.Delay(1,ct);
                NativeMethods.GetCursorPos(out var hit);
                if(WindowFromPoint(hit)!=own.Handle)throw new IOException("Dedicated feedback latency target is occluded; refusing release");
            }
            await Packet(request);
            var accepted=await Next(FileDragAction.DropResult);
            if(accepted.State!=FileCopyState.Accepted)throw new IOException(accepted.Error);
            var completed=await Next(FileDragAction.CopyResult);
            if(completed.State!=FileCopyState.Succeeded)throw new IOException(completed.Error);
            await Packet(request);
            var duplicate=await Next(FileDragAction.DropResult);
            if(duplicate.State!=FileCopyState.Succeeded)throw new Exception("Duplicate request lost the original copy outcome");
            await Packet(request with {Action=FileDragAction.QueryDrop});
            if((await Next(FileDragAction.DropResult)).State!=FileCopyState.Succeeded)throw new Exception("Drop result query was not stable");
            ShellDrop.Verify(destination,expected);
            if(Directory.GetFileSystemEntries(destination).Length!=1||!File.ReadAllBytes(source).AsSpan().SequenceEqual(expected["source.txt"]!))
                throw new Exception("Duplicate coordinated drop changed source or destination count");
            Console.WriteLine("PASS real coordinator over paired TLS: prepare, native hover, one drop, extraction result, duplicate request and result query");
            Task Packet(FileDragMessage packet)=>controller.SendAsync(target.LocalId,new ControlMessage{Kind="filedrag1",FileDrag=packet},ct);
            async Task<FileDragMessage> Next(FileDragAction action)
            {
                while(true)
                {
                    lock(responses)
                    {
                        int index=responses.FindIndex(p=>p.Action==action);
                        if(index>=0){var value=responses[index];responses.RemoveAt(index);return value;}
                    }
                    await arrived.WaitAsync(ct);
                }
            }
        }
        finally
        {
            allowFailure.Set();
            if(failureStarted.Task.IsCompleted)await failureReported.Task.WaitAsync(TimeSpan.FromSeconds(3));
            controller.MessageReceived-=Response;
            if(sourcePeer!=null)sourcePeer.MessageReceived-=SourceFixture;
            if(own!=null)own.BeginInvoke(new Action(()=>
            {
                if(localTarget)control?.Dispose();
                own.Close();
            }));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if(sourcePeer==null)controller.RevokeOffer(offer.Id);else sourcePeer.RevokeOffer(offer.Id);
            NativeMethods.MoveCursor(original.X,original.Y);
            Directory.Delete(root,true);
        }
    }

    private static bool PreviewVisible()=>IsWindowVisible(FindWindow(null,NativeDragFeedback.WindowTitle+" preview"));
    private static async Task WaitPreview(bool visible,CancellationToken ct)
    {while(PreviewVisible()!=visible)await Task.Delay(1,ct);}
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint FindWindow(string? kind,string title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(nint window,[MarshalAs(UnmanagedType.Interface)]ShellDrop.IDropTarget target);
    [DllImport("ole32.dll")] private static extern int RevokeDragDrop(nint window);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativeMethods.Point point);
}

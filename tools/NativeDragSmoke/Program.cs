using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;

internal static class Program
{
    [STAThread] static int Main(string[] args)
    {
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        if(args.Length>0&&args[0]==DesktopDragWorker.Argument)return DesktopDragWorker.Run(args);
        Console.OutputEncoding=System.Text.Encoding.UTF8;
        bool reverseDrop=Array.IndexOf(args,"--reverse-drop-only")>=0;
        if(reverseDrop||Array.IndexOf(args,"--drag-feedback-latency")>=0)
        {
            try{CheckFeedbackLatency(reverseDrop).GetAwaiter().GetResult();return 0;}
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        if(Array.IndexOf(args,"--drag-feedback-only")>=0||Array.IndexOf(args,"--drag-feedback-real-targets")>=0)
        {
            try{CheckDragFeedback(Array.IndexOf(args,"--drag-feedback-real-targets")>=0).GetAwaiter().GetResult();return 0;}
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        if (Array.IndexOf(args,"--drag-session-state-only")>=0)
        {
            try{GestureStateSmoke.Check();return 0;}
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        if (Array.IndexOf(args,"--file-drag-protocol-only")>=0)
        {
            try{CheckDragProtocol().GetAwaiter().GetResult();return 0;}
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        if (args.Length>0&&args[0]==DesktopDragCapture.Argument) return DesktopDragCapture.RunWorker(args);
        if (args.Length==2&&args[0]==ElevatedDragSmoke.FixtureArgument)
            return ElevatedDragSmoke.RunFixture(args[1]);
        if (Array.IndexOf(args,"--elevated-drag-only")>=0)
        {
            string testRoot=Path.Combine(Path.GetTempPath(),"NekoBridge-ElevatedDrag-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(testRoot);
            try { Run(testRoot,shellOnly:true,receiverOnly:false,elevatedDrag:true).GetAwaiter().GetResult(); return 0; }
            catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally { Directory.Delete(testRoot,true); }
        }
        if (Array.IndexOf(args,"--desktop-drag-protocol-only")>=0)
        {
            try { DesktopDragCaptureSmoke.Check().GetAwaiter().GetResult(); return 0; }
            catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (Array.IndexOf(args,"--local-data-only")>=0) return CheckLocalData();
        if (Array.IndexOf(args,"--real-desktop-source-only")>=0)
        {
            try{DesktopSourceSmoke.Check().GetAwaiter().GetResult();return 0;}
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        if (Array.IndexOf(args,"--explorer-source-return")>=0)
        {
            try
            {
                CheckSameIntegritySource(true,realExplorer:true).GetAwaiter().GetResult();
                CheckSameIntegritySource(true,remoteOrigin:true,realExplorer:true).GetAwaiter().GetResult();
                return 0;
            }
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        if (Array.IndexOf(args,"--explorer-source-cancel")>=0)
        {
            try{CheckSameIntegritySource(false,realExplorer:true,cancelSource:true).GetAwaiter().GetResult();return 0;}
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        if (Array.IndexOf(args,"--same-integrity-source-only")>=0)
        {
            try
            {
                bool returning=Array.IndexOf(args,"--return-to-source")>=0;
                CheckSameIntegritySource(returning).GetAwaiter().GetResult();
                if(returning)CheckSameIntegritySource(true,remoteOrigin:true).GetAwaiter().GetResult();
                return 0;
            }
            catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
        if (Array.IndexOf(args,"--handoff-input-only")>=0)
        {
            try{CheckHandoffInput().GetAwaiter().GetResult();return 0;}
            catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        }
        bool restoreCursor=Array.IndexOf(args,"--shell-only")<0;
        NekoBridge.Windows.Input.NativeMethods.GetCursorPos(out var originalCursor);
        using var watchdog=new System.Threading.Timer(_=>{if(restoreCursor){NekoBridge.Windows.Input.NativeMethods.InjectMouse(0,0,4);NekoBridge.Windows.Input.NativeMethods.MoveCursor(originalCursor.X,originalCursor.Y);}Console.Error.WriteLine("FAIL native smoke exceeded 10s; mouse released");Environment.Exit(2);},null,10000,Timeout.Infinite);
        string root=Path.Combine(Path.GetTempPath(),"NekoBridge-NativeSmoke-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{Run(root,Array.IndexOf(args,"--shell-only")>=0,Array.IndexOf(args,"--receiver-only")>=0,explorerTarget:Array.IndexOf(args,"--explorer-target-only")>=0,
            desktopTarget:Array.IndexOf(args,"--real-desktop-target-only")>=0).GetAwaiter().GetResult();Console.WriteLine("NATIVE DATA OBJECT SMOKE PASSED");return 0;}
        catch(Exception ex){Console.Error.WriteLine(ex.ToString());return 1;}
        finally{if(restoreCursor){NekoBridge.Windows.Input.NativeMethods.InjectMouse(0,0,4);NekoBridge.Windows.Input.NativeMethods.MoveCursor(originalCursor.X,originalCursor.Y);}Directory.Delete(root,true);}
    }
    static async Task CheckSameIntegritySource(bool returnToSource,bool remoteOrigin=false,bool realExplorer=false,bool cancelSource=false)
    {
        if(!DragSourceAccess.Elevated||NativeDragBridge.SystemLeftDown)
            throw new InvalidOperationException("Run on a high-integrity desktop with the mouse idle");
        using var cert=Identity("SameIntegrityCapture");
        await using var node=new BridgeNode(new AppSettings{Port=Port()},cert,()=>{});
        using var peerCert=Identity("SameIntegrityReceiver");
        var peerSettings=new AppSettings{Port=Port()};
        await using var peer=new BridgeNode(peerSettings,peerCert,()=>{});
        using var router=new InputRouter(node,Console.WriteLine);
        if(returnToSource)
        {
            node.LocalDevice=node.LocalDevice with {DropOnRelease=true,CaptureAfterCrossing=true};
            peer.LocalDevice=peer.LocalDevice with {DropOnRelease=true,CaptureAfterCrossing=true};
            await peer.StartAsync();
            peer.PairingEnabled=true;
            await node.ConnectAsync($"127.0.0.1:{peerSettings.Port}",peer.PairingKey);
            if(!node.SupportsCaptureAfterCrossing(peer.LocalId))throw new IOException("Background capture capability was not negotiated");
            await router.Ready.WaitAsync(TimeSpan.FromSeconds(2));
            router.SetLayout(new[]{node.LocalId,peer.LocalId});
        }
        using var bridge=new NativeDragBridge(node,Console.WriteLine);
        string? explorerRoot=realExplorer?Path.Combine(Path.GetTempPath(),"NekoBridge-ExplorerSmoke-"+Guid.NewGuid().ToString("N")):null;
        if(explorerRoot!=null)Directory.CreateDirectory(explorerRoot);
        string file=explorerRoot!=null?Path.Combine(explorerRoot,"NekoBridge-probe.txt"):Path.GetTempFileName();
        if(realExplorer)File.WriteAllText(file,"NekoBridge real Explorer source integrity check");
        NekoBridge.Windows.Input.NativeMethods.GetCursorPos(out var original);
        try
        {
            async Task CaptureAndReturn(NekoBridge.Windows.Input.NativeMethods.Point point,CancellationToken ct)
            {
                Guid dragId=Guid.Empty;
                var handle=typeof(InputRouter).GetMethod("HandlePhysical",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
                if(returnToSource&&!remoteOrigin)
                {
                    router.FileDragCrossed+=(id,source,target)=>{if(source==node.LocalId&&target==peer.LocalId)dragId=id;};
                    handle.Invoke(router,[new PhysicalInput("button",Data:1)]);
                    handle.Invoke(router,[new PhysicalInput("move",router.Left+router.Width-1,point.Y)]);
                    if(dragId==Guid.Empty||router.ActiveId!=peer.LocalId||!NativeDragBridge.SystemLeftDown)
                        throw new IOException("Pointer did not cross before file recognition");
                    Console.WriteLine("PASS first edge moves the pointer before Windows returns the file list");
                }
                if(returnToSource)
                {
                    if(remoteOrigin)
                    {
                        // The fixture injected the press into the original OLE source.
                        // Register that press as the controller's without pressing twice.
                        router.Accept(peer.LocalId,new ControlMessage{Kind="enter",X=point.X-router.Left,Y=point.Y-router.Top});
                        var held=(HashSet<int>)typeof(InputRouter).GetField("_receivedButtons",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(router)!;
                        held.Add(1);
                        if(!router.HoldRemoteSource(peer.LocalId))throw new IOException("Controlled source did not hold the drag");
                        router.AbortRemoteHandoff(peer.LocalId);
                        if(!NativeDragBridge.SystemLeftDown||!router.HoldRemoteSource(peer.LocalId))
                            throw new IOException("Aborting an uncommitted crossing ended the original drag");
                        dragId=Guid.NewGuid();
                        router.Accept(peer.LocalId,new ControlMessage{Kind="leave",Flags=3,Id=dragId});
                        if(!NativeDragBridge.SystemLeftDown||router.OwnerId!=Guid.Empty||!router.HasHeldRemoteSource(peer.LocalId,dragId))
                            throw new IOException("Leaving the controlled source released its original drag");
                    }
                }
                NekoBridge.Windows.Input.NativeMethods.GetCursorPos(out var anchor);
                var paths=await bridge.CaptureAtEdgeAsync(anchor.X,anchor.Y,ct);
                if(paths.Count!=1||paths[0]!=file)throw new IOException("Captured wrong file");
                DragSourceAccess.WithDesktopFileAccess(()=>{using var stream=File.OpenRead(paths[0]);});
                if(returnToSource)
                {
                    if(remoteOrigin)
                    {
                        router.Accept(peer.LocalId,new ControlMessage{Kind="enter",X=point.X-router.Left,Y=point.Y-router.Top});
                        if(!NativeDragBridge.SystemLeftDown||router.OwnerId!=peer.LocalId)
                            throw new IOException("Re-entering the controlled source lost its original drag");
                        return;
                    }
                    if(!router.CompleteCrossing(node.LocalId,point.X-router.Left,point.Y-router.Top,fileDragSource:node.LocalId,fileDragId:dragId)
                        ||!NativeDragBridge.SystemLeftDown||router.ActiveId!=node.LocalId)
                        throw new IOException("Return did not resume the original drag");
                    int releases=0;
                    void Released(FileDragReleaseSnapshot snapshot){if(snapshot.SessionId==dragId&&snapshot.TargetId==node.LocalId)releases++;}
                    router.FileDragReleased+=Released;
                    if((bool)handle.Invoke(router,[new PhysicalInput("button",Data:1,Flags:1)])!||releases!=1)
                        throw new IOException("Release on the source was not passed through to Windows");
                    router.FileDragReleased-=Released;
                }
            }
            void CancelOriginal()
            {
                Guid stale=Guid.NewGuid();bridge.BindSource(stale,node.LocalId);
                bridge.ObserveSourcePress();
                if(bridge.EndSource(stale,node.LocalId,false))throw new IOException("An earlier press retained the next gesture's native capture");
                Guid session=Guid.NewGuid();bridge.BindSource(session,node.LocalId);
                if(bridge.EndSource(Guid.NewGuid(),node.LocalId,false)||bridge.EndSource(session,Guid.NewGuid(),false)
                    ||!bridge.EndSource(session,node.LocalId,false)||bridge.EndSource(session,node.LocalId,false))
                    throw new IOException("A foreign or repeated source cleanup affected the original native drag");
            }
            await (realExplorer?ExplorerSmoke.Run(file,CaptureAndReturn,cancelSource?CancelOriginal:null)
                :CaptureSmoke.Run(file,true,CaptureAndReturn,shellData:true,returnToSource:returnToSource)).WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine("PASS elevated desktop Shell capture and source file access");
            if(returnToSource)Console.WriteLine($"PASS original Shell drag drops after returning to the {(remoteOrigin?"controlled":"controller")} source");
        }
        finally
        {
            NekoBridge.Windows.Input.NativeMethods.SetCursorPos(original.X,original.Y);
            File.Delete(file);
            if(explorerRoot!=null)Directory.Delete(explorerRoot);
        }
    }
    static async Task CheckFeedbackLatency(bool reverseDrop)
    {
        ProtocolSmoke.Check();
        using var first=Identity("Latency-Controller");using var second=Identity("Latency-Target");using var third=Identity("Latency-Source");
        var firstSettings=new AppSettings{Port=Port()};var secondSettings=new AppSettings{Port=Port()};var thirdSettings=new AppSettings{Port=Port()};
        await using var controller=new BridgeNode(firstSettings,first,()=>{});
        await using var target=new BridgeNode(secondSettings,second,()=>{});
        await using var source=new BridgeNode(thirdSettings,third,()=>{});
        foreach(var node in new[]{controller,target,source})node.LocalDevice=node.LocalDevice with
        {Width=NativeMethods.GetSystemMetrics(78),Height=NativeMethods.GetSystemMetrics(79),DropOnRelease=true,CaptureAfterCrossing=true,FileDragProtocol=1,
            GeometryId=Guid.NewGuid(),InputEpochId=Guid.NewGuid(),EarlyDragFeedback=true};
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await controller.StartAsync(stop.Token);await target.StartAsync(stop.Token);await source.StartAsync(stop.Token);
        target.PairingEnabled=source.PairingEnabled=true;
        await controller.ConnectAsync($"127.0.0.1:{secondSettings.Port}",target.PairingKey,stop.Token);
        await controller.ConnectAsync($"127.0.0.1:{thirdSettings.Port}",source.PairingKey,stop.Token);
        if(reverseDrop)
        {
            await CoordinatorSmoke.Check(controller,controller,stop.Token,source,earlyFeedback:true);
            await CoordinatorSmoke.Check(controller,controller,stop.Token,source,earlyFeedback:true,moveAfterRelease:true);
            return;
        }
        await CoordinatorSmoke.Check(controller,target,stop.Token,earlyFeedback:true);
        await CoordinatorSmoke.Check(controller,target,stop.Token,source,earlyFeedback:true);
        await CoordinatorSmoke.Check(controller,target,stop.Token,source,filesFound:false);
    }
    static async Task CheckDragFeedback(bool realTargets=false)
    {
        FeedbackVisualSmoke.CheckPlacement();
        SynchronizationContext.SetSynchronizationContext(null);
        using var first=Identity("Feedback-A");using var second=Identity("Feedback-B");
        var settings=new AppSettings{Port=Port()};
        await using var receiver=new BridgeNode(new AppSettings{Port=Port()},first,()=>{});
        await using var source=new BridgeNode(settings,second,()=>{});
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await receiver.StartAsync(stop.Token);await source.StartAsync(stop.Token);source.PairingEnabled=true;
        await receiver.ConnectAsync($"127.0.0.1:{settings.Port}",source.PairingKey,stop.Token);
        string root=Directory.CreateTempSubdirectory("NekoBridge-Feedback-").FullName;
        NativeMethods.GetCursorPos(out var original);
        try
        {
            string file=Path.Combine(root,"source.txt");File.WriteAllText(file,"native feedback");
            string secondFile=Path.Combine(root,"second.txt");File.WriteAllText(secondFile,"second item");
            var offer=source.CreateOffer(receiver.LocalId,new[]{file,secondFile});
            var expected=new Dictionary<string,byte[]?>{{"source.txt",File.ReadAllBytes(file)},{"second.txt",File.ReadAllBytes(secondFile)}};
            if(realTargets)
            {
                using var bridge=new NativeDragBridge(receiver,Console.WriteLine);
                using var router=new InputRouter(receiver,Console.WriteLine);await router.Ready.WaitAsync(stop.Token);
                router.LocalPointerMoved+=bridge.UpdatePointer;router.RemoteLeftChanged+=bridge.UpdateRemoteButton;
                string explorerFolder=Path.Combine(root,"NekoBridge-ExplorerSmoke-feedback");Directory.CreateDirectory(explorerFolder);
                await ExplorerSmoke.Drop(bridge,router,source.LocalId,offer.Id,explorerFolder,expected,captureFeedback:true);
                string name="NekoBridge-DesktopTarget-Feedback-"+Guid.NewGuid().ToString("N");
                string directory=Path.Combine(root,name);Directory.CreateDirectory(directory);File.Copy(file,Path.Combine(directory,"source.txt"));
                var desktopOffer=source.CreateOffer(receiver.LocalId,new[]{directory});
                var desktopExpected=new Dictionary<string,byte[]?>{{name,null},{name+"/source.txt",File.ReadAllBytes(file)}};
                await DesktopSourceSmoke.Target(bridge,router,source.LocalId,desktopOffer.Id,name,desktopExpected,false,captureFeedback:true);
                return;
            }
            foreach(bool local in new[]{false,true})
            foreach(bool right in new[]{false,true})
            {
                using var bridge=new NativeDragBridge(receiver,Console.WriteLine);
                using var router=new InputRouter(receiver,Console.WriteLine);await router.Ready.WaitAsync(stop.Token);
                router.LocalPointerMoved+=bridge.UpdatePointer;
                router.RemoteLeftChanged+=bridge.UpdateRemoteButton;
                await NativeDropSmoke.Check(bridge,router,source.LocalId,offer.Id,Path.Combine(root,$"{local}-{right}"),expected,right,
                    verifyFeedback:true,localFeedback:local);
            }
        }
        finally{NativeMethods.MoveCursor(original.X,original.Y);Directory.Delete(root,true);}
    }
    static async Task CheckHandoffInput()
    {
        using var cert=Identity("HandoffInputSmoke");
        await using var node=new BridgeNode(new AppSettings{DeviceName="HandoffInputSmoke",Port=Port()},cert,()=>{});
        using var router=new NekoBridge.Windows.Input.InputRouter(node,Console.WriteLine);
        await router.Ready.WaitAsync(TimeSpan.FromSeconds(2));
        HandoffInputSmoke.Check(router,node.LocalId,Guid.NewGuid());
    }
    static async Task CheckDragProtocol()
    {
        ProtocolSmoke.Check();
        using var first=Identity("DragProtocol-A");using var second=Identity("DragProtocol-B");
        var firstSettings=new AppSettings{Port=Port()};var secondSettings=new AppSettings{Port=Port()};
        await using var controller=new BridgeNode(firstSettings,first,()=>{});
        await using var target=new BridgeNode(secondSettings,second,()=>{});
        int width=NekoBridge.Windows.Input.NativeMethods.GetSystemMetrics(78),height=NekoBridge.Windows.Input.NativeMethods.GetSystemMetrics(79);
        controller.LocalDevice=controller.LocalDevice with {Width=width,Height=height,FileDragProtocol=1,GeometryId=Guid.NewGuid(),InputEpochId=Guid.NewGuid()};
        target.LocalDevice=target.LocalDevice with {Width=width,Height=height,FileDragProtocol=1,GeometryId=Guid.NewGuid(),InputEpochId=Guid.NewGuid()};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await controller.StartAsync(timeout.Token);await target.StartAsync(timeout.Token);target.PairingEnabled=true;
        await controller.ConnectAsync($"127.0.0.1:{secondSettings.Port}",target.PairingKey,timeout.Token);
        await ProtocolSmoke.Wire(controller,target,timeout.Token);
        await ProtocolSmoke.Input(controller,target,timeout.Token);
        using var diagnosticTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await DiagnosticExchangeSmoke.Check(controller,target,diagnosticTimeout.Token);
        using var healthTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await DragHealthSmoke.Check(controller,healthTimeout.Token);
        using var legacyIdentity=Identity("DragProtocol-Legacy");
        var legacySettings=new AppSettings{Port=Port()};
        await using var legacy=new BridgeNode(legacySettings,legacyIdentity,()=>{});
        legacy.LocalDevice=legacy.LocalDevice with {Width=width,Height=height,DropOnRelease=true,CaptureAfterCrossing=true};
        using var compatibilityTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await legacy.StartAsync(compatibilityTimeout.Token);legacy.PairingEnabled=true;
        await controller.ConnectAsync($"127.0.0.1:{legacySettings.Port}",legacy.PairingKey,compatibilityTimeout.Token);
        await ProtocolSmoke.Compatibility(controller,target,legacy,compatibilityTimeout.Token);
        using var nativeTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await CoordinatorSmoke.Check(controller,target,nativeTimeout.Token);
        using var sourceTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await SourceCoordinatorSmoke.Check(controller,target,sourceTimeout.Token);
        using var sourceRaceTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await SourceCoordinatorSmoke.Check(controller,target,sourceRaceTimeout.Token,immediateRelease:true);
        using var heartbeatTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await SourceCoordinatorSmoke.Check(controller,target,heartbeatTimeout.Token,heartbeatFailure:true);
        using var shutdownTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await SourceCoordinatorSmoke.Check(controller,target,shutdownTimeout.Token,shutdown:true);
        using var acceptedDisconnectTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await SourceCoordinatorSmoke.Check(controller,target,acceptedDisconnectTimeout.Token,disconnectAccepted:true);
        using var thirdIdentity=Identity("DragProtocol-Source");
        var thirdSettings=new AppSettings{Port=Port()};
        await using var source=new BridgeNode(thirdSettings,thirdIdentity,()=>{});
        source.LocalDevice=source.LocalDevice with {Width=width,Height=height,DropOnRelease=true,CaptureAfterCrossing=true,FileDragProtocol=1,GeometryId=Guid.NewGuid(),InputEpochId=Guid.NewGuid()};
        using var controllerTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await source.StartAsync(controllerTimeout.Token);source.PairingEnabled=true;
        await controller.ConnectAsync($"127.0.0.1:{thirdSettings.Port}",source.PairingKey,controllerTimeout.Token);
        await CoordinatorSmoke.Check(controller,target,controllerTimeout.Token,source);
        using var ordinaryTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await CoordinatorSmoke.Check(controller,target,ordinaryTimeout.Token,source,filesFound:false);
        using var ordinaryEarlyTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await CoordinatorSmoke.Check(controller,target,ordinaryEarlyTimeout.Token,source,filesFound:false,releaseBeforeIdentification:true);
        using var reconnectTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await CoordinatorSmoke.Check(controller,target,reconnectTimeout.Token,source,loseAcceptance:true);
        using var extractionFailureTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await CoordinatorSmoke.Check(controller,target,extractionFailureTimeout.Token,source,failExtraction:true);
        using var unknownResultTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await CoordinatorSmoke.Check(controller,target,unknownResultTimeout.Token,source,loseAcceptance:true,resetTargetResults:true);
    }
    static int CheckLocalData()
    {
        string root=Directory.CreateTempSubdirectory("NekoBridge-LocalDrop-").FullName;
        try
        {
            string file=Path.Combine(root,"source.txt"),folder=Path.Combine(root,"folder");
            File.WriteAllText(file,"source");Directory.CreateDirectory(folder);
            IDataObject data=NativeDragBridge.CreateLocalDropData(new[]{file,folder});
            var format=new FORMATETC{cfFormat=15,dwAspect=DVASPECT.DVASPECT_CONTENT,lindex=-1,tymed=TYMED.TYMED_HGLOBAL};
            if(data.QueryGetData(ref format)!=0)throw new IOException("Local OLE payload does not expose CF_HDROP");
            data.GetData(ref format,out var medium);
            try
            {
                if(medium.tymed!=TYMED.TYMED_HGLOBAL||medium.unionmember==IntPtr.Zero)throw new IOException("Local file-drop payload is empty");
            }
            finally{ReleaseStgMedium(ref medium);}
            Console.WriteLine("PASS local OLE file/folder payload; no input injected");return 0;
        }
        finally{Directory.Delete(root,true);}
    }
    static async Task Run(string root,bool shellOnly,bool receiverOnly,bool elevatedDrag=false,bool explorerTarget=false,bool desktopTarget=false)
    {
        using var certA=Identity("NativeSmoke-A");using var certB=Identity("NativeSmoke-B");
        var sa=new AppSettings{DeviceName="A",Port=Port()};var sb=new AppSettings{DeviceName="B",Port=Port()};
        await using var a=new BridgeNode(sa,certA,()=>{});await using var b=new BridgeNode(sb,certB,()=>{});
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await a.StartAsync(deadline.Token);await b.StartAsync(deadline.Token);b.PairingEnabled=true;
        await a.ConnectAsync($"127.0.0.1:{sb.Port}",b.PairingKey,deadline.Token);
        string source=Path.Combine(root,"sample.txt");byte[] bytes=System.Text.Encoding.UTF8.GetBytes("native virtual file smoke\n");File.WriteAllBytes(source,bytes);
        int sourceAccessCalls=0;
        IReadOnlyList<string> captured=elevatedDrag ? await ElevatedDragSmoke.Capture(root,source,b) : new[]{source};
        var offer=b.CreateOffer(a.LocalId,captured,action=>
        {
            Interlocked.Increment(ref sourceAccessCalls);
            if(elevatedDrag)DragSourceAccess.WithDesktopFileAccess(()=>
            {
                if(DragSourceAccess.CurrentIntegrityLevel()!=0x2000)throw new UnauthorizedAccessException("File access was not medium integrity");
                action();
            });
            else action();
        });
        if(sourceAccessCalls!=1)throw new IOException("Manifest did not use the source access scope");
        using var cache=new RemoteFileCache(a,b.LocalId,offer.Id,Console.WriteLine);
        int completionCount=0;
        var extractionEnded=new TaskCompletionSource<NativeCopyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var data=new VirtualFileDataObject(offer,cache,Console.WriteLine,result=>{Interlocked.Increment(ref completionCount);extractionEnded.TrySetResult(result);});
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{try{CheckNative(data,bytes,root);done.SetResult();}catch(Exception ex){done.SetException(ex);}});
        thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task.WaitAsync(deadline.Token);
        string cachedPath=await cache.Get(offer.Entries[0]);
        Marshal.ThrowExceptionForHR(data.StartOperation(null));
        data.EndOperation(0,null,1);
        data.EndOperation(unchecked((int)0x80004005),null,0);
        var ended=await extractionEnded.Task.WaitAsync(deadline.Token);
        if(!ended.Succeeded||!ended.Asynchronous||completionCount!=1||data.StartOperation(null)>=0)
            throw new IOException("Extraction completion was duplicated or its data object was reused");
        while(Directory.Exists(Path.GetDirectoryName(cachedPath)))await Task.Delay(5,deadline.Token);
        Console.WriteLine("PASS extraction ends once and removes its downloaded cache without waiting for garbage collection");
        using(var retained=b.RetainOffer(offer.Id))
        {
            b.RetireOffer(offer.Id);
            if((await a.GetOfferAsync(b.LocalId,offer.Id,deadline.Token)).Id!=offer.Id)
                throw new IOException("Ending the gesture removed the accepted copy's authorization");
            await using var retainedFile=await a.OpenRemoteFileAsync(b.LocalId,offer.Id,0,deadline.Token);
            using var contents=new MemoryStream();await retainedFile.CopyToAsync(contents,deadline.Token);
            if(!contents.ToArray().AsSpan().SequenceEqual(bytes))throw new IOException("Retained copy could not read the original file");
        }
        try{await a.GetOfferAsync(b.LocalId,offer.Id,deadline.Token);throw new Exception("Released copy authorization was still usable");}
        catch(IOException){}
        Console.WriteLine("PASS a copy retains file authorization after the gesture retires it; final release rejects new reads");
        if(Volatile.Read(ref sourceAccessCalls)<3)throw new IOException("Stream open or final validation bypassed the source access scope");
        if(!File.Exists(source)||!Convert.ToHexString(File.ReadAllBytes(source)).Equals(Convert.ToHexString(bytes)))throw new Exception("Source changed");
        string folder=Path.Combine(root,"tree");Directory.CreateDirectory(Path.Combine(folder,"nested"));Directory.CreateDirectory(Path.Combine(folder,"empty"));
        File.WriteAllBytes(Path.Combine(folder,"nested","payload.txt"),bytes);
        Directory.CreateDirectory(Path.Combine(folder,"目录"));
        File.WriteAllBytes(Path.Combine(folder,"目录","中文 空格.txt"),bytes);
        string zero=Path.Combine(root,"zero.txt");File.WriteAllBytes(zero,Array.Empty<byte>());
        var directoryOffer=b.CreateOffer(a.LocalId,new[]{folder,zero},DragSourceAccess.WithDesktopFileAccess);
        using var directoryCache=new RemoteFileCache(a,b.LocalId,directoryOffer.Id,Console.WriteLine);
        var directoryData=new VirtualFileDataObject(directoryOffer,directoryCache,Console.WriteLine);
        var expectedTree=new Dictionary<string,byte[]?>{{"tree",null},{"tree/nested",null},{"tree/empty",null},{"tree/nested/payload.txt",bytes},
            {"tree/目录",null},{"tree/目录/中文 空格.txt",bytes},{"zero.txt",Array.Empty<byte>()}};
        var reverseOffer=a.CreateOffer(b.LocalId,new[]{folder,zero},DragSourceAccess.WithDesktopFileAccess);
        using var reverseCache=new RemoteFileCache(b,a.LocalId,reverseOffer.Id,Console.WriteLine);
        var reverseData=new VirtualFileDataObject(reverseOffer,reverseCache,Console.WriteLine);
        var directoryDone=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var directoryThread=new Thread(()=>
        {
            try
            {
                Marshal.ThrowExceptionForHR(OleNative.OleInitialize(0));
                try
                {
                    ShellDrop.Check(directoryData,Path.Combine(root,"shell-tree-target"),expectedTree);
                    ShellDrop.Check(reverseData,Path.Combine(root,"shell-tree-reverse-target"),expectedTree);
                }
                finally{OleNative.OleUninitialize();}
                directoryDone.TrySetResult();
            }
            catch(Exception ex){directoryDone.TrySetException(ex);}
        }){IsBackground=true};
        directoryThread.SetApartmentState(ApartmentState.STA);directoryThread.Start();await directoryDone.Task.WaitAsync(deadline.Token);
        if(!File.ReadAllBytes(Path.Combine(folder,"nested","payload.txt")).AsSpan().SequenceEqual(bytes)||!Directory.Exists(Path.Combine(folder,"empty"))||new FileInfo(zero).Length!=0)throw new IOException("Directory source changed");
        Console.WriteLine("PASS paired TLS and Windows Shell copy in both directions; nested and empty directories, multi-select, zero-byte file; sources unchanged");
        if(shellOnly)return;
        using var bridge=new NativeDragBridge(a,Console.WriteLine);
        if(!receiverOnly&&!explorerTarget&&!desktopTarget)
        {
        await CaptureSmoke.Check(bridge,source).WaitAsync(TimeSpan.FromSeconds(10));
        await CaptureSmoke.Check(bridge,source,true).WaitAsync(TimeSpan.FromSeconds(10));
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var dragTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var operation=bridge.BeginRemoteDragAsync(b.LocalId,offer.Id,ready,commit.Task,started,dragTimeout.Token);
        try
        {
            await ready.Task.WaitAsync(dragTimeout.Token);commit.SetResult();
            await started.Task.WaitAsync(dragTimeout.Token);
            Console.WriteLine("PASS native DoDragDrop starts and emits feedback before any release");
        }
        finally{bridge.CancelRemoteDrag();try{await operation;}catch(OperationCanceledException){}}
        }
        using var router=new NekoBridge.Windows.Input.InputRouter(a,Console.WriteLine);
        await router.Ready.WaitAsync(TimeSpan.FromSeconds(2));
        router.RemoteLeftChanged+=bridge.UpdateRemoteButton;
        router.LocalPointerMoved+=bridge.UpdatePointer;
        router.CancelDragRequested+=bridge.CancelRemoteDrag;
        if(desktopTarget)
        {
            string name="NekoBridge-DesktopTarget-"+Guid.NewGuid().ToString("N");
            string ownSource=Path.Combine(root,name);
            Directory.CreateDirectory(Path.Combine(ownSource,"目录"));Directory.CreateDirectory(Path.Combine(ownSource,"empty"));
            File.WriteAllBytes(Path.Combine(ownSource,"目录","中文 空格.txt"),bytes);
            File.WriteAllBytes(Path.Combine(ownSource,"zero.txt"),Array.Empty<byte>());
            var desktopOffer=b.CreateOffer(a.LocalId,new[]{ownSource},DragSourceAccess.WithDesktopFileAccess);
            var desktopExpected=new Dictionary<string,byte[]?>{{name,null},{name+"/目录",null},{name+"/empty",null},
                {name+"/目录/中文 空格.txt",bytes},{name+"/zero.txt",Array.Empty<byte>()}};
            foreach(bool separateAgent in new[]{false,true})
                await DesktopSourceSmoke.Target(bridge,router,b.LocalId,desktopOffer.Id,name,desktopExpected,separateAgent);
            if(!File.ReadAllBytes(Path.Combine(ownSource,"目录","中文 空格.txt")).AsSpan().SequenceEqual(bytes)
                ||!File.Exists(Path.Combine(ownSource,"zero.txt")))throw new IOException("Desktop target drop changed the source");
            return;
        }
        if(explorerTarget)
        {
            string destination=Path.Combine(root,"NekoBridge-ExplorerSmoke-target");
            Directory.CreateDirectory(destination);
            await ExplorerSmoke.Drop(bridge,router,b.LocalId,directoryOffer.Id,destination,expectedTree);
            return;
        }
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-early-release"),expectedTree,false,releaseBeforeCommit:true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-final-target"),expectedTree,false,releaseDuringMove:true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-async-copy"),expectedTree,false,asyncCopy:true);
        using(var preparedBridge=new NativeDragBridge(Console.WriteLine))
        {
            router.RemoteLeftChanged+=preparedBridge.UpdateRemoteButton;router.LocalPointerMoved+=preparedBridge.UpdatePointer;router.CancelDragRequested+=preparedBridge.CancelRemoteDrag;
            try
            {
                await NativeDropSmoke.Check(preparedBridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-prepared-agent"),expectedTree,true,
                    preparedOffer:directoryOffer,openFile:(entry,token)=>a.OpenRemoteFileAsync(b.LocalId,directoryOffer.Id,entry.Index,token));
                Console.WriteLine("PASS desktop target adapter reuses native drag/cache/stream with prepared metadata and content access, without creating a BridgeNode");
                await NativeDropSmoke.Check(preparedBridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-desktop-worker"),expectedTree,false,
                    preparedOffer:directoryOffer,openFile:(entry,token)=>a.OpenRemoteFileAsync(b.LocalId,directoryOffer.Id,entry.Index,token),desktopAgent:true);
                Console.WriteLine("PASS separate desktop agent process verifies identity and runs actual Shell drop through independent control/content pipes, then exits");
                await NativeDropSmoke.Check(preparedBridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-worker-exit"),expectedTree,false,
                    preparedOffer:directoryOffer,openFile:(entry,token)=>a.OpenRemoteFileAsync(b.LocalId,directoryOffer.Id,entry.Index,token),desktopAgent:true,
                    agentFailure:NativeDropSmoke.AgentFailure.ExitWhileHovering);
                await NativeDropSmoke.Check(preparedBridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-worker-content-failure"),expectedTree,false,asyncCopy:true,
                    preparedOffer:directoryOffer,openFile:(entry,token)=>a.OpenRemoteFileAsync(b.LocalId,directoryOffer.Id,entry.Index,token),desktopAgent:true,
                    agentFailure:NativeDropSmoke.AgentFailure.ContentRead);
                byte[] interruptedBytes=new byte[1048576];
                for(int i=0;i<interruptedBytes.Length;i++)interruptedBytes[i]=(byte)(i%251);
                string interruptedSource=Path.Combine(root,"interrupted.bin");File.WriteAllBytes(interruptedSource,interruptedBytes);
                var interruptedOffer=b.CreateOffer(a.LocalId,new[]{interruptedSource},DragSourceAccess.WithDesktopFileAccess);
                long interruptedAt=0;
                async Task<Stream> OpenInterrupted(FileEntry entry,CancellationToken token)
                    =>new InterruptedFileStream(await a.OpenRemoteFileAsync(b.LocalId,interruptedOffer.Id,entry.Index,token),position=>
                        {interruptedAt=position;a.Disconnect(b.LocalId);});
                await NativeDropSmoke.Check(preparedBridge,router,b.LocalId,interruptedOffer.Id,Path.Combine(root,"native-worker-body-disconnect"),
                    new Dictionary<string,byte[]?>{{"interrupted.bin",interruptedBytes}},false,asyncCopy:true,
                    preparedOffer:interruptedOffer,openFile:OpenInterrupted,desktopAgent:true,agentFailure:NativeDropSmoke.AgentFailure.ContentDisconnect);
                if(interruptedAt<=0||interruptedAt>=interruptedBytes.Length||!File.ReadAllBytes(interruptedSource).AsSpan().SequenceEqual(interruptedBytes))
                    throw new IOException("Actual TLS interruption did not happen during content or changed source data");
                await a.ConnectAsync($"127.0.0.1:{sb.Port}",null,deadline.Token);
                Console.WriteLine($"PASS actual paired TLS file channel disconnects after {interruptedAt} of {interruptedBytes.Length} bytes; source is unchanged and control reconnects");
            }
            finally{router.RemoteLeftChanged-=preparedBridge.UpdateRemoteButton;router.LocalPointerMoved-=preparedBridge.UpdatePointer;router.CancelDragRequested-=preparedBridge.CancelRemoteDrag;}
        }
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-integrated-worker-cancel"),expectedTree,true,cancel:true,desktopBridge:true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-integrated-worker-copy"),expectedTree,true,desktopBridge:true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-worker-early-release"),expectedTree,false,releaseBeforeCommit:true,desktopBridge:true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-worker-async-copy"),expectedTree,false,asyncCopy:true,desktopBridge:true);
        Console.WriteLine("PASS native bridge desktop agent path cancels, re-enters and copies through its normal input callbacks");
        for(int i=0;i<7;i++)
            await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,$"native-cancel-target-{i}"),expectedTree,i%2!=0,true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-loop-left-target"),expectedTree,false);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-loop-right-target"),expectedTree,true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,directoryOffer.Id,Path.Combine(root,"native-release-position"),expectedTree,true,explicitDrop:true);
        await NativeDropSmoke.Check(bridge,router,b.LocalId,Guid.Empty,Path.Combine(root,"native-return-source-target"),expectedTree,false,localPaths:new[]{folder,zero});
        if(!File.ReadAllBytes(Path.Combine(folder,"nested","payload.txt")).AsSpan().SequenceEqual(bytes)||!File.Exists(zero))throw new IOException("Native drop changed source files");
        HandoffInputSmoke.Check(router,a.LocalId,b.LocalId);
        Console.WriteLine("PASS native drag cancellation without dropping on user desktop");
    }
    static void CheckNative(VirtualFileDataObject data,byte[] expected,string root)
    {
        Marshal.ThrowExceptionForHR(OleNative.OleInitialize(IntPtr.Zero));
        try
        {
            nint ptr=Marshal.GetComInterfaceForObject(data,typeof(IDataObject));
            try{Guid iid=typeof(IDataObject).GUID;int hr=Marshal.QueryInterface(ptr,ref iid,out var queried);Marshal.ThrowExceptionForHR(hr);Marshal.Release(queried);}finally{Marshal.Release(ptr);}
            Console.WriteLine("PASS IDataObject native COM identity");
            var format=new FORMATETC{cfFormat=unchecked((short)OleNative.RegisterClipboardFormat("FileGroupDescriptorW")),dwAspect=DVASPECT.DVASPECT_CONTENT,lindex=-1,tymed=TYMED.TYMED_HGLOBAL};
            data.GetData(ref format,out var medium);
            try{var mem=OleNative.GlobalLock(medium.unionmember);try{if(Marshal.ReadInt32(mem)!=1)throw new Exception("Descriptor count");if(Marshal.PtrToStringUni(mem+4+72)!="sample.txt")throw new Exception("Descriptor filename");}finally{OleNative.GlobalUnlock(medium.unionmember);}}finally{ReleaseStgMedium(ref medium);}
            Console.WriteLine("PASS native file descriptor layout");
            format.cfFormat=unchecked((short)OleNative.RegisterClipboardFormat("FileContents"));format.lindex=0;format.tymed=TYMED.TYMED_ISTREAM;
            data.GetData(ref format,out medium);
            try
            {
                var stream=(IStream)Marshal.GetObjectForIUnknown(medium.unionmember);stream.Stat(out var stat,1);if(stat.cbSize!=expected.Length)throw new Exception("Stream size");
                nint count=Marshal.AllocCoTaskMem(8);
                try{byte[] output=new byte[expected.Length];stream.Read(output,output.Length,count);if(Marshal.ReadInt32(count)!=output.Length||!Convert.ToHexString(output).Equals(Convert.ToHexString(expected)))throw new Exception("Native contents mismatch");}finally{Marshal.FreeCoTaskMem(count);}
            }
            finally{ReleaseStgMedium(ref medium);}
            Console.WriteLine("PASS COM IStream actual TLS file contents; source unchanged");
            ShellDrop.Check(data,Path.Combine(root,"shell-target"),new Dictionary<string,byte[]?>{{"sample.txt",expected}});
        }
        finally{OleNative.OleUninitialize();}
    }
    static int Port(){var l=new TcpListener(IPAddress.Loopback,0);l.Start();int p=((IPEndPoint)l.LocalEndpoint).Port;l.Stop();return p;}
    static X509Certificate2 Identity(string name){using var rsa=RSA.Create(2048);var req=new CertificateRequest("CN="+name,rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);using var c=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx),null,X509KeyStorageFlags.UserKeySet);}
    [DllImport("ole32.dll")] static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}

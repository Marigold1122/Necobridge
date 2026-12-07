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
        try{Run(root,Array.IndexOf(args,"--shell-only")>=0,Array.IndexOf(args,"--receiver-only")>=0).GetAwaiter().GetResult();Console.WriteLine("NATIVE DATA OBJECT SMOKE PASSED");return 0;}
        catch(Exception ex){Console.Error.WriteLine(ex.ToString());return 1;}
        finally{if(restoreCursor){NekoBridge.Windows.Input.NativeMethods.InjectMouse(0,0,4);NekoBridge.Windows.Input.NativeMethods.MoveCursor(originalCursor.X,originalCursor.Y);}Directory.Delete(root,true);}
    }
    static async Task CheckSameIntegritySource(bool returnToSource,bool remoteOrigin=false)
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
        string file=Path.GetTempFileName();
        NekoBridge.Windows.Input.NativeMethods.GetCursorPos(out var original);
        try
        {
            await CaptureSmoke.Run(file,true,async(point,ct)=>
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
                    void Released(Guid session,Guid target,int x,int y){if(session==dragId&&target==node.LocalId)releases++;}
                    router.FileDragReleased+=Released;
                    if((bool)handle.Invoke(router,[new PhysicalInput("button",Data:1,Flags:1)])!||releases!=1)
                        throw new IOException("Release on the source was not passed through to Windows");
                    router.FileDragReleased-=Released;
                }
            },shellData:true,returnToSource:returnToSource).WaitAsync(TimeSpan.FromSeconds(8));
            Console.WriteLine("PASS elevated desktop Shell capture and source file access");
            if(returnToSource)Console.WriteLine($"PASS original Shell drag drops after returning to the {(remoteOrigin?"controlled":"controller")} source");
        }
        finally
        {
            NekoBridge.Windows.Input.NativeMethods.SetCursorPos(original.X,original.Y);
            File.Delete(file);
        }
    }
    static async Task CheckHandoffInput()
    {
        using var cert=Identity("HandoffInputSmoke");
        await using var node=new BridgeNode(new AppSettings{DeviceName="HandoffInputSmoke",Port=Port()},cert,()=>{});
        using var router=new NekoBridge.Windows.Input.InputRouter(node,Console.WriteLine);
        await router.Ready.WaitAsync(TimeSpan.FromSeconds(2));
        HandoffInputSmoke.Check(router,node.LocalId,Guid.NewGuid());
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
    static async Task Run(string root,bool shellOnly,bool receiverOnly,bool elevatedDrag=false)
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
        var data=new VirtualFileDataObject(offer,cache,Console.WriteLine);
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{try{CheckNative(data,bytes,root);done.SetResult();}catch(Exception ex){done.SetException(ex);}});
        thread.SetApartmentState(ApartmentState.STA);thread.Start();await done.Task.WaitAsync(deadline.Token);
        if(Volatile.Read(ref sourceAccessCalls)<3)throw new IOException("Stream open or final validation bypassed the source access scope");
        if(!File.Exists(source)||!Convert.ToHexString(File.ReadAllBytes(source)).Equals(Convert.ToHexString(bytes)))throw new Exception("Source changed");
        string folder=Path.Combine(root,"tree");Directory.CreateDirectory(Path.Combine(folder,"nested"));Directory.CreateDirectory(Path.Combine(folder,"empty"));
        File.WriteAllBytes(Path.Combine(folder,"nested","payload.txt"),bytes);
        string zero=Path.Combine(root,"zero.txt");File.WriteAllBytes(zero,Array.Empty<byte>());
        var directoryOffer=b.CreateOffer(a.LocalId,new[]{folder,zero},DragSourceAccess.WithDesktopFileAccess);
        using var directoryCache=new RemoteFileCache(a,b.LocalId,directoryOffer.Id,Console.WriteLine);
        var directoryData=new VirtualFileDataObject(directoryOffer,directoryCache,Console.WriteLine);
        var expectedTree=new Dictionary<string,byte[]?>{{"tree",null},{"tree/nested",null},{"tree/empty",null},{"tree/nested/payload.txt",bytes},{"zero.txt",Array.Empty<byte>()}};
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
        if(!receiverOnly)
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
        router.CancelDragRequested+=bridge.CancelRemoteDrag;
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

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;
using Forms=System.Windows.Forms;
using NekoBridge.Core;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;

internal static class NativeDropSmoke
{
    internal enum AgentFailure { None, ExitWhileHovering, ContentRead, ContentDisconnect }
    internal static async Task Check(NativeDragBridge bridge,InputRouter router,Guid peer,Guid offer,string destination,IReadOnlyDictionary<string,byte[]?> expected,bool rightEdge,bool cancel=false,IReadOnlyList<string>? localPaths=null,bool explicitDrop=false,bool releaseBeforeCommit=false,bool releaseDuringMove=false,bool asyncCopy=false,
        FileOffer? preparedOffer=null,Func<FileEntry,CancellationToken,Task<Stream>>? openFile=null,bool desktopAgent=false,bool desktopBridge=false,AgentFailure agentFailure=AgentFailure.None,
        bool verifyFeedback=false,bool localFeedback=false)
    {
        if(agentFailure!=AgentFailure.None&&(!desktopAgent||agentFailure!=AgentFailure.ExitWhileHovering&&!asyncCopy))
            throw new ArgumentException("Agent failure checks require a separate agent and deferred content for a read failure");
        bool injectedReadFailure=false;
        var ready=new TaskCompletionSource<(Forms.Form Window,Point Center)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reentered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leftTarget=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int nativePresses=0;
        int blockNextOver=0;
        var overBlocked=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalDropped=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extractionStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copied=new TaskCompletionSource<NativeCopyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowExtraction=new ManualResetEventSlim();
        using var releaseOver=new ManualResetEventSlim();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var thread=new Thread(()=>
        {
            try
            {
                Marshal.ThrowExceptionForHR(OleNative.OleInitialize(0));
                try
                {
                    var bounds=Forms.Screen.PrimaryScreen!.Bounds;
                    using var window=new Forms.Form{FormBorderStyle=Forms.FormBorderStyle.None,ShowInTaskbar=false,TopMost=true,StartPosition=Forms.FormStartPosition.Manual,Bounds=new Rectangle(bounds.Width/2-100,bounds.Height/2-50,200,100)};
                    if(verifyFeedback){window.Bounds=new Rectangle(bounds.Width/2-240,bounds.Height/2-180,480,360);window.BackColor=Color.White;}
                    window.Shown+=(_,_)=>{window.BringToFront();Console.WriteLine($"Shell window bounds={window.Bounds} handle={window.Handle}");};
                    var shell=ShellDrop.Open(destination);
                    var proxy=new ShellDrop.ObservedTarget(shell,entered,reentered,dropped);
                    proxy.Left=()=>leftTarget.TrySetResult();
                    if(asyncCopy)proxy.DeferredCopy=data=>
                    {
                        var asyncData=(IDataObjectAsyncCapability)data;
                        Marshal.ThrowExceptionForHR(asyncData.StartOperation(null));
                        extractionStarted.TrySetResult();
                        var extraction=new Thread(()=>
                        {
                            int result=0;
                            try
                            {
                                if(!allowExtraction.Wait(TimeSpan.FromSeconds(3)))throw new TimeoutException("Async extraction was not resumed");
                                Marshal.ThrowExceptionForHR(OleNative.OleInitialize(0));
                                try{ShellDrop.Check(data,destination,expected);}
                                finally{OleNative.OleUninitialize();}
                            }
                            catch(Exception ex){result=Marshal.GetHRForException(ex);dropped.TrySetException(ex);}
                            finally{asyncData.EndOperation(result,null,result>=0?1u:0u);if(result>=0)dropped.TrySetResult();}
                        }){IsBackground=true};
                        extraction.SetApartmentState(ApartmentState.STA);extraction.Start();
                    };
                    if(releaseDuringMove)proxy.BeforeOver=()=>
                    {
                        if(Interlocked.Exchange(ref blockNextOver,0)!=1)return;
                        overBlocked.TrySetResult();
                        if(!releaseOver.Wait(TimeSpan.FromSeconds(3)))throw new TimeoutException("Blocked native target was not released");
                    };
                    using var finalPanel=new Forms.Panel{Bounds=new Rectangle(140,0,60,100),Visible=releaseDuringMove};
                    window.Controls.Add(finalPanel);
                    var finalShell=releaseDuringMove?ShellDrop.Open(destination+"-final"):null;
                    var finalProxy=finalShell!=null?new ShellDrop.ObservedTarget(finalShell,new TaskCompletionSource(),new TaskCompletionSource(),finalDropped):null;
                    nint finalHandle=finalProxy!=null?finalPanel.Handle:0;
                    nint handle=window.Handle;
                    NativeMethods.HookProc observe=(code,message,data)=>
                    {
                        if(code>=0&&message==0x201)Interlocked.Increment(ref nativePresses);
                        return NativeMethods.CallNextHookEx(0,code,message,data);
                    };
                    // A deliberately blocked OLE target must not also host a
                    // low-level hook: SendInput waits for that hook to return.
                    nint mouseHook=releaseDuringMove?0:NativeMethods.SetWindowsHookEx(14,observe,NativeMethods.GetModuleHandle(null),0);
                    if(!releaseDuringMove&&mouseHook==0)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    try
                    {
                        Marshal.ThrowExceptionForHR(RegisterDragDrop(handle,proxy));
                        if(finalProxy!=null)Marshal.ThrowExceptionForHR(RegisterDragDrop(finalHandle,finalProxy));
                        window.Shown+=(_,_)=>ready.TrySetResult((window,new Point(window.Left+window.Width/2,window.Top+window.Height/2)));
                        Forms.Application.Run(window);
                    }
                    finally
                    {
                        if(mouseHook!=0)NativeMethods.UnhookWindowsHookEx(mouseHook);
                        if(finalProxy!=null){RevokeDragDrop(finalHandle);Marshal.ReleaseComObject(finalShell!);GC.KeepAlive(finalProxy);}
                        RevokeDragDrop(handle);Marshal.ReleaseComObject(shell);GC.KeepAlive(proxy);GC.KeepAlive(observe);
                    }
                }
                finally{OleNative.OleUninitialize();}
                closed.TrySetResult();
            }
            catch(Exception ex){ready.TrySetException(ex);dropped.TrySetException(ex);closed.TrySetException(ex);}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        var target=await ready.Task.WaitAsync(timeout.Token);
        Task<bool>? operation=null;
        DesktopDragAgent? agent=null;
        Action<bool>? agentButton=null;
        try
        {
            void Move(int x,int y)
            {
                if(!localFeedback){router.Accept(peer,new ControlMessage{Kind="move",X=x-router.Left,Y=y-router.Top});return;}
                NativeMethods.MoveCursor(x,y);
                typeof(InputRouter).GetMethod("HandlePhysical",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(router,new object[]{new PhysicalInput("move",x,y)});
            }
            if(localFeedback)Move(router.Left+(rightEdge?router.Width-3:2),target.Center.Y);
            else router.Accept(peer,new ControlMessage{Kind="enter",X=rightEdge?router.Width-3:2,Y=target.Center.Y-router.Top});
            using var heartbeat=new System.Threading.Timer(_=>router.Accept(peer,new ControlMessage{Kind="keepalive"}),null,0,250);
            var prepared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if(desktopAgent)
            {
                NativeMethods.GetCursorPos(out var pointer);
                Task<Stream> OpenFile(FileEntry entry,CancellationToken ct)
                {
                    if(agentFailure!=AgentFailure.ContentRead)return openFile!(entry,ct);
                    injectedReadFailure=true;
                    throw new IOException("Injected source content read failure");
                }
                agent=await DesktopDragAgent.StartAsync(preparedOffer!,OpenFile,pointer.X,pointer.Y,Console.WriteLine,timeout.Token);
                agentButton=down=>{if(!down)agent.Release();};
                router.RemoteLeftChanged+=agentButton;router.LocalPointerMoved+=agent.UpdatePointer;router.CancelDragRequested+=agent.Cancel;
                operation=RunAgent();
                async Task<bool> RunAgent()
                {
                    prepared.TrySetResult();await commit.Task.WaitAsync(timeout.Token);agent.Commit();
                    try{await agent.Started.Task.WaitAsync(timeout.Token);started.TrySetResult();}
                    catch(OperationCanceledException)when(agent.Accepted.Task.IsCompletedSuccessfully&&!agent.Accepted.Task.Result){return false;}
                    bool accepted=await agent.Accepted.Task.WaitAsync(timeout.Token);
                    if(accepted)_=ObserveCopy();
                    return accepted;
                }
                async Task ObserveCopy()
                {try{copied.TrySetResult(await agent.CopyEnded.Task);}catch(Exception ex){copied.TrySetException(ex);}}
            }
            else if(desktopBridge)operation=bridge.BeginDesktopDragAsync(peer,offer,prepared,commit.Task,started,timeout.Token,result=>copied.TrySetResult(result));
            else operation=preparedOffer==null
                ?bridge.BeginRemoteDragAsync(peer,offer,prepared,commit.Task,started,timeout.Token,localPaths,copyCompleted:result=>copied.TrySetResult(result))
                :bridge.BeginPreparedDragAsync(preparedOffer,openFile!,prepared,commit.Task,started,timeout.Token,result=>copied.TrySetResult(result));
            await prepared.Task.WaitAsync(timeout.Token);
            if(releaseBeforeCommit)bridge.UpdateRemoteButton(false);
            var startup=System.Diagnostics.Stopwatch.StartNew();
            commit.TrySetResult();
            // Move before startup acknowledgement: the starter must use the
            // latest target position, not pin the pointer to the entry edge.
            Move(target.Center.X,target.Center.Y);
            if(releaseBeforeCommit)
            {
                if(await operation.WaitAsync(timeout.Token)||dropped.Task.IsCompleted||nativePresses!=0)
                    throw new InvalidOperationException("Release before native startup created a drop or a native press");
                Console.WriteLine("PASS release before commit never starts a native drag or clicks the desktop");
                return;
            }
            await started.Task.WaitAsync(timeout.Token);
            Console.WriteLine($"OLE commit to first feedback: {startup.Elapsed.TotalMilliseconds:F1} ms");
            // Reassert the dedicated target after the IDE/tool host may take focus.
            // Never release unless the native hit-test belongs to our test window.
            var foreground=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            target.Window.BeginInvoke(new Action(()=>{target.Window.TopMost=false;target.Window.TopMost=true;target.Window.BringToFront();foreground.TrySetResult();}));
            await foreground.Task.WaitAsync(timeout.Token);
            if(router.OwnerId!=(localFeedback?Guid.Empty:peer))throw new InvalidOperationException("Synthetic starter incorrectly changed receiver ownership");
            Move(target.Center.X+3,target.Center.Y);
            await WaitForCursor(target.Center.X+3,target.Center.Y,timeout.Token);
            NativeMethods.GetCursorPos(out var actual);
            Console.WriteLine($"Receiver move actual=({actual.X},{actual.Y}) expected=({target.Center.X+3},{target.Center.Y}) owner={router.OwnerId==peer} targetHit={WindowFromPoint(actual)==target.Window.Handle}");
            var hit=WindowFromPoint(actual);NativeMethods.GetWindowThreadProcessId(hit,out var hitPid);
            Console.WriteLine($"Receiver hit HWND={hit} PID={hitPid} target={target.Window.Handle}");
            if(hit!=target.Window.Handle)throw new InvalidOperationException("Dedicated test target is occluded; refusing release");
            await entered.Task.WaitAsync(timeout.Token);
            if(verifyFeedback)
            {
                nint visual;
                while((visual=FindWindow(null,NativeDragFeedback.WindowTitle))==0)await Task.Delay(5,timeout.Token);
                var feedback=(NativeDragFeedback)Forms.Control.FromHandle(visual)!;
                bool follows=false;
                while(!follows)
                {
                    var checkedImage=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    feedback.BeginInvoke(new Action(()=>
                    {
                        try
                        {
                            int pointer=(int)typeof(NativeDragFeedback).GetField("pointerExtent",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(feedback)!;
                            int pointerPixels=pointer*feedback.DeviceDpi/96;
                            bool matches=feedback.Visible&&feedback.Width==64*feedback.DeviceDpi/96
                                &&feedback.Height==feedback.Width&&feedback.Left>target.Center.X+3
                                &&!feedback.Bounds.IntersectsWith(new Rectangle(target.Center.X+3,target.Center.Y,pointerPixels,pointerPixels))
                                &&System.Math.Abs(feedback.Top-target.Center.Y)<pointerPixels/2;
                            if(matches)feedback.Update();
                            checkedImage.TrySetResult(matches);
                        }
                        catch(Exception ex){checkedImage.TrySetException(ex);}
                    }));
                    follows=await checkedImage.Task.WaitAsync(timeout.Token);
                    if(!follows)await Task.Delay(5,timeout.Token);
                }
                FeedbackVisualSmoke.Capture($"{(localFeedback?"local":"remote")}-{(rightEdge?"right":"left")}",actual.X,actual.Y,whiteBackground:true);
                Console.WriteLine($"PASS independent native outline {feedback.Width}x{feedback.Height} visible from {(rightEdge?"right":"left")} edge using {(localFeedback?"local physical":"received remote")} pointer; screenshot saved");
                if(WindowFromPoint(actual)!=target.Window.Handle)throw new IOException("Feedback intercepted the native target");
            }
            if(agentFailure==AgentFailure.ExitWhileHovering)
            {
                using(var worker=System.Diagnostics.Process.GetProcessById((int)agent!.WorkerId))
                {
                    worker.Kill();await worker.WaitForExitAsync(timeout.Token);
                }
                await ExpectFailure(operation,timeout.Token);
                await ExpectFailure(agent.CopyEnded.Task,timeout.Token);
                if(dropped.Task.IsCompleted||Directory.GetFileSystemEntries(destination).Length!=0||nativePresses!=0)
                    throw new IOException("Exited desktop agent dropped files or injected a native press");
                router.Accept(peer,new ControlMessage{Kind="move",X=target.Center.X+12-router.Left,Y=target.Center.Y-router.Top});
                await WaitForCursor(target.Center.X+12,target.Center.Y,timeout.Token);
                Console.WriteLine("PASS actual desktop worker termination ends the hover with failure, no copy or injected press, and input remains responsive");
                return;
            }
            if(releaseDuringMove)
            {
                Interlocked.Exchange(ref blockNextOver,1);
                router.Accept(peer,new ControlMessage{Kind="move",X=target.Center.X+4-router.Left,Y=target.Center.Y-router.Top});
                await overBlocked.Task.WaitAsync(timeout.Token);
                try
                {
                    router.Accept(peer,new ControlMessage{Kind="move",X=target.Center.X+60-router.Left,Y=target.Center.Y-router.Top});
                    bridge.UpdateRemoteButton(false);
                }
                finally{releaseOver.Set();}
                await operation.WaitAsync(timeout.Token);
                await finalDropped.Task.WaitAsync(timeout.Token);
                if(dropped.Task.IsCompleted||Directory.GetFileSystemEntries(destination).Length!=0)
                    throw new InvalidOperationException("An old native callback dropped into the previous folder");
                ShellDrop.Verify(destination+"-final",expected);
                Console.WriteLine("PASS release queued behind a blocked old target copies only into the final native folder");
                return;
            }
            if(!cancel&&!verifyFeedback)
            {
                // Continuous movement must update the real OLE target, including
                // leaving and re-entering it, without starting any native press.
                Move(target.Center.X+120,target.Center.Y);
                await WaitForCursor(target.Center.X+120,target.Center.Y,timeout.Token);
                await leftTarget.Task.WaitAsync(timeout.Token);
                Move(target.Center.X+3,target.Center.Y);
                await WaitForCursor(target.Center.X+3,target.Center.Y,timeout.Token);
                await reentered.Task.WaitAsync(timeout.Token);
            }
            if(cancel)
            {
                router.Accept(peer,new ControlMessage{Kind="leave",Flags=1});
                router.Accept(peer,new ControlMessage{Kind="enter",X=target.Center.X+12-router.Left,Y=target.Center.Y-router.Top});
                await WaitForCursor(target.Center.X+12,target.Center.Y,timeout.Token);
                try{await operation.WaitAsync(TimeSpan.FromSeconds(3));}catch(OperationCanceledException){}
                if(dropped.Task.IsCompleted)throw new InvalidOperationException("Cancelled session reached Shell Drop");
                if(!NativeMethods.GetCursorPos(out var returned)||Math.Abs(returned.X-target.Center.X-12)>1||Math.Abs(returned.Y-target.Center.Y)>1)
                    throw new InvalidOperationException("Old OLE session moved the cursor after re-entry");
                Console.WriteLine("PASS native leave and immediate re-entry preserve the new cursor position without dropping");
                return;
            }
            if(localPaths!=null)await ReleaseThroughHook(bridge,timeout.Token);
            else if(explicitDrop)
            {
                if(dropped.Task.IsCompleted)throw new IOException("Shell dropped before physical release");
                NativeMethods.GetCursorPos(out var beforeValidation);
                if(router.CanDropFile(Guid.NewGuid(),target.Center.X+3-router.Left,target.Center.Y-router.Top)
                    ||router.CanDropFile(peer,target.Center.X+12-router.Left,target.Center.Y-router.Top)
                    ||!router.CanDropFile(peer,target.Center.X+3-router.Left,target.Center.Y-router.Top))
                    throw new InvalidOperationException("Only the active controller may use the saved drop position");
                if(!NativeMethods.GetCursorPos(out var afterValidation)||afterValidation.X!=beforeValidation.X||afterValidation.Y!=beforeValidation.Y)
                    throw new InvalidOperationException("Validating a drop moved the pointer");
                bridge.UpdateRemoteButton(false);
            }
            else if(localFeedback)bridge.UpdateRemoteButton(false);
            else router.Accept(peer,new ControlMessage{Kind="button",Data=1,Flags=1});
            await operation.WaitAsync(timeout.Token);
            if(asyncCopy)
            {
                await extractionStarted.Task.WaitAsync(timeout.Token);
                if(copied.Task.IsCompleted||Directory.GetFileSystemEntries(destination).Length!=0)
                    throw new InvalidOperationException("Native acceptance was reported as completed extraction");
                bridge.CancelRemoteDrag();
                if(agentFailure==AgentFailure.None)
                    await Check(bridge,router,peer,offer,destination+"-next-hover",expected,!rightEdge,cancel:true);
                if(copied.Task.IsCompleted)throw new InvalidOperationException("Next hover cancellation cancelled the accepted copy");
                allowExtraction.Set();
            }
            if(agentFailure is AgentFailure.ContentRead or AgentFailure.ContentDisconnect)
            {
                await ExpectFailure(dropped.Task,timeout.Token);
                await ExpectFailure(copied.Task,timeout.Token);
                if(agentFailure==AgentFailure.ContentRead&&!injectedReadFailure||nativePresses!=0)
                    throw new IOException("Agent content failure was not exercised or injected a native press");
                Console.WriteLine($"PASS accepted desktop worker extraction reports {agentFailure} failure without claiming successful completion");
                return;
            }
            await dropped.Task.WaitAsync(timeout.Token);
            var copyResult=await copied.Task.WaitAsync(timeout.Token);
            if(!copyResult.Succeeded||copyResult.Asynchronous!=asyncCopy)
                throw new InvalidOperationException("Native copy completion did not match the extraction result");
            if(nativePresses!=0)throw new InvalidOperationException("Receiver startup injected a native left-button press");
            ShellDrop.Verify(destination,expected);
            Console.WriteLine($"PASS receiver InputRouter.Accept enter/commit/move/buttonUp from {(rightEdge?"right":"left")} edge invokes Shell target and writes actual network files");
            if(asyncCopy)Console.WriteLine("PASS accepted async copy survives the next hover and cancellation before reading its files");
        }
        finally
        {
            releaseOver.Set();
            allowExtraction.Set();
            if(extractionStarted.Task.IsCompleted)
            {
                if(agentFailure is AgentFailure.ContentRead or AgentFailure.ContentDisconnect)await ExpectFailure(dropped.Task,CancellationToken.None);
                else await dropped.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            bridge.CancelRemoteDrag();
            agent?.Cancel();
            if(operation!=null)
            {
                try{await operation.WaitAsync(TimeSpan.FromSeconds(3));}
                catch(OperationCanceledException){}
                catch(IOException)when(agentFailure==AgentFailure.ExitWhileHovering){}
            }
            NativeMethods.InjectMouse(0,0,4);
            target.Window.BeginInvoke(new Action(target.Window.Close));
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(1));
            if(agent!=null)
            {
                router.RemoteLeftChanged-=agentButton;router.LocalPointerMoved-=agent.UpdatePointer;router.CancelDragRequested-=agent.Cancel;
                agent.Dispose();await agent.Finished.WaitAsync(TimeSpan.FromSeconds(3));
                try
                {
                    using var worker=System.Diagnostics.Process.GetProcessById((int)agent.WorkerId);
                    await worker.WaitForExitAsync(timeout.Token);
                    if(worker.ExitCode!=0&&agentFailure==AgentFailure.None)throw new IOException("Desktop agent process failed after native test");
                }
                catch(ArgumentException){ /* Worker already exited. */ }
            }
        }
    }
    private static async Task ExpectFailure(Task task,CancellationToken ct)
    {
        try{await task.WaitAsync(TimeSpan.FromSeconds(3),ct);}
        catch(Exception ex)when(task.IsFaulted&&ex is not TimeoutException){return;}
        throw new IOException("Expected a concrete operation failure, but the task succeeded");
    }
    private static async Task WaitForCursor(int x,int y,CancellationToken ct)
    {
        // SendInput acknowledges insertion, not delivery through the hook chain.
        while (!NativeMethods.GetCursorPos(out var point)||Math.Abs(point.X-x)>1||Math.Abs(point.Y-y)>1)
            await Task.Delay(5,ct);
    }
    private static async Task ReleaseThroughHook(NativeDragBridge bridge,CancellationToken ct)
    {
        const uint marker=0x4E425453;
        var seen=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hook=new InputHooks(input=>
        {
            if(input.SourceExtraInfo!=marker||input.Kind!="button"||input.Data!=1||input.Flags!=1)return false;
            bridge.UpdateRemoteButton(false);
            seen.TrySetResult();
            return true; // OLE must finish via the bridge, not this test event.
        },Console.WriteLine);
        await hook.Ready.WaitAsync(ct);
        var release=new NativeMethods.Input{Type=0,Union=new NativeMethods.InputUnion{Mouse=new NativeMethods.MouseInput{Flags=4,ExtraInfo=marker}}};
        if(SendInput(1,ref release,Marshal.SizeOf<NativeMethods.Input>())!=1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        await seen.Task.WaitAsync(ct);
        Console.WriteLine("PASS low-level hook returned from local drag release");
    }
    [DllImport("user32.dll",SetLastError=true)] private static extern uint SendInput(uint count,ref NativeMethods.Input input,int size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern nint FindWindow(string? className,string title);

    [DllImport("user32.dll")] static extern nint WindowFromPoint(NativeMethods.Point point);
    [DllImport("ole32.dll")] static extern int RegisterDragDrop(nint window,[MarshalAs(UnmanagedType.Interface)]ShellDrop.IDropTarget target);
    [DllImport("ole32.dll")] static extern int RevokeDragDrop(nint window);
}

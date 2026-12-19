using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NekoBridge.Core;
using NekoBridge.Windows.Input;

namespace NekoBridge.Windows.DragDrop;

public sealed class NativeDragBridge : IDisposable
{
    private readonly BridgeNode? node;
    private readonly Action<string> log;
    private readonly Action<string> reportCopyFailure;
    private readonly object gate = new();
    private readonly TaskCompletionSource<HelperWindow> apartment = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<WeakReference<VirtualFileDataObject>> objects = new();
    private readonly List<WeakReference<RemoteFileCache>> caches = new();
    private readonly HashSet<DesktopDragAgent> agents=new();
    private readonly CancellationTokenSource lifetime = new();
    private SourceDropCapture? capture;
    private NativeSourceDrag? sourceDrag;
    private uint sourcePressThread,sourcePressProcess;
    private DragSession? session;
    private bool disposed;
    private bool apartmentStarted;
    private Task<DesktopDragCapture.PreparedCapture>? preparedCapture;
    private NativeDragFeedback? feedbackPreview;
    private System.Windows.Forms.Timer? previewTimer;
    private Guid previewId;
    private CancellationTokenRegistration previewRegistration;
    internal static bool SystemLeftDown => (NativeMethods.GetAsyncKeyState(1) & 0x8000) != 0;
    internal string DiagnosticState=>CaptureDiagnostics().State;
    internal (Guid Session,string State,bool Available) CaptureDiagnostics()
    {
            uint foreground=NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(),out _);
            var info=new NativeMethods.GuiThreadInfo{Size=Marshal.SizeOf<NativeMethods.GuiThreadInfo>()};
            bool captureKnown=foreground!=0&&NativeMethods.GetGUIThreadInfo(foreground,ref info);
            NativeMethods.GetWindowThreadProcessId(info.Capture,out uint captureProcess);
            if(!Monitor.TryEnter(gate))return(Guid.Empty,$"stateLockBusy=True foregroundCaptureKnown={captureKnown} foregroundCaptureProcess={captureProcess}",false);
            try{return(session?.DiagnosticId??sourceDrag?.SessionId??Guid.Empty,
                $"sourceSession={sourceDrag?.SessionId:N} sourceProcess={sourceDrag?.Process} sourceThread={sourceDrag?.Thread} sourceCaptured={sourceDrag?.StillCaptured()} pressProcess={sourcePressProcess} pressThread={sourcePressThread} foregroundCaptureKnown={captureKnown} foregroundCaptureProcess={captureProcess} targetActive={session!=null} targetDown={session?.Down} targetCancelled={session?.Cancelled} desktopAgents={agents.Count} disposed={disposed}",true);}
            finally{Monitor.Exit(gate);}
    }

    public NativeDragBridge(BridgeNode node, Action<string> log, Action<string>? reportCopyFailure = null)
        :this(log,reportCopyFailure)
    {
        this.node = node ?? throw new ArgumentNullException(nameof(node));
        _=WarmFeedbackAsync();
        DesktopChanged(DesktopReadiness.GetShellWindow());
    }
    private nint desktop;
    internal void DesktopChanged(nint shell)
    {
        if(!DragSourceAccess.Elevated)return;
        lock(gate)
        {
            if(disposed||desktop==shell)return;
            desktop=shell;
            if(preparedCapture is {} old){preparedCapture=null;_=DisposePreparedCaptureAsync(old);}
            if(shell==0)return;
            var token=lifetime.Token;
            _=Task.Run(()=>WarmDesktopAsync(shell,token),token);
        }
    }
    private async Task WarmDesktopAsync(nint shell,CancellationToken token)
    {
        // Explorer can own a desktop before its automation service accepts requests.
        for(int attempt=0;attempt<5;attempt++)
        {
            Task<DesktopDragCapture.PreparedCapture>? pending=null;
            try
            {
                if(attempt>0)await Task.Delay(250<<(attempt-1),token).ConfigureAwait(false);
                if(token.IsCancellationRequested||DesktopReadiness.GetShellWindow()!=shell)return;
                if(!DragSourceAccess.RequiresDesktopWorker())return;
                lock(gate)
                {
                    if(disposed||desktop!=shell||preparedCapture!=null)return;
                    preparedCapture=pending=DesktopDragCapture.PrepareAsync(token);
                }
                await pending.ConfigureAwait(false);
                if(!token.IsCancellationRequested)
                {
                    DragDiagnostics.Stage(Guid.Empty,"desktop-warmup-ready");
                    SafeLog("桌面拖放预热完成。");
                }
                return;
            }
            catch(Exception ex)
            {
                lock(gate)
                {
                    if(disposed||desktop!=shell||token.IsCancellationRequested)return;
                    if(pending!=null&&preparedCapture!=pending)return; // taken by a real drag
                    if(pending!=null)preparedCapture=null;
                }
                if(ex is UnauthorizedAccessException||attempt==4)
                {
                    DragDiagnostics.Failure("desktop-warmup",ex);
                    ReportCopyFailure("桌面拖放预热失败，拖放时将重新检查："+ex.Message);
                    return;
                }
                SafeLog("等待桌面拖放服务："+ex.Message);
            }
        }
    }
    internal NativeDragBridge(Action<string> log,Action<string>? reportCopyFailure=null)
    {
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.reportCopyFailure = reportCopyFailure ?? log;
    }
    private void RunApartment()
    {
        int hr = OleNative.OleInitialize(IntPtr.Zero);
        if (hr < 0) { apartment.TrySetException(Marshal.GetExceptionForHR(hr)!); return; }
        try
        {
            using var window = new HelperWindow();
            _ = window.Handle;
            apartment.TrySetResult(window);
            Application.Run();
        }
        catch (Exception ex) { apartment.TrySetException(ex); SafeLog("OLE 拖放线程失败：" + ex.Message); }
        finally { OleNative.OleUninitialize(); }
    }
    private void SafeLog(string message) { try { log(message); } catch { /* Logging must not unwind OLE callbacks. */ } }
    private void ReportCopyFailure(string message) { try { reportCopyFailure(message); } catch { /* Do not unwind the Shell callback. */ } }
    private async Task InvokeAsync(Action<HelperWindow> action,bool shuttingDown=false)
    {
        lock(gate)
        {
            if(disposed&&!shuttingDown)throw new ObjectDisposedException(nameof(NativeDragBridge));
            if(!apartmentStarted)
            {
                if(shuttingDown)return;
                apartmentStarted=true;
                var thread=new Thread(RunApartment){IsBackground=true,Name="NekoBridge OLE drag"};
                thread.SetApartmentState(ApartmentState.STA);
                try{thread.Start();}
                catch(Exception ex){apartment.TrySetException(ex);throw;}
            }
        }
        HelperWindow window = await apartment.Task.ConfigureAwait(false);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.BeginInvoke(new Action(() => { try { action(window); done.TrySetResult(); } catch (Exception ex) { done.TrySetException(ex); } }));
        }
        catch (Exception ex) { done.TrySetException(ex); }
        await done.Task.ConfigureAwait(false);
    }
    private async Task WarmFeedbackAsync()
    {
        try{await InvokeAsync(_=>{feedbackPreview??=new NativeDragFeedback(1){Text=NativeDragFeedback.WindowTitle+" preview"};feedbackPreview.Warm();}).ConfigureAwait(false);}
        catch(Exception ex){if(!lifetime.IsCancellationRequested)SafeLog("Drag feedback warmup failed: "+ex.Message);}
    }
    internal Task ShowFeedbackPreviewAsync(Guid id,int itemCount,CancellationToken ct)
    {
        long requestedAt=System.Diagnostics.Stopwatch.GetTimestamp();
        return InvokeAsync(_=>
        {
            ct.ThrowIfCancellationRequested();
            CloseFeedbackPreview();
            feedbackPreview??=new NativeDragFeedback(itemCount){Text=NativeDragFeedback.WindowTitle+" preview"};
            feedbackPreview.SetItemCount(itemCount);
            var visualId=Guid.NewGuid();previewId=visualId;
            try
            {
                if(!NativeMethods.GetCursorPos(out var point))throw new System.ComponentModel.Win32Exception();
                feedbackPreview.Follow(point.X,point.Y);
                DragDiagnostics.Stage(id,$"feedback-preview-visible paintMs={System.Diagnostics.Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds:F2}");
                previewTimer??=CreatePreviewTimer();previewTimer.Start();
                previewRegistration=ct.Register(()=>HideFeedbackPreview(visualId));
            }
            catch{CloseFeedbackPreview();throw;}
        });
    }
    private System.Windows.Forms.Timer CreatePreviewTimer()
    {
        var timer=new System.Windows.Forms.Timer{Interval=16};
        timer.Tick+=(_,_)=>
        {
            try
            {
                if(previewId!=Guid.Empty&&NativeMethods.GetCursorPos(out var point))feedbackPreview!.Follow(point.X,point.Y);
            }
            catch(Exception ex){CloseFeedbackPreview();SafeLog("Drag feedback update failed: "+ex.Message);}
        };
        return timer;
    }
    private async void HideFeedbackPreview(Guid id)
    {
        try{await InvokeAsync(_=>{if(previewId==id)CloseFeedbackPreview();}).ConfigureAwait(false);}
        catch(Exception ex){if(!lifetime.IsCancellationRequested)SafeLog("Drag feedback close failed: "+ex.Message);}
    }
    private void CloseFeedbackPreview()
    {
        previewRegistration.Dispose();previewRegistration=default;
        previewId=Guid.Empty;previewTimer?.Stop();feedbackPreview?.Hide();
    }
    public async Task<IReadOnlyList<string>> CaptureAtEdgeAsync(int x, int y, CancellationToken ct)
    {
        if (DragSourceAccess.RequiresDesktopWorker())
        {
            Task<DesktopDragCapture.PreparedCapture> worker;
            lock(gate)
            {
                if(disposed)throw new ObjectDisposedException(nameof(NativeDragBridge));
                worker=preparedCapture is {IsFaulted:false,IsCanceled:false} ready?ready:DesktopDragCapture.PrepareAsync(lifetime.Token);
                if(preparedCapture is {IsFaulted:true} failed)_=failed.Exception;
                preparedCapture=null;
            }
            try
            {
                var prepared=await worker.WaitAsync(ct).ConfigureAwait(false);
                return await prepared.CaptureAsync(x,y,ct).ConfigureAwait(false);
            }
            finally
            {
                _=DisposePreparedCaptureAsync(worker);
                lock(gate){if(!disposed&&preparedCapture==null)preparedCapture=DesktopDragCapture.PrepareAsync(lifetime.Token);}
            }
        }
        SourceDropCapture? pending = null;
        try
        {
            await InvokeAsync(_ =>
            {
                ct.ThrowIfCancellationRequested();
                CloseCapture();
                pending = capture = new SourceDropCapture();
                pending.ShowAt(x, y);
            }).ConfigureAwait(false);
            var paths = await pending!.Files.WaitAsync(ct).ConfigureAwait(false);
            SafeLog("拖放阶段：捕获到文件列表。");
            return paths;
        }
        finally
        {
            // A late cancellation must not close a newer capture window.
            if (pending != null) await CancelCaptureAsync(pending).ConfigureAwait(false);
        }
    }
    private async Task DisposePreparedCaptureAsync(Task<DesktopDragCapture.PreparedCapture> worker)
    {
        try{(await worker.ConfigureAwait(false)).Dispose();}
        catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
        catch(Exception ex){SafeLog("Desktop capture preparation failed: "+ex.Message);}
    }
    public void CancelCapture() { _ = CancelCaptureAsync(); }
    public void BindSource(Guid sessionId,Guid controllerId)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            var bound = NativeSourceDrag.Bind(sessionId,controllerId,sourcePressThread,sourcePressProcess);
            if (sourceDrag is {} previous && previous.StillCaptured())
            {
                if (previous.SessionId != sessionId || previous.ControllerId != controllerId)
                    throw new IOException("来源仍有另一份原生拖动。");
                return;
            }
            sourceDrag = bound;
        }
    }
    public void ObserveSourcePress()
    {
        // OLE can reuse the same hidden capture HWND for another drag. A new
        // physical/received press ends the old binding even if HWND/PID match.
        // Late cleanup for that old session must never cancel the new gesture.
        lock(gate)
        {
            sourceDrag=null;
            sourcePressThread=sourcePressProcess=0;
            if(NativeMethods.GetCursorPos(out var point))
                sourcePressThread=NativeMethods.GetWindowThreadProcessId(NativeMethods.WindowFromPoint(point),out sourcePressProcess);
        }
    }
    public bool RequestSourceCancel(Guid sessionId,Guid controllerId)
    {
        lock(gate)
        {
            if(sourceDrag is not {} bound||bound.SessionId!=sessionId||bound.ControllerId!=controllerId)return false;
            bound.Cancel();
            return true;
        }
    }
    public bool EndSource(Guid sessionId,Guid controllerId,bool returnedToSource)
    {
        lock (gate)
        {
            if (sourceDrag is not {} bound || bound.SessionId != sessionId || bound.ControllerId != controllerId) return false;
            if (!returnedToSource) bound.Cancel();
            sourceDrag = null;
            return true;
        }
    }
    public async Task<bool> EndSourceAsync(Guid sessionId,Guid controllerId,bool returnedToSource,CancellationToken ct)
    {
        NativeSourceDrag bound;
        lock(gate)
        {
            if(sourceDrag is not {} current||current.SessionId!=sessionId||current.ControllerId!=controllerId)return false;
            bound=current;
            if(!returnedToSource)bound.Cancel();
        }
        if(!returnedToSource)
        {
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromSeconds(2));
            while(bound.StillCaptured())await Task.Delay(5,stop.Token).ConfigureAwait(false);
        }
        lock(gate)
        {
            if(ReferenceEquals(sourceDrag,bound))sourceDrag=null;
        }
        return true;
    }
    internal Task<bool> EndCurrentSourceAsync(CancellationToken ct)
    {
        lock(gate)
        {
            return sourceDrag is {} bound?EndSourceAsync(bound.SessionId,bound.ControllerId,false,ct):Task.FromResult(false);
        }
    }
    private async Task CancelCaptureAsync(SourceDropCapture? expected = null)
    {
        try
        {
            await InvokeAsync(_ => { if (expected == null || ReferenceEquals(capture, expected)) CloseCapture(); },shuttingDown:true).ConfigureAwait(false);
        }
        catch (Exception ex) { SafeLog("关闭捕获窗口失败：" + ex.Message); }
    }
    private void CloseCapture() { capture?.Dispose(); capture = null; }

    public Task<bool> BeginRemoteDragAsync(Guid sourcePeer, Guid offerId, TaskCompletionSource prepared, Task commit, TaskCompletionSource started, CancellationToken ct, IReadOnlyList<string>? localPaths = null, Guid? diagnosticId = null, Action<NativeCopyResult>? copyCompleted = null, FileOffer? preparedOffer = null)
        =>BeginDragAsync(sourcePeer,offerId,prepared,commit,started,ct,localPaths,diagnosticId,copyCompleted,preparedOffer,null,
            localPaths==null&&DragSourceAccess.RequiresDesktopWorker());
    internal Task<bool> BeginDesktopDragAsync(Guid sourcePeer,Guid offerId,TaskCompletionSource prepared,Task commit,
        TaskCompletionSource started,CancellationToken ct,Action<NativeCopyResult> copyCompleted)
        =>BeginDragAsync(sourcePeer,offerId,prepared,commit,started,ct,null,null,copyCompleted,null,null,true);
    internal Task<bool> BeginPreparedDragAsync(FileOffer offer,Func<FileEntry,CancellationToken,Task<Stream>> openFile,TaskCompletionSource prepared,
        Task commit,TaskCompletionSource started,CancellationToken ct,Action<NativeCopyResult> copyCompleted)
        =>BeginDragAsync(Guid.Empty,offer.Id,prepared,commit,started,ct,null,null,copyCompleted,offer,openFile,false);
    private async Task<bool> BeginDragAsync(Guid sourcePeer,Guid offerId,TaskCompletionSource prepared,Task commit,TaskCompletionSource started,
        CancellationToken ct,IReadOnlyList<string>? localPaths,Guid? diagnosticId,Action<NativeCopyResult>? copyCompleted,
        FileOffer? preparedOffer,Func<FileEntry,CancellationToken,Task<Stream>>? openFile,bool desktopAgent)
    {
        void NotifyCopy(NativeCopyResult result)
        {
            try { copyCompleted?.Invoke(result); }
            catch (Exception ex) { SafeLog("复制结果回调失败：" + ex.Message); }
        }
        DragSession current;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session != null) throw new InvalidOperationException("已有远程拖放进行中。");
            // This state is installed BEFORE awaiting metadata. A release during
            // preparation must never be lost by resetting Down after the await.
            if (!NativeMethods.GetCursorPos(out var position)) throw new System.ComponentModel.Win32Exception();
            current = new DragSession { Position = PackPosition(position.X, position.Y),DiagnosticId=diagnosticId??Guid.Empty }; session = current;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token, current.Stop.Token);
        using CancellationTokenRegistration registration = stop.Token.Register(() => { current.Cancelled = true; RequestWake(current); });
        try
        {
            System.Runtime.InteropServices.ComTypes.IDataObject data;
            VirtualFileDataObject? remoteData = null;
            int itemCount;
            if (localPaths != null)
            {
                itemCount=localPaths.Count;
                DataObject? local = null;
                DragSourceAccess.WithDesktopFileAccess(() => local = CreateLocalDropData(localPaths));
                data = local!;
            }
            else
            {
                FileOffer offer = preparedOffer??await (node??throw new InvalidOperationException("缺少文件来源通道。"))
                    .GetOfferAsync(sourcePeer, offerId, stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (!current.Down) return false;
                if(desktopAgent)
                    return await RunDesktopTarget(current,sourcePeer,offer,prepared,commit,started,stop.Token,NotifyCopy).ConfigureAwait(false);
                itemCount=offer.ItemCount;
                var cache = openFile!=null?new RemoteFileCache(openFile,SafeLog):new RemoteFileCache(node!,sourcePeer,offerId,SafeLog);
                try { remoteData = new VirtualFileDataObject(offer, cache, ReportCopyFailure, NotifyCopy); }
                catch { cache.Dispose(); throw; }
                lock (gate)
                {
                    if (disposed) { remoteData.Abort(); throw new ObjectDisposedException(nameof(NativeDragBridge)); }
                    objects.RemoveAll(weak => !weak.TryGetTarget(out _));
                    caches.RemoveAll(weak => !weak.TryGetTarget(out _));
                    objects.Add(new WeakReference<VirtualFileDataObject>(remoteData));
                    caches.Add(new WeakReference<RemoteFileCache>(cache));
                }
                data = remoteData;
            }
            bool copied = false;
            try
            {
                await InvokeAsync(_ => { }).WaitAsync(stop.Token).ConfigureAwait(false);
                prepared.TrySetResult();
                await commit.WaitAsync(stop.Token).ConfigureAwait(false);
                await InvokeAsync(_ =>
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (!current.Down) return;
                    CloseCapture();
                    // Each hover owns its message window. Destroying it removes
                    // queued wakes before another hover can start on this STA.
                    using var window = new HelperWindow(() => { current.NativeDown = false; Wake(current); });
                    using var feedback=new NativeDragFeedback(itemCount);
                    long firstPosition=Volatile.Read(ref current.Position);
                    feedback.Follow(unchecked((int)firstPosition),(int)(firstPosition>>32));
                    CloseFeedbackPreview();
                    DragDiagnostics.Stage(current.DiagnosticId,"feedback-native-visible");
                    using var feedbackTimer=new System.Windows.Forms.Timer{Interval=16};
                    feedbackTimer.Tick+=(_,_)=>
                    {
                        try
                        {
                            if(!current.Down||current.Cancelled){feedback.Hide();return;}
                            long position=Volatile.Read(ref current.Position);
                            feedback.Follow(unchecked((int)position),(int)(position>>32));
                        }
                        catch(Exception ex){RecordInputFailure(current,ex);current.Stop.Cancel();}
                    };
                    feedbackTimer.Start();
                    current.Origin = window.PointToScreen(Point.Empty);
                    current.Started = started;
                    Interlocked.Exchange(ref current.Handle, window.Handle);
                    try
                    {
                        if (!current.Down) return;
                        if (diagnosticId is {} id) DragDiagnostics.Cursor(id,"ole-direct-start");
                        Wake(current);
                        if (current.Failure != null) throw new IOException("无法启动原生拖放。", current.Failure);
                        int result = OleNative.DoDragDrop(data, current, 1, out uint effect);
                        if (current.Failure != null) throw new IOException("原生拖放消息发送失败。", current.Failure);
                        if (result < 0) Marshal.ThrowExceptionForHR(result);
                        copied = result == OleNative.Drop && (effect & 1) != 0;
                        if (current.DropRequested && !copied)
                            throw new IOException("目标程序未接受文件复制，请在可写入的文件夹内松开鼠标。");
                        if (copied)
                        {
                            if (remoteData != null) remoteData.CompleteSynchronous(effect);
                            else NotifyCopy(new NativeCopyResult(0, effect, false));
                        }
                        SafeLog(copied ? "远程复制已交给目标程序。" : "远程拖放已取消。");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref current.Handle, IntPtr.Zero);
                        GC.KeepAlive(data);
                    }
                }).ConfigureAwait(false);
                // Cancellation is acknowledged only after the native loop exits.
                // Never publish this STA as reusable while it still owns OLE.
                if (!copied) stop.Token.ThrowIfCancellationRequested();
                return copied;
            }
            finally { if (!copied) remoteData?.Abort(); }
        }
        catch (Exception ex)
        {
            prepared.TrySetException(ex);
            started.TrySetException(ex);
            throw;
        }
        finally
        {
            prepared.TrySetCanceled();
            started.TrySetCanceled();
            lock (gate) { if (ReferenceEquals(session, current)) session = null; }
            current.Stop.Dispose();
        }
    }
    private async Task<bool> RunDesktopTarget(DragSession current,Guid sourcePeer,FileOffer offer,TaskCompletionSource prepared,
        Task commit,TaskCompletionSource started,CancellationToken ct,Action<NativeCopyResult> notify)
    {
        DesktopDragAgent? agent=null;
        bool accepted=false;
        try
        {
            long point=Volatile.Read(ref current.Position);
            agent=await DesktopDragAgent.StartAsync(offer,(entry,token)=>node!.OpenRemoteFileAsync(sourcePeer,offer.Id,entry.Index,token),
                unchecked((int)point),(int)(point>>32),SafeLog,ct).ConfigureAwait(false);
            lock(gate)
            {
                ObjectDisposedException.ThrowIf(disposed,this);
                agents.Add(agent);current.Agent=agent;
                RequestWake(current);
            }
            prepared.TrySetResult();
            await Task.WhenAny(commit,agent.Accepted.Task).WaitAsync(ct).ConfigureAwait(false);
            if(commit.IsCompleted)
            {
                await commit.ConfigureAwait(false);agent.Commit();
                try{await agent.Started.Task.WaitAsync(ct).ConfigureAwait(false);
                    await InvokeAsync(_=>CloseFeedbackPreview()).ConfigureAwait(false);started.TrySetResult();}
                catch(OperationCanceledException)when(agent.Accepted.Task.IsCompletedSuccessfully&&!agent.Accepted.Task.Result){return false;}
            }
            try{accepted=await agent.Accepted.Task.WaitAsync(ct).ConfigureAwait(false);}
            catch(OperationCanceledException)when(agent.Accepted.Task.IsCompletedSuccessfully&&agent.Accepted.Task.Result){accepted=true;}
            if(accepted)_=ObserveDesktopCopy(agent,notify);
            return accepted;
        }
        catch(OperationCanceledException)when(agent!=null&&ct.IsCancellationRequested)
        {
            agent.Cancel();
            // The desktop worker acknowledges cancellation after its OLE loop
            // exits. Do not declare this hover gone merely because its token fired.
            accepted=await agent.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if(accepted){_=ObserveDesktopCopy(agent,notify);return true;}
            throw;
        }
        finally
        {
            lock(gate){if(ReferenceEquals(current.Agent,agent))current.Agent=null;}
            if(!accepted&&agent!=null)
            {
                agent.Dispose();
                using var exit=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try{await agent.WaitForExitAsync(exit.Token).ConfigureAwait(false);}
                finally{lock(gate)agents.Remove(agent);}
            }
        }
    }
    private async Task ObserveDesktopCopy(DesktopDragAgent agent,Action<NativeCopyResult> notify)
    {
        try{notify(await agent.CopyEnded.Task.ConfigureAwait(false));}
        catch(Exception ex)
        {
            SafeLog("桌面代理文件提取未完成："+ex.Message);
            notify(new NativeCopyResult(ex.HResult,0,true));
        }
        finally{agent.Dispose();lock(gate)agents.Remove(agent);}
    }
    internal static DataObject CreateLocalDropData(IReadOnlyList<string> paths)
    {
        var files = new System.Collections.Specialized.StringCollection();
        foreach (string path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || (!File.Exists(path) && !Directory.Exists(path)))
                throw new IOException("源文件已不可访问，无法继续拖放。");
            files.Add(path);
        }
        var data = new DataObject();
        data.SetFileDropList(files);
        return data;
    }
    public void UpdateRemoteButton(bool isDown)
    {
        lock (gate)
        {
            if (isDown || session is not {} current || !current.Down) return;
            current.Down = false;
            if(current.Agent is {} agent){agent.Release();return;}
            // Consume the release on the OLE STA after the preceding pointer
            // messages. An older QueryContinueDrag must not drop on an old target.
            IntPtr handle = Volatile.Read(ref current.Handle);
            if (handle != IntPtr.Zero && !OleNative.PostMessage(handle, HelperWindow.ReleaseMessage, IntPtr.Zero, IntPtr.Zero)
                && Volatile.Read(ref current.Handle) == handle)
                RecordInputFailure(current, new System.ComponentModel.Win32Exception());
        }
    }
    public void UpdatePointer(int x, int y)
    {
        lock (gate)
        {
            if (session is not {} current || !current.Down) return;
            Interlocked.Exchange(ref current.Position, PackPosition(x, y));
            Wake(current);
        }
    }
    private static long PackPosition(int x, int y) => unchecked((long)(uint)x | ((long)y << 32));
    public void CancelRemoteDrag()
    {
        lock (gate) { if (session != null) { session.Cancelled = true; session.Stop.Cancel(); } }
    }
    private static void RecordInputFailure(DragSession current, Exception error)
    {
        Interlocked.CompareExchange(ref current.Failure, error, null);
        current.Cancelled = true;
    }
    private static void RequestWake(DragSession current)
    {
        // May be called by a low-level hook under InputRouter's lock. Never
        // inject or wait here: SendInput can wait for that very hook to return.
        Wake(current);
    }
    private static void Wake(DragSession current)
    {
        if(current.Agent is {} agent)
        {
            if(current.Cancelled)agent.Cancel();
            else if(!current.Down)agent.Release();
            else{long position=Volatile.Read(ref current.Position);agent.UpdatePointer(unchecked((int)position),(int)(position>>32));}
            return;
        }
        IntPtr handle = Volatile.Read(ref current.Handle);
        if (handle == IntPtr.Zero) return;
        try
        {
            // OLE needs a mouse message with real client coordinates to perform
            // its first hit-test. Post only to our window: no global input,
            // cursor displacement, key-state mutation, or native button press.
            long position = Volatile.Read(ref current.Position);
            int x = unchecked((int)position), y = (int)(position >> 32);
            int packed = unchecked((ushort)(x - current.Origin.X) | ((ushort)(y - current.Origin.Y) << 16));
            if (!OleNative.PostMessage(handle, 0x200, current.NativeDown ? new IntPtr(1) : IntPtr.Zero, new IntPtr(packed))
                && Volatile.Read(ref current.Handle) == handle)
                throw new System.ComponentModel.Win32Exception();
        }
        catch (Exception ex) { RecordInputFailure(current, ex); }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return; disposed = true;
            try { sourceDrag?.Cancel(); }
            catch (Exception ex) { SafeLog("来源拖动退出失败：" + ex.Message); }
            sourceDrag = null;
            if (session != null) { session.Cancelled = true; RequestWake(session); }
            lifetime.Cancel();
            if(preparedCapture is {} worker){_=DisposePreparedCaptureAsync(worker);preparedCapture=null;}
            foreach(var agent in agents)agent.Dispose();
            agents.Clear();
            foreach (WeakReference<VirtualFileDataObject> weak in objects) if (weak.TryGetTarget(out VirtualFileDataObject? data)) data.Abort();
            foreach (WeakReference<RemoteFileCache> weak in caches) if (weak.TryGetTarget(out RemoteFileCache? cache)) cache.Abort();
            objects.Clear(); caches.Clear();
        }
        _ = ShutdownAsync();
        GC.SuppressFinalize(this);
    }
    private async Task ShutdownAsync()
    {
        try { await InvokeAsync(_ => { CloseCapture();CloseFeedbackPreview();previewTimer?.Dispose();feedbackPreview?.Dispose(); Application.ExitThread(); },shuttingDown:true).ConfigureAwait(false); }
        catch (Exception ex) { SafeLog("拖放线程退出失败：" + ex.Message); }
        finally { lifetime.Dispose(); }
    }
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class DragSession : IDropSource
    {
        internal Guid DiagnosticId;
        internal volatile bool Down = true, NativeDown = true, Cancelled;
        internal Exception? Failure;
        internal IntPtr Handle;
        internal volatile DesktopDragAgent? Agent;
        internal long Position;
        internal Point Origin;
        internal TaskCompletionSource? Started;
        internal bool DropRequested;
        internal readonly CancellationTokenSource Stop = new();
        // Target input is logical: pressing a native button here would click the
        // destination before OLE takes capture. Only release after OLE feedback can drop.
        public int QueryContinueDrag(bool escape, uint keys)
        {
            if (escape || Cancelled) return OleNative.Cancel;
            if (NativeDown) return OleNative.Ok;
            if (Started?.Task.IsCompletedSuccessfully != true) return OleNative.Cancel;
            DropRequested = true;
            return OleNative.Drop;
        }
        public int GiveFeedback(uint effect)
        {
            try
            {
                if (Down && !Cancelled)
                {
                    Started?.TrySetResult();
                }
                return OleNative.DefaultCursors;
            }
            catch(Exception ex){RecordInputFailure(this,ex);return OleNative.DefaultCursors;}
        }
    }
}

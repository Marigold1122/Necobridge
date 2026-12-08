using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

internal sealed class DesktopDragAgent : IDisposable
{
    private readonly Guid session;
    private readonly NamedPipeClientStream control,content;
    private readonly Action<string> log;
    private readonly Process worker;
    private readonly Task workerExit;
    private readonly CancellationTokenSource stop=new();
    private readonly Channel<DesktopDragFrame> outgoing=Channel.CreateBounded<DesktopDragFrame>(new BoundedChannelOptions(256)
        {SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
    private readonly object gate=new();
    private bool released;
    private int disposed;
    internal readonly TaskCompletionSource Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<bool> Accepted=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<NativeCopyResult> CopyEnded=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Finished {get;private set;}=Task.CompletedTask;
    internal uint WorkerId {get;}

    private DesktopDragAgent(Guid session,NamedPipeClientStream control,NamedPipeClientStream content,uint worker,Action<string> log)
    {
        this.session=session;this.control=control;this.content=content;WorkerId=worker;this.log=log;
        this.worker=Process.GetProcessById((int)worker);_ =this.worker.SafeHandle;
        workerExit=ObserveExit();
    }
    private async Task ObserveExit()
    {try{await worker.WaitForExitAsync().ConfigureAwait(false);}finally{worker.Dispose();}}
    internal Task WaitForExitAsync(CancellationToken ct)=>workerExit.WaitAsync(ct);

    internal static async Task<DesktopDragAgent> StartAsync(FileOffer offer,Func<FileEntry,CancellationToken,Task<Stream>> openFile,
        int x,int y,Action<string> log,CancellationToken ct)
    {
        Guid nonce=Guid.NewGuid(),session=Guid.NewGuid();
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(ct);startup.CancelAfter(TimeSpan.FromSeconds(5));
        string command=FormattableString.Invariant($"{DesktopDragWorker.Argument} {nonce:N} {Environment.ProcessId} {session:N}");
        await DesktopDragCapture.LaunchWorkerAsync(Environment.ProcessPath!,command,startup.Token,matchDesktop:true).ConfigureAwait(false);
        var control=new NamedPipeClientStream(".",DesktopDragWorker.ControlName(nonce),PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
        var content=new NamedPipeClientStream(".",DesktopDragWorker.ContentName(nonce),PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
        DesktopDragAgent? agent=null;
        try
        {
            await Task.WhenAll(control.ConnectAsync(startup.Token),content.ConnectAsync(startup.Token)).ConfigureAwait(false);
            if(!DesktopDragCapture.GetNamedPipeServerProcessId(control.SafePipeHandle,out uint controlProcess)
                ||!DesktopDragCapture.GetNamedPipeServerProcessId(content.SafePipeHandle,out uint contentProcess)||controlProcess!=contentProcess)
                throw new UnauthorizedAccessException("桌面控制与内容通道不属于同一辅助进程。");
            DragSourceAccess.VerifyDesktopWorker(controlProcess,Environment.ProcessPath!);
            agent=new DesktopDragAgent(session,control,content,controlProcess,log);
            agent.Finished=Task.WhenAll(agent.Guard(agent.ReadAsync),agent.Guard(agent.WriteAsync),
                agent.Guard(()=>DesktopFileChannel.ServeAsync(content,session,offer,openFile,agent.stop.Token)));
            _=agent.Finished.ContinueWith(_=>agent.stop.Dispose(),CancellationToken.None,TaskContinuationOptions.None,TaskScheduler.Default);
            agent.Send(new DesktopDragFrame{Event=DesktopDragEvent.Prepare,SessionId=session,Offer=offer,X=x,Y=y});
            await agent.Ready.Task.WaitAsync(startup.Token).ConfigureAwait(false);
            return agent;
        }
        catch
        {
            if(agent!=null)agent.Dispose();else{control.Dispose();content.Dispose();}
            throw;
        }
    }

    internal void Commit()=>Send(Frame(DesktopDragEvent.Commit));
    internal void UpdatePointer(int x,int y)
    {lock(gate){if(!released)Send(Frame(DesktopDragEvent.Move) with {X=x,Y=y});}}
    internal void Release()
    {lock(gate){if(released)return;released=true;Send(Frame(DesktopDragEvent.Release));}}
    internal void Cancel()=>Send(Frame(DesktopDragEvent.Cancel));
    private DesktopDragFrame Frame(DesktopDragEvent kind)=>new(){Event=kind,SessionId=session};
    private void Send(DesktopDragFrame frame)
    {
        if(Volatile.Read(ref disposed)!=0)return;
        if(!outgoing.Writer.TryWrite(frame))Fail(new IOException("桌面拖放控制队列已满，已结束本次悬停。"));
    }
    private async Task WriteAsync()
    {
        await foreach(var frame in outgoing.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            await DesktopDragWire.WriteAsync(control,frame,stop.Token).ConfigureAwait(false);
    }
    private async Task ReadAsync()
    {
        while(true)
        {
            var frame=await DesktopDragWire.ReadAsync(control,session,stop.Token).ConfigureAwait(false);
            switch(frame.Event)
            {
                case DesktopDragEvent.Ready:Ready.TrySetResult();break;
                case DesktopDragEvent.Started:
                    if(!Ready.Task.IsCompletedSuccessfully)throw new InvalidDataException("桌面代理尚未准备完成便报告启动。");
                    Started.TrySetResult();break;
                case DesktopDragEvent.Accepted:
                    if(!Started.Task.IsCompletedSuccessfully)throw new InvalidDataException("桌面代理未建立原生悬停便接受投放。");
                    Accepted.TrySetResult(true);break;
                case DesktopDragEvent.Cancelled:
                    Accepted.TrySetResult(false);Ready.TrySetCanceled();Started.TrySetCanceled();Dispose();return;
                case DesktopDragEvent.CopyEnded:
                    if(!Accepted.Task.IsCompletedSuccessfully||!Accepted.Task.Result)throw new InvalidDataException("桌面代理尚未接受投放便报告复制结束。");
                    CopyEnded.TrySetResult(frame.Result!);Dispose();return;
                case DesktopDragEvent.Failed:throw new IOException(frame.Error??"桌面拖放辅助进程失败。");
                default:throw new InvalidDataException("桌面代理返回了非预期控制事件。");
            }
        }
    }
    private async Task Guard(Func<Task> action)
    {
        try{await action().ConfigureAwait(false);}
        catch(Exception)when(stop.IsCancellationRequested){}
        catch(Exception ex){Fail(ex);}
    }
    private void Fail(Exception ex)
    {
        Ready.TrySetException(ex);Started.TrySetException(ex);Accepted.TrySetException(ex);CopyEnded.TrySetException(ex);
        try{log("桌面拖放代理失败："+ex.Message);}catch{ /* Do not unwind transport tasks. */ }
        Dispose();
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        stop.Cancel();outgoing.Writer.TryComplete();control.Dispose();content.Dispose();
        Ready.TrySetCanceled();Started.TrySetCanceled();Accepted.TrySetCanceled();CopyEnded.TrySetCanceled();
    }
}

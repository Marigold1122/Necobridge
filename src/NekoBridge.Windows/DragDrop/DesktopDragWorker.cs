using System;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace NekoBridge.Windows.DragDrop;

internal static class DesktopDragWorker
{
    internal const string Argument="--desktop-drag-target";
    internal static string ControlName(Guid nonce)=>DesktopDragCapture.PipeName(nonce)+"-target";
    internal static string ContentName(Guid nonce)=>DesktopDragCapture.PipeName(nonce)+"-target-files";

    internal static int Run(string[] args)
    {
        if(args.Length!=4||!Guid.TryParseExact(args[1],"N",out var nonce)||nonce==Guid.Empty
            ||!uint.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out uint parent)||parent==0
            ||!Guid.TryParseExact(args[3],"N",out var session)||session==Guid.Empty)return 2;
        try{RunAsync(nonce,parent,session).GetAwaiter().GetResult();return 0;}
        catch(Exception ex){DragDiagnostics.Failure("desktop-target-worker",ex,session);return 1;}
    }

    private static async Task RunAsync(Guid nonce,uint parent,Guid session)
    {
        DragSourceAccess.VerifyDesktopContext();
        DragSourceAccess.VerifyParent(parent,Environment.ProcessPath!);
        using var control=DesktopDragCapture.CreateServer(ControlName(nonce));
        using var content=DesktopDragCapture.CreateServer(ContentName(nonce));
        using(var connect=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await Task.WhenAll(control.WaitForConnectionAsync(connect.Token),content.WaitForConnectionAsync(connect.Token)).ConfigureAwait(false);
        VerifyClient(control,parent);VerifyClient(content,parent);
        DesktopDragFrame preparation;
        using(var prepare=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            preparation=await DesktopDragWire.ReadAsync(control,session,prepare.Token).ConfigureAwait(false);
        if(preparation.Event!=DesktopDragEvent.Prepare)throw new InvalidDataException("桌面代理必须先接收文件清单。");
        using var stop=new CancellationTokenSource();
        using var files=new DesktopFileChannel(content,session);
        using var bridge=new NativeDragBridge(_=>DragDiagnostics.Stage(session,"desktop-target-native-event"));
        using var writer=new SemaphoreSlim(1,1);
        var prepared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copied=new TaskCompletionSource<NativeCopyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> operation=bridge.BeginPreparedDragAsync(preparation.Offer!,files.OpenAsync,prepared,commit.Task,started,stop.Token,result=>copied.TrySetResult(result));
        bridge.UpdatePointer(preparation.X,preparation.Y);
        Task startup=ReportStartup();
        Task report=ReportResult();
        Task input=ReadInput();
        try{await report.WaitAsync(stop.Token).ConfigureAwait(false);}
        finally
        {
            stop.Cancel();bridge.Dispose();control.Dispose();files.Dispose();
            try{await input.ConfigureAwait(false);}catch(Exception ex)when(ex is OperationCanceledException or IOException or ObjectDisposedException){}
            try{await startup.ConfigureAwait(false);}catch(OperationCanceledException){}
            // Observe failed native/transport tasks before this process exits.
            if(report.IsFaulted)_=report.Exception;
        }

        async Task Send(DesktopDragFrame frame)
        {
            await writer.WaitAsync(stop.Token).ConfigureAwait(false);
            try{await DesktopDragWire.WriteAsync(control,frame,stop.Token).ConfigureAwait(false);}
            finally{writer.Release();}
        }
        DesktopDragFrame Frame(DesktopDragEvent kind)=>new(){Event=kind,SessionId=session};
        async Task ReportStartup()
        {
            await prepared.Task.ConfigureAwait(false);await Send(Frame(DesktopDragEvent.Ready)).ConfigureAwait(false);
            await started.Task.ConfigureAwait(false);await Send(Frame(DesktopDragEvent.Started)).ConfigureAwait(false);
        }
        async Task ReportResult()
        {
            try
            {
                bool accepted=await operation.ConfigureAwait(false);
                try{await startup.ConfigureAwait(false);}catch(OperationCanceledException)when(!accepted){}
                await Send(Frame(accepted?DesktopDragEvent.Accepted:DesktopDragEvent.Cancelled)).ConfigureAwait(false);
                if(accepted)
                {
                    var result=await copied.Task.WaitAsync(stop.Token).ConfigureAwait(false);
                    await Send(Frame(DesktopDragEvent.CopyEnded) with {Result=result}).ConfigureAwait(false);
                }
            }
            catch(OperationCanceledException)when(!stop.IsCancellationRequested)
            {await Send(Frame(DesktopDragEvent.Cancelled)).ConfigureAwait(false);}
            catch(Exception ex)when(!stop.IsCancellationRequested)
            {
                DragDiagnostics.Failure("desktop-target-operation",ex,session);
                await Send(Frame(DesktopDragEvent.Failed) with {Error="桌面原生拖放或内容提取失败。"}).ConfigureAwait(false);
            }
        }
        async Task ReadInput()
        {
            try
            {
                while(true)
                {
                    var frame=await DesktopDragWire.ReadAsync(control,session,stop.Token).ConfigureAwait(false);
                    switch(frame.Event)
                    {
                        case DesktopDragEvent.Commit:commit.TrySetResult();break;
                        case DesktopDragEvent.Move:bridge.UpdatePointer(frame.X,frame.Y);break;
                        case DesktopDragEvent.Release:bridge.UpdateRemoteButton(false);commit.TrySetResult();break;
                        case DesktopDragEvent.Cancel:bridge.CancelRemoteDrag();break;
                        default:throw new InvalidDataException("桌面控制通道收到非预期事件。");
                    }
                }
            }
            catch
            {
                stop.Cancel();bridge.Dispose();throw;
            }
        }
    }

    private static void VerifyClient(NamedPipeServerStream pipe,uint parent)
    {
        if(!DesktopDragCapture.GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint client)||client!=parent)
            throw new UnauthorizedAccessException("桌面拖放管道的客户端进程不匹配。");
        DragSourceAccess.VerifyParent(client,Environment.ProcessPath!);
    }
}

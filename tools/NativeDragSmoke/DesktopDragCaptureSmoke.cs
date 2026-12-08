using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Windows.DragDrop;

internal static class DesktopDragCaptureSmoke
{
    internal static async Task Check()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct=deadline.Token;
        await DesktopDragWireSmoke.Check(ct);
        await DesktopFileChannelSmoke.Check(ct);
        await CheckPreparedPipe(ct);
        DragSourceAccess.VerifyParent((uint)Environment.ProcessId,Environment.ProcessPath!);
        try
        {
            DragSourceAccess.VerifyParent((uint)Environment.ProcessId,Environment.ProcessPath+".wrong");
            throw new IOException("Desktop agent accepted a different executable identity");
        }
        catch(UnauthorizedAccessException){}
        if(!DragSourceAccess.RequiresDesktopWorker())DragSourceAccess.VerifyDesktopContext();
        Console.WriteLine("PASS desktop agent process identity binds executable, account/session and actual shell integrity");
        using var wire=new MemoryStream();
        string file=Path.Combine(Path.GetTempPath(),"拖放 test.txt");
        await DesktopDragCapture.WriteResultAsync(wire,new[]{file},0,ct);
        wire.Position=0;
        var files=await DesktopDragCapture.ReadResultAsync(wire,ct);
        if(files.Count!=1||files[0]!=file)throw new IOException("File list round trip failed");
        wire.SetLength(0);wire.Position=0;
        await DesktopDragCapture.WriteResultAsync(wire,new[]{"relative.txt"},0,ct);
        wire.Position=0;
        await MustReject(wire,ct);
        byte[] header=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(header,int.MaxValue);
        await MustReject(new MemoryStream(header),ct);
        BinaryPrimitives.WriteInt32LittleEndian(header,-1);
        try{await DesktopDragCapture.ReadResultAsync(new MemoryStream(header),ct);throw new Exception("Missing file data was not classified as observation ending");}
        catch(NoFileDragException){}
        BinaryPrimitives.WriteInt32LittleEndian(header,10);
        await MustReject(new MemoryStream(header),ct);
        Console.WriteLine("PASS desktop drag protocol, bounded and validated");

        var nonce=Guid.NewGuid();
        // Coordinates are intentionally outside every desktop. The real worker
        // performs token/PID/pipe checks but must not open a window or move input.
        var args=FormattableString.Invariant($"{DesktopDragCapture.Argument} {nonce:N} {Environment.ProcessId} {int.MaxValue} {int.MaxValue}");
        if(DragSourceAccess.Elevated)
        {
            bool requiresWorker=DragSourceAccess.RequiresDesktopWorker();
            int parent=DragSourceAccess.CurrentIntegrityLevel();
            int scoped=0;
            DragSourceAccess.WithDesktopFileAccess(()=>scoped=DragSourceAccess.CurrentIntegrityLevel());
            if(scoped!=(requiresWorker?0x2000:parent)||DragSourceAccess.CurrentIntegrityLevel()!=parent)
                throw new UnauthorizedAccessException("Source file scope did not match the desktop or restore the parent token");
            if(!requiresWorker)
            {
                Console.WriteLine("PASS same-integrity desktop file scope; no worker needed");
                return;
            }
            using var pipe=await DesktopDragCapture.ConnectDesktopWorkerAsync(nonce,args,ct);
            await MustReject(pipe,ct,"拖放已取消或光标已离开桌面。");
            Console.WriteLine("PASS elevated parent validated a medium worker; file access switches to medium and back");
        }
        else
        {
            using var worker=Process.Start(new ProcessStartInfo(Environment.ProcessPath!,args){UseShellExecute=false,CreateNoWindow=true})!;
            using var pipe=new NamedPipeClientStream(".",$"NekoBridge-DesktopDrag-{nonce:N}",PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
            await pipe.ConnectAsync(ct);
            await MustReject(pipe,ct,"拖放已取消或光标已离开桌面。");
            await worker.WaitForExitAsync(ct);
            if(worker.ExitCode!=1)throw new IOException("Worker did not reject invalid pointer normally");
            Console.WriteLine("PASS ordinary worker handshake (no input injected)");
        }
    }

    private static async Task CheckPreparedPipe(CancellationToken ct)
    {
        string name="NekoBridge-PreparedSmoke-"+Guid.NewGuid().ToString("N");
        using var server=DesktopDragCapture.CreateServer(name);
        using var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        var connecting=server.WaitForConnectionAsync(ct);await client.ConnectAsync(ct);await connecting;
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var prepared=new DesktopDragCapture.PreparedCapture(client,lifetime.Token);
        byte[] position=new byte[8];var waiting=server.ReadExactlyAsync(position,ct).AsTask();
        if(waiting.IsCompleted)throw new IOException("Idle capture did not wait for a position");
        string file=Path.Combine(Path.GetTempPath(),"prepared-smoke.txt");
        var captured=prepared.CaptureAsync(42,-17,ct);await waiting;
        if(BinaryPrimitives.ReadInt32LittleEndian(position)!=42||BinaryPrimitives.ReadInt32LittleEndian(position.AsSpan(4))!=-17)
            throw new IOException("Prepared capture coordinates were corrupted");
        await DesktopDragCapture.WriteResultAsync(server,new[]{file},0,ct);
        var result=await captured;if(result.Count!=1||result[0]!=file)throw new IOException("Prepared capture lost paths");
        lifetime.Cancel();
        if(await server.ReadAsync(new byte[1],ct)!=0)throw new IOException("Prepared capture did not close on lifetime cancellation");
        Console.WriteLine("PASS prepared capture waits without windows/input, preserves coordinates/results and closes its pipe on cancellation");
    }

    private static async Task MustReject(Stream wire,CancellationToken ct,string? message=null)
    {
        using(wire)
        {
            try { await DesktopDragCapture.ReadResultAsync(wire,ct); }
            catch(IOException ex) when(message==null||ex.Message==message) { return; }
        }
        throw new IOException("Invalid worker response was accepted");
    }
}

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
        BinaryPrimitives.WriteInt32LittleEndian(header,10);
        await MustReject(new MemoryStream(header),ct);
        Console.WriteLine("PASS desktop drag protocol, bounded and validated");

        var nonce=Guid.NewGuid();
        // Coordinates are intentionally outside every desktop. The real worker
        // performs token/PID/pipe checks but must not open a window or move input.
        var args=FormattableString.Invariant($"{DesktopDragCapture.Argument} {nonce:N} {Environment.ProcessId} {int.MaxValue} {int.MaxValue}");
        using var worker=DragSourceAccess.Elevated
            ? OpenElevatedWorker(args)
            : Process.Start(new ProcessStartInfo(Environment.ProcessPath!,args){UseShellExecute=false,CreateNoWindow=true})!;
        using var pipe=new NamedPipeClientStream(".",$"NekoBridge-DesktopDrag-{nonce:N}",PipeDirection.In,PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
        await pipe.ConnectAsync(ct);
        await MustReject(pipe,ct,"拖放已取消或光标已离开桌面。");
        await worker.WaitForExitAsync(ct);
        if(worker.ExitCode!=1)throw new IOException("Worker did not reject invalid pointer normally");
        Console.WriteLine(DragSourceAccess.Elevated?"PASS elevated parent launched and contacted ordinary worker":"PASS ordinary worker handshake (no input injected)");
    }

    private static Process OpenElevatedWorker(string args)
    {
        using var handle=DragSourceAccess.Launch(Environment.ProcessPath!,args,out uint pid);
        return Process.GetProcessById((int)pid);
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

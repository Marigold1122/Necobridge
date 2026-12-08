using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using NekoBridge.Windows.Input;

namespace NekoBridge.Windows.DragDrop;

internal static class DesktopDragCapture
{
    internal const string Argument = "--desktop-drag-capture";
    private const int MaxPayload = 2 * 1024 * 1024;
    private const int TimeoutStatus = -1, NoPointerStatus = -2, FailedStatus = -3;
    internal static string PipeName(Guid nonce) => $"NekoBridge-DesktopDrag-{nonce:N}";
    internal static NamedPipeServerStream CreateServer(string name)
    {
        using var identity=WindowsIdentity.GetCurrent();
        var sid=identity.User??throw new UnauthorizedAccessException();
        var security=new PipeSecurity();security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.FullControl,AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous,65536,65536,security);
    }

    internal static async Task<IReadOnlyList<string>> CaptureAsync(int x, int y, CancellationToken ct)
    {
        if (!DragSourceAccess.Elevated) throw new InvalidOperationException("普通权限拖放无需辅助进程。");
        ct.ThrowIfCancellationRequested();
        var nonce = Guid.NewGuid();
        string command = FormattableString.Invariant($"{Argument} {nonce:N} {Environment.ProcessId} {x} {y}");
        using var pipe = await ConnectDesktopWorkerAsync(nonce, command, ct).ConfigureAwait(false);
        return await ReadResultAsync(pipe, ct).ConfigureAwait(false);
    }

    internal static async Task<NamedPipeClientStream> ConnectDesktopWorkerAsync(Guid nonce, string command, CancellationToken ct)
    {
        string executable = Environment.ProcessPath!;
        await LaunchWorkerAsync(executable,command,ct).ConfigureAwait(false);
        var pipe = new NamedPipeClientStream(".", PipeName(nonce), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            await pipe.ConnectAsync(ct).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server))
                throw new IOException("无法取得拖放辅助进程标识。");
            DragSourceAccess.VerifyWorker(server, executable);
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }
    internal static async Task LaunchWorkerAsync(string executable,string command,CancellationToken ct,bool matchDesktop=false)
    {
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if(matchDesktop&&!DragSourceAccess.RequiresDesktopWorker())
                {
                    using var process=Process.Start(new ProcessStartInfo(executable,command)
                        {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden})
                        ??throw new IOException("Windows 未启动桌面拖放代理。");
                }
                else DragSourceAccess.Launch(executable,command);
                launched.TrySetResult();
            }
            catch (Exception ex) { launched.TrySetException(ex); }
        }) { IsBackground = true, Name = "NekoBridge Explorer launcher" };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        await launched.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    internal static int RunWorker(string[] args)
    {
        if (args.Length != 5 || !Guid.TryParseExact(args[1], "N", out var nonce) || nonce == Guid.Empty
            || !uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint parent) || parent == 0
            || !int.TryParse(args[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x)
            || !int.TryParse(args[4], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int y)
            || DragSourceAccess.Elevated) return 2;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var pipe = CreateServer(PipeName(nonce));
            pipe.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint client) || client != parent) return 2;
            var bounds = SystemInformation.VirtualScreen;
            if (!bounds.Contains(x, y) || !NativeDragBridge.SystemLeftDown)
            {
                WriteResultAsync(pipe, null, NoPointerStatus, deadline.Token).GetAwaiter().GetResult();
                return 1;
            }
            IReadOnlyList<string>? files = null;
            int status = TimeoutStatus;
            int hr = OleNative.OleInitialize(0);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                // Both the native window and message pump live on this STA.
                // Close the drop target before reporting success to the parent.
                using var capture = new SourceDropCapture();
                using var pump = new ApplicationContext();
                using var timer = new System.Windows.Forms.Timer { Interval = 15 };
                using var captureTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(2800));
                // The parent sends no bytes. EOF (or a broken pipe) ends the
                // capture instead of leaving a window over the desktop.
                var disconnect = WaitForDisconnectAsync(pipe, captureTimeout.Token);
                timer.Tick += (_, _) =>
                {
                    if (capture.Files.IsCompleted || captureTimeout.IsCancellationRequested || deadline.IsCancellationRequested || disconnect.IsCompleted
                        || !NativeDragBridge.SystemLeftDown) pump.ExitThread();
                };
                capture.ShowAt(x, y);
                timer.Start();
                Application.Run(pump);
                timer.Stop();
                if (capture.Files.IsCompletedSuccessfully) files = capture.Files.Result;
                else if (capture.Files.IsFaulted) status = FailedStatus;
                else if (!NativeDragBridge.SystemLeftDown) status = NoPointerStatus;
            }
            catch (Exception ex) { DragDiagnostics.Failure("desktop-drag-window", ex); status = FailedStatus; }
            finally { OleNative.OleUninitialize(); }
            WriteResultAsync(pipe, files, status, deadline.Token).GetAwaiter().GetResult();
            return files == null ? 1 : 0;
        }
        catch (Exception ex)
        {
            DragDiagnostics.Failure("desktop-drag-worker", ex);
            return 2;
        }
    }

    private static async Task WaitForDisconnectAsync(Stream pipe, CancellationToken ct)
    {
        try { await pipe.ReadAsync(new byte[1], ct).ConfigureAwait(false); }
        catch (IOException) { }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal static async Task<IReadOnlyList<string>> ReadResultAsync(Stream pipe, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length == TimeoutStatus) throw new NoFileDragException(new OperationCanceledException());
        if (length == NoPointerStatus) throw new IOException("拖放已取消或光标已离开桌面。");
        if (length == FailedStatus) throw new IOException("普通权限拖放窗口无法读取文件列表。");
        if (length is <= 0 or > MaxPayload) throw new IOException("拖放辅助进程返回了无效的文件清单。");
        byte[] payload = new byte[length];
        await pipe.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        string[]? files;
        try { files = JsonSerializer.Deserialize<string[]>(payload); }
        catch (JsonException ex) { throw new IOException("拖放辅助进程返回了无效的文件清单。", ex); }
        if (files == null || files.Length is < 1 or > 10000 || Array.Exists(files, static path => !Path.IsPathFullyQualified(path)))
            throw new IOException("拖放辅助进程返回了无效的文件路径。");
        return files;
    }

    internal static async Task WriteResultAsync(Stream pipe, IReadOnlyList<string>? files, int status, CancellationToken ct)
    {
        byte[]? payload = files == null ? null : JsonSerializer.SerializeToUtf8Bytes(files);
        if (payload is { Length: > MaxPayload }) { payload = null; status = FailedStatus; }
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload?.Length ?? status);
        await pipe.WriteAsync(header, ct).ConfigureAwait(false);
        if (payload != null) await pipe.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}

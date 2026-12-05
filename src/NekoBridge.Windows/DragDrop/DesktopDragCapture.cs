using System;
using System.Buffers.Binary;
using System.Collections.Generic;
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
    private static string PipeName(Guid nonce) => $"NekoBridge-DesktopDrag-{nonce:N}";

    internal static async Task<IReadOnlyList<string>> CaptureAsync(int x, int y, CancellationToken ct)
    {
        if (!DragSourceAccess.Elevated) throw new InvalidOperationException("普通权限拖放无需辅助进程。");
        ct.ThrowIfCancellationRequested();
        var nonce = Guid.NewGuid();
        string command = FormattableString.Invariant($"{Argument} {nonce:N} {Environment.ProcessId} {x} {y}");
        using var child = DragSourceAccess.Launch(Environment.ProcessPath!, command, out uint pid);
        try
        {
            // The ordinary process owns the pipe. It must never receive an
            // impersonation-capable administrator handle through this connection.
            using var pipe = new NamedPipeClientStream(".", PipeName(nonce), PipeDirection.In,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            await pipe.ConnectAsync(ct).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server != pid)
                throw new IOException("拖放辅助进程连接校验失败。");
            return await ReadResultAsync(pipe, ct).ConfigureAwait(false);
        }
        finally
        {
            // This handle is from CreateProcessWithTokenW; never look up/kill a
            // reused PID. A stuck OLE widget cannot outlive the drag attempt.
            if (WaitForSingleObject(child, 0) == 0x102) TerminateProcess(child, 0);
        }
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
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User ?? throw new UnauthorizedAccessException();
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
            using var pipe = NamedPipeServerStreamAcl.Create(PipeName(nonce), PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 4096, 4096, security);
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
                timer.Tick += (_, _) =>
                {
                    if (capture.Files.IsCompleted || captureTimeout.IsCancellationRequested || deadline.IsCancellationRequested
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

    internal static async Task<IReadOnlyList<string>> ReadResultAsync(Stream pipe, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length == TimeoutStatus) throw new IOException("普通权限拖放窗口未捕获到文件，请重试。");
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
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
}

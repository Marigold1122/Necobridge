using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NekoBridge.Windows.DragDrop;

internal static class DragSourceAccess
{
    private const int TokenElevation = 20, TokenSessionId = 12, TokenIntegrityLevel = 25;
    internal static readonly bool Elevated = ReadElevation();

    private static bool ReadElevation()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return TokenValue(identity.AccessToken, TokenElevation) != 0;
    }

    internal static void WithDesktopFileAccess(Action action)
    {
        if (!Elevated) { action(); return; }
        using var desktop = OpenDesktopToken();
        // TOKEN_QUERY | TOKEN_IMPERSONATE; use a SecurityImpersonation token
        // for access checks, not the shell process's primary token directly.
        if (!DuplicateTokenEx(desktop, 0x0C, 0, 2, 2, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法使用普通权限读取拖放文件。");
        using (token) WindowsIdentity.RunImpersonated(token, action);
    }

    private static SafeAccessTokenHandle OpenDesktopToken()
    {
        using var current = WindowsIdentity.GetCurrent();
        // Use the existing desktop shell's primary token. TokenLinkedToken may
        // only have identification rights, and an over-the-shoulder elevation
        // may be running under a different account than the desktop shell.
        if (GetWindowThreadProcessId(GetShellWindow(), out uint pid) == 0)
            throw new InvalidOperationException("找不到当前 Windows 桌面外壳。");
        using var shell = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (shell.IsInvalid || !OpenProcessToken(shell, 0x0A, out var token)) // TOKEN_DUPLICATE | TOKEN_QUERY
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取普通权限桌面令牌。");
        try
        {
            using var user = new WindowsIdentity(token.DangerousGetHandle());
            if (user.User == null || current.User == null || !user.User.Equals(current.User) || TokenValue(token, TokenElevation) != 0
                || TokenValue(token, TokenSessionId) != TokenValue(current.AccessToken, TokenSessionId)
                || ReadIntegrityLevel(token) != 0x2000)
                throw new UnauthorizedAccessException("拖放要求同一登录账户的普通权限桌面。");
            return token;
        }
        catch { token.Dispose(); throw; }
    }

    private static int ReadIntegrityLevel(SafeAccessTokenHandle token)
    {
        GetTokenBuffer(token, TokenIntegrityLevel, 0, 0, out int size);
        if (size is < 16 or > 4096) throw new InvalidOperationException("桌面令牌完整性级别无效。");
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenBuffer(token, TokenIntegrityLevel, buffer, size, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            nint sid = Marshal.ReadIntPtr(buffer);
            int count = Marshal.ReadByte(sid, 1); // SID SubAuthorityCount
            if (count != 1) throw new InvalidOperationException("桌面令牌完整性级别无效。");
            return Marshal.ReadInt32(sid, 8);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static SafeProcessHandle Launch(string executable, string arguments, out uint pid)
    {
        using var desktop = OpenDesktopToken();
        // TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY.
        if (!DuplicateTokenEx(desktop, 0x0B, 0, 2, 1, out var primary))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法准备普通权限拖放进程。");
        using (primary)
        {
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
            if (!CreateProcessWithTokenW(primary, 0, executable, new StringBuilder($"\"{executable}\" {arguments}"),
                0, 0, System.IO.Path.GetDirectoryName(executable), ref startup, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法启动普通权限拖放进程。");
            CloseHandle(info.Thread);
            pid = info.Pid;
            return new SafeProcessHandle(info.Process, ownsHandle: true);
        }
    }

    private static int TokenValue(SafeAccessTokenHandle token, int field)
    {
        if (!GetTokenValue(token, field, out int value, sizeof(int), out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return value;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, StdIn, StdOut, StdErr;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public nint Process, Thread; public uint Pid, Tid; }
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenBuffer(SafeAccessTokenHandle token, int kind, nint value, int size, out int returned);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenValue(SafeAccessTokenHandle token, int kind, out int value, int size, out int returned);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, nint attrs, int level, int type, out SafeAccessTokenHandle result);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logon, string app, StringBuilder command, uint flags, nint env, string? cwd, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
}

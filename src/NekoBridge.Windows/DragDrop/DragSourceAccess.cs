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

    internal static bool RequiresDesktopWorker()
    {
        if (!Elevated) return false;
        using var desktop = OpenDesktopToken(out bool requiresWorker);
        return requiresWorker;
    }

    private static bool ReadElevation()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return TokenValue(identity.AccessToken, TokenElevation) != 0;
    }

    internal static void WithDesktopFileAccess(Action action)
    {
        if (!Elevated) { action(); return; }
        using var desktop = OpenDesktopToken(out _);
        // TOKEN_QUERY | TOKEN_IMPERSONATE; use a SecurityImpersonation token
        // for access checks, not the shell process's primary token directly.
        if (!DuplicateTokenEx(desktop, 0x0C, 0, 2, 2, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法使用普通权限读取拖放文件。");
        using (token) WindowsIdentity.RunImpersonated(token, action);
    }

    private static SafeAccessTokenHandle OpenDesktopToken(out bool requiresWorker)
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
            if (user.User == null || current.User == null || !user.User.Equals(current.User)
                || TokenValue(token, TokenSessionId) != TokenValue(current.AccessToken, TokenSessionId))
                throw new UnauthorizedAccessException("拖放要求使用同一账户和登录会话的桌面。");
            bool desktopElevated = TokenValue(token, TokenElevation) != 0;
            int integrity = ReadIntegrityLevel(token);
            requiresWorker = !desktopElevated && integrity == 0x2000;
            if (!requiresWorker && (!desktopElevated || integrity != ReadIntegrityLevel(current.AccessToken)))
                throw new UnauthorizedAccessException("拖放无法使用当前桌面的权限级别。");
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
    internal static (int Integrity,bool Elevated) DesktopPermission()
    {
        using var token=OpenDesktopToken(out _);
        return(ReadIntegrityLevel(token),TokenValue(token,TokenElevation)!=0);
    }

    internal static void Launch(string executable, string arguments)
    {
        // Validate the Explorer token, but let Explorer launch the worker in
        // its own context. CreateProcessWithTokenW can be denied even when the
        // caller can inspect the desktop token.
        using var desktopToken = OpenDesktopToken(out bool requiresWorker);
        if (!requiresWorker) throw new UnauthorizedAccessException("拖放辅助进程要求普通权限桌面。");
        object? windows = null, desktop = null, view = null, shell = null;
        try
        {
            var shellWindows = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), throwOnError: true)!;
            windows = Activator.CreateInstance(shellWindows)!;
            object location = 0, root = Type.Missing;
            int hwnd = 0;
            desktop = ((dynamic)windows).FindWindowSW(ref location, ref root, 8, out hwnd, 1); // SWC_DESKTOP | SWFO_NEEDDISPATCH
            if (desktop == null || GetWindowThreadProcessId(new IntPtr(hwnd), out uint desktopPid) == 0
                || GetWindowThreadProcessId(GetShellWindow(), out uint shellPid) == 0 || desktopPid != shellPid)
                throw new InvalidOperationException("无法确认资源管理器桌面身份。");
            view = ((dynamic)desktop).Document;
            shell = ((dynamic)view).Application;
            ((dynamic)shell).ShellExecute(executable, arguments, System.IO.Path.GetDirectoryName(executable), "open", 0);
        }
        finally
        {
            // These automation objects are local to this operation; release one
            // COM reference each even if multiple properties shared an RCW.
            Release(shell); Release(view); Release(desktop); Release(windows);
        }
        static void Release(object? value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
    }

    internal static void VerifyWorker(uint pid, string executable)
        =>VerifyProcess(pid,executable,0x2000,0);

    internal static void VerifyDesktopWorker(uint pid,string executable)
    {
        using var desktop=OpenDesktopToken(out _);
        VerifyProcess(pid,executable,ReadIntegrityLevel(desktop),TokenValue(desktop,TokenElevation));
    }
    internal static void VerifyDesktopContext()
        =>VerifyDesktopWorker((uint)Environment.ProcessId,Environment.ProcessPath!);
    internal static void VerifyParent(uint pid,string executable)
        =>VerifyProcess(pid,executable,null,null);

    private static void VerifyProcess(uint pid,string executable,int? expectedIntegrity,int? expectedElevation)
    {
        using var process = OpenProcess(0x1000, false, pid);
        var image = new StringBuilder(32768);
        int length = image.Capacity;
        if (process.IsInvalid || !QueryFullProcessImageName(process, 0, image, ref length)
            || !string.Equals(image.ToString(), executable, StringComparison.OrdinalIgnoreCase)
            || !OpenProcessToken(process, 0x08, out var token))
            throw new UnauthorizedAccessException("无法验证拖放辅助进程身份。");
        using (token)
        using (var worker = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
        {
            if (worker.User == null || current.User == null || !worker.User.Equals(current.User)
                || TokenValue(token, TokenSessionId) != TokenValue(current.AccessToken, TokenSessionId)
                || expectedElevation is {} elevation&&TokenValue(token,TokenElevation)!=elevation
                || expectedIntegrity is {} integrity&&ReadIntegrityLevel(token)!=integrity)
                throw new UnauthorizedAccessException("拖放进程的账户、登录会话或权限与预期不匹配。");
        }
    }

    internal static int CurrentIntegrityLevel()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return ReadIntegrityLevel(identity.AccessToken);
    }

    private static int TokenValue(SafeAccessTokenHandle token, int field)
    {
        if (!GetTokenValue(token, field, out int value, sizeof(int), out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return value;
    }

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenBuffer(SafeAccessTokenHandle token, int kind, nint value, int size, out int returned);
    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenValue(SafeAccessTokenHandle token, int kind, out int value, int size, out int returned);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, nint attrs, int level, int type, out SafeAccessTokenHandle result);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process,int flags,StringBuilder path,ref int length);
}

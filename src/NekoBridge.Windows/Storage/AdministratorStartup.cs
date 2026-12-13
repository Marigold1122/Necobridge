using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace NekoBridge.Storage;

// One interactive logon task per account. The elevated helper never accepts a
// command, a destination path or an account to run as from the caller.
internal sealed class AdministratorStartup
{
    internal const string ConfigureArgument = "--configure-admin-startup";
    internal const string LoginArgument = "--scheduled-login";
    private const string Source = "NekoBridge.Login";
    private const int InteractiveToken = 3, Highest = 1, LogonTrigger = 9, ExecAction = 0;
    private const int Create = 2, Update = 4, DontAddPrincipalAce = 16;
    private readonly string sid;
    private readonly string executable;
    private readonly string name;
    internal bool Elevated { get; }

    internal AdministratorStartup()
    {
        using var identity = WindowsIdentity.GetCurrent();
        sid = identity.User?.Value ?? throw new InvalidOperationException("无法读取当前 Windows 账户。");
        Elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定启动路径。");
#if STARTUP_SMOKE
        name = $"NekoBridge StartupSmoke {Environment.ProcessId}";
#else
        name = $"NekoBridge Login {sid}";
#endif
    }

    private static dynamic Connect()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service;
    }

    private dynamic? Find(dynamic folder)
    {
        try
        {
            dynamic task = folder.GetTask(name);
            if (task.Definition.RegistrationInfo.Source != Source)
                throw new InvalidOperationException("已有其他同名计划任务，无法配置 NekoBridge 自启。");
            return task;
        }
        catch (FileNotFoundException) { return null; }
    }

    private bool Matches(dynamic task, string path)
    {
        dynamic definition = task.Definition;
        return task.Enabled && definition.Principal.RunLevel == Highest
            && definition.Principal.LogonType == InteractiveToken && SameUser(definition.Principal.UserId)
            && definition.Triggers.Count == 1 && definition.Triggers[1].Type == LogonTrigger
            && definition.Triggers[1].Enabled && SameUser(definition.Triggers[1].UserId)
            && definition.Actions.Count == 1 && definition.Actions[1].Type == ExecAction
            && string.Equals((string)definition.Actions[1].Path, path, StringComparison.OrdinalIgnoreCase)
            && definition.Actions[1].Arguments == LoginArgument
            && string.Equals((string)definition.Actions[1].WorkingDirectory, Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase);
    }

    private bool SameUser(string account)
    {
        if (string.IsNullOrEmpty(account)) return false;
        if (account.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) return account == sid;
        return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value == sid;
    }

    internal bool Registered(string path)
    {
        dynamic? task = Find(Connect().GetFolder(@"\"));
        return task != null && Matches(task, path);
    }

    internal void StartAfterMigration()
    {
        dynamic? task = Find(Connect().GetFolder(@"\"));
        if (task is null || !(bool)Matches(task, executable)) throw new IOException("无法找到已配置的管理员登录任务。");
        if (task.Run(null) is null) throw new IOException("Windows 未启动登录任务。");
    }

    internal void Remove(string? onlyForPath = null)
    {
        dynamic folder = Connect().GetFolder(@"\");
        dynamic? task = Find(folder);
        if (task == null) return;
        if (onlyForPath != null && !string.Equals((string)task.Definition.Actions[1].Path, onlyForPath, StringComparison.OrdinalIgnoreCase)) return;
        folder.DeleteTask(name, 0);
    }

    internal void EnsureRegistered()
    {
        if (Registered(executable)) return;
        if (Elevated) Register();
        else
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
            start.ArgumentList.Add(ConfigureArgument);
            start.ArgumentList.Add(sid);
            using var helper = Process.Start(start) ?? throw new IOException("无法启动管理员自启配置程序。");
            if (!helper.WaitForExit(30000)) throw new TimeoutException("等待 Windows 配置登录任务超时。");
            if (helper.ExitCode == 2) throw new UnauthorizedAccessException("请使用当前登录的 Windows 管理员账户授权。");
            if (helper.ExitCode != 0) throw new IOException("Windows 无法创建管理员登录任务，请检查本地错误日志。");
        }
        if (!Registered(executable)) throw new IOException("无法确认管理员登录任务已生效。");
    }

    internal int Configure(string[] args)
    {
        if (!Elevated || args is not [ConfigureArgument, var requestedSid] || requestedSid != sid) return 2;
        Register();
        return 0;
    }

    private void Register()
    {
        DataLocation.Normalize(executable);
        DataLocation.EnsureNoLinks(executable);
        if (executable.Contains('%') || new DriveInfo(Path.GetPathRoot(executable)!).DriveType != DriveType.Fixed)
            throw new IOException("管理员自启需要本地固定磁盘上的程序路径，路径中不能含有 %。");
        dynamic service = Connect();
        dynamic folder = service.GetFolder(@"\");
        bool exists = Find(folder) != null;
        dynamic definition = service.NewTask(0);
        definition.RegistrationInfo.Source = Source;
        definition.RegistrationInfo.Author = "NekoBridge";
        definition.RegistrationInfo.Description = "登录 Windows 后以管理员身份启动 NekoBridge。可在应用设置中关闭。";
        definition.Principal.UserId = sid;
        definition.Principal.LogonType = InteractiveToken;
        definition.Principal.RunLevel = Highest;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        definition.Settings.Priority = 5;
        definition.Settings.AllowDemandStart = true;
        definition.Triggers.Create(LogonTrigger).UserId = sid;
        dynamic action = definition.Actions.Create(ExecAction);
        action.Path = executable;
        action.Arguments = LoginArgument;
        action.WorkingDirectory = Path.GetDirectoryName(executable);
        // The same account can inspect, run and revoke its task without another
        // prompt. Only an administrator can change the action or trigger.
        string security = $"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFXSD;;;{sid})";
        int flags = (exists ? Update : Create) | DontAddPrincipalAce;
        folder.RegisterTaskDefinition(name, definition, flags, sid, null, InteractiveToken, security);
    }
}

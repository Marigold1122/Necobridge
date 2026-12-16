using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using NekoBridge.Storage;

namespace NekoBridge.Windows;

public partial class App : Application
{
    [STAThread]
    public static void Main(string[] args)
    {
        if(args.Length>0&&args[0]==DragDrop.DesktopDragWorker.Argument)
        {Environment.ExitCode=DragDrop.DesktopDragWorker.Run(args);return;}
        if(args.Length>0&&args[0]==DragDrop.DesktopDragCapture.Argument)
        {
            Environment.ExitCode=DragDrop.DesktopDragCapture.RunWorker(args);
            return;
        }
        if (args is [AdministratorStartup.ConfigureArgument, ..])
        {
            try { Environment.ExitCode = new AdministratorStartup().Configure(args); }
            catch (Exception ex) { LogFailure(ex); Environment.ExitCode = 1; }
            return;
        }
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false)
            .OnBeforeUninstallFastCallback(_ => RemoveStartup()).Run();
        if(args is ["--input-reports"])
        {
            try
            {
                string folder=Input.InputDiagnostics.DirectoryPath;
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo(folder){UseShellExecute=true});
            }
            catch(Exception ex){LogFailure(ex);Environment.ExitCode=1;}
            return;
        }
        bool scheduled = args is [AdministratorStartup.LoginArgument];
        bool startup = scheduled || DataLocation.IsStartupInvocation(args);
        bool background = startup || args is ["--background", ..];
        string? warning = null;
        if (startup && !PrepareStartup(scheduled, out warning)) return;
        var app = new App { _background = background, _loginStartup = startup, _scheduled = scheduled, _startupWarning = warning };
        app.InitializeComponent();
        app.Run();
    }
    private bool _background,_loginStartup,_scheduled;
    private string? _startupWarning;

    private static void RemoveStartup()
    {
        var executable = Environment.ProcessPath!;
        try
        {
            var command = DataLocation.ReadStartupCommand();
            var launcher = Path.Combine(Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))!.FullName, "NekoBridge.exe");
            if (string.Equals(command, DataLocation.StartupCommand(executable,true), StringComparison.OrdinalIgnoreCase)
                || string.Equals(command, DataLocation.StartupCommand(launcher,true), StringComparison.OrdinalIgnoreCase))
                DataLocation.SetStartupCommand(null);
        }
        catch (Exception ex) { LogFailure(ex); }
        try { new AdministratorStartup().Remove(executable); }
        catch (Exception ex) { LogFailure(ex); }
    }

    private static bool PrepareStartup(bool scheduled, out string? warning)
    {
        warning = null;
        try
        {
            var settings = DataLocation.ReadStartupPreferences(DataLocation.Resolve());
            if (!settings.Enabled || (scheduled && !settings.Administrator))
            {
                if (scheduled) new AdministratorStartup().Remove(Environment.ProcessPath!);
                else DataLocation.SetStartupCommand(null);
                return false;
            }
            if (scheduled)
            {
                var task = new AdministratorStartup();
                if (!task.Registered(Environment.ProcessPath!)) return false;
                if (!task.Elevated)
                    warning = "Windows 未授予管理员权限，已按普通权限启动。请检查当前账户权限。";
                return true;
            }
            if (!settings.Administrator) return true;
        }
        catch (Exception ex)
        {
            LogFailure(ex);
            MessageBox.Show($"无法读取或同步 NekoBridge 自启设置：{ex.Message}","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Error);
            return false;
        }
        // Legacy Run entries migrate on their first login. Use the task for
        // this login too, so a second request for elevation is never needed.
        try
        {
            var task = new AdministratorStartup();
            if (task.Registered(Environment.ProcessPath!))
            {
                DataLocation.SetStartupCommand(null);
                return false;
            }
            if (task.Elevated) return true;
            task.EnsureRegistered();
            task.StartAfterMigration();
            return false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { warning = "已取消授权，已改为普通权限自启。"; }
        catch (Exception ex)
        {
            LogFailure(ex);
            warning = "无法启用管理员登录任务，已改为普通权限自启。详情已写入本地日志。";
        }
        return true;
    }
    private Mutex? _single;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single=new Mutex(true,DataLocation.InstanceMutex,out bool created);
        if(!created){if(!_loginStartup)MessageBox.Show("NekoBridge 已在运行，请从系统托盘打开。","NekoBridge");Shutdown();return;}
        DispatcherUnhandledException+=(_,args)=>
        {
            LogFailure(args.Exception);
            MessageBox.Show($"操作失败：{args.Exception.Message}\n诊断已写入本地日志。","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Error);
            args.Handled=true;
        };
        try
        {
            RecordStartup("begin");
            var window=new MainWindow();MainWindow=window;
            window.RepairStartupRegistration(_startupWarning != null, _scheduled);
            if(!_background)window.Show();
            else window.InitializeInBackground(_startupWarning);
            RecordStartup("tray-created");
        }
        catch(Exception ex){LogFailure(ex);MessageBox.Show($"NekoBridge 启动失败：{ex.Message}","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Error);Shutdown(1);}
    }
    private void RecordStartup(string stage)
    {
        try
        {
            using var identity=WindowsIdentity.GetCurrent();
            bool elevated=new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            var mode=_scheduled?"scheduled":_loginStartup?"login":_background?"background":"manual";
            var directory=DataLocation.Resolve();
            Directory.CreateDirectory(directory);
            var log=Path.Combine(directory,"startup-diagnostics.log");
            if(new FileInfo(log) is { Exists:true, Length:>=65536 })File.Move(log,log+".old",true);
            File.AppendAllText(log,$"{DateTimeOffset.Now:O} {stage} mode={mode} elevated={elevated} fallback={_startupWarning!=null}{Environment.NewLine}");
        }
        catch(Exception ex){Trace.WriteLine(ex);}
    }
    internal static void LogFailure(Exception ex)
    {
        try
        {
            string directory=NekoBridge.Storage.DataLocation.Resolve();
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory,"errors.log"),$"{DateTimeOffset.Now:O} {ex}\n");
        }
        catch(Exception loggingError)
        {
            // Logging must not replace the original startup error if the
            // selected data drive is unavailable. Never switch data silently.
            System.Diagnostics.Trace.WriteLine(loggingError);
        }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();base.OnExit(e);
    }
}

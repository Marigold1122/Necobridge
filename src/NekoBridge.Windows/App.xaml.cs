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
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        bool startup=DataLocation.IsStartupInvocation(args);
        bool background=startup||(args.Length>0&&args[0]=="--background");
        string? startupWarning=null;
        if(startup&&!PrepareStartup(args,out startupWarning))return;
        var app=new App{_background=background,_loginStartup=startup,_startupWarning=startupWarning};app.InitializeComponent();app.Run();
    }
    private bool _background,_loginStartup;
    private string? _startupWarning;
    private static bool PrepareStartup(string[] args,out string? warning)
    {
        warning=null;
        bool elevationChild=args.Length==3&&args[1]==DataLocation.StartupElevationArgument;
        using var identity=WindowsIdentity.GetCurrent();
        var sid=identity.User?.Value;
        bool elevated=new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        if(elevationChild&&(!elevated||args[2]!=sid))
        {
            MessageBox.Show("管理员自启需要使用当前登录的 Windows 账户。","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Warning);
            return false;
        }
        // The Run entry (including a legacy elevation switch) is not authoritative.
        // Read the persisted choice even when Explorer launched an older command.
        (bool enabled,bool administrator) settings;
        try{settings=DataLocation.ReadStartupPreferences(DataLocation.Resolve());}
        catch(Exception ex)
        {
            LogFailure(ex);
            MessageBox.Show($"无法读取 NekoBridge 自启设置：{ex.Message}","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Error);
            return false;
        }
        if(elevationChild)return settings.enabled&&settings.administrator;
        if(!settings.enabled)
        {
            // Clean up a stale Run value when the app is configured not to start.
            try{DataLocation.SyncStartupCommand(Environment.ProcessPath!,false);}
            catch(Exception ex){LogFailure(ex);}
            return false;
        }
        if(!settings.administrator||elevated)return true;
        try
        {
            var start=new ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute=true, Verb="runas" };
            start.ArgumentList.Add(DataLocation.StartupArgument);
            start.ArgumentList.Add(DataLocation.StartupElevationArgument);
            start.ArgumentList.Add(sid??throw new InvalidOperationException("无法读取当前 Windows 账户。"));
            using var process=Process.Start(start)??throw new InvalidOperationException("Windows 未启动管理员实例。");
            return false;
        }
        catch(Win32Exception ex) when(ex.NativeErrorCode==1223)
        {warning="已取消管理员授权，本次已按普通权限启动。";}
        catch(Exception ex)
        {
            LogFailure(ex);
            warning="未能以管理员权限自启，本次已按普通权限启动。详情已写入本地日志。";
        }
        return true;
    }
    private Mutex? _single;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single=new Mutex(true,"Local\\NekoBridge-desktop",out bool created);
        if(!created){MessageBox.Show("NekoBridge 已在运行，请从系统托盘打开。","NekoBridge");Shutdown();return;}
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
            window.RepairStartupRegistration();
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
            var mode=_loginStartup?"login":_background?"background":"manual";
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

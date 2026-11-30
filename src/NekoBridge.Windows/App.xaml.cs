using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        if(args.Length>=2&&args[0]=="--background"&&args[1]==DataLocation.StartupElevationArgument
           && !AuthorizeStartup(args))return;
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        var app=new App();app.InitializeComponent();app.Run();
    }
    private static bool AuthorizeStartup(string[] args)
    {
        using var identity=WindowsIdentity.GetCurrent();
        var sid=identity.User?.Value;
        bool elevated=new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        if(args.Length==3)
        {
            if(elevated&&args[2]==sid)return true;
            MessageBox.Show("管理员自启需要使用当前登录的 Windows 账户。","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Warning);
            return false;
        }
        if(elevated)return true;
        try
        {
            var start=new ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute=true, Verb="runas" };
            start.ArgumentList.Add("--background");
            start.ArgumentList.Add(DataLocation.StartupElevationArgument);
            start.ArgumentList.Add(sid??throw new InvalidOperationException("无法读取当前 Windows 账户。"));
            using var process=Process.Start(start)??throw new InvalidOperationException("Windows 未启动管理员实例。");
        }
        catch(Win32Exception ex) when(ex.NativeErrorCode==1223) { }
        catch(Exception ex)
        {
            LogFailure(ex);
            MessageBox.Show($"无法以管理员身份启动 NekoBridge：{ex.Message}","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        return false;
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
            var window=new MainWindow();MainWindow=window;
            if(!e.Args.Contains("--background"))window.Show();
            else window.InitializeInBackground();
        }
        catch(Exception ex){LogFailure(ex);MessageBox.Show($"NekoBridge 启动失败：{ex.Message}","NekoBridge",MessageBoxButton.OK,MessageBoxImage.Error);Shutdown(1);}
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

using NekoBridge.Storage;
using NekoBridge.Windows.DragDrop;

static void Check(bool condition,string scenario)
{
    if(!condition)throw new InvalidOperationException(scenario);
}

const string signal = @"Local\NekoBridge-StartupSmoke-login";
if (args is [AdministratorStartup.LoginArgument])
{
    if (new AdministratorStartup().Elevated)
    {
        using var ready = EventWaitHandle.OpenExisting(signal);
        ready.Set();
    }
    return;
}
if (args is ["--task"])
{
    var task = new AdministratorStartup();
    Check(task.Elevated, "isolated task check requires administrator");
    Check(task.Configure([AdministratorStartup.ConfigureArgument,"invalid"]) == 2, "different user rejected");
    Check(!task.Registered(Environment.ProcessPath!), "isolated task starts absent");
    try
    {
        task.EnsureRegistered();
        Check(task.Registered(Environment.ProcessPath!), "registered login task matches");
        Check(!task.Registered(@"D:\Other\NekoBridge.exe"), "path change detected");
        task.EnsureRegistered();
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, signal);
        task.StartAfterMigration();
        Check(ready.WaitOne(TimeSpan.FromSeconds(12)), "scheduled process started elevated in this session");
        task.Remove(@"D:\Other\NekoBridge.exe");
        Check(task.Registered(Environment.ProcessPath!), "unrelated uninstall ignored");
    }
    finally { task.Remove(); }
    Check(!task.Registered(Environment.ProcessPath!), "login task removed");
    Console.WriteLine("PASS isolated Windows login task registration, reuse, elevated process launch and cleanup");
}

var desktop=new DesktopReadiness();
Check(desktop.Observe(0,0,0)==(false,false,false),"early login");
Check(desktop.Observe(0,0,15000)==(false,false,true),"late shell warning");
Check(desktop.Observe(0,0,17000)==(false,false,false),"no repeated warning");
Check(desktop.Observe(1,0,18000)==(true,false,false),"desktop before taskbar");
Check(desktop.Observe(1,2,19000)==(false,true,false),"taskbar ready");
Check(desktop.Observe(1,2,20000)==(false,false,false),"stable");
Check(desktop.Observe(3,4,21000)==(true,true,false),"fast restart");
Check(desktop.Observe(0,0,22000)==(true,false,false),"Explorer exits");
Check(desktop.Observe(5,6,23000)==(true,true,false),"Explorer returns");
Console.WriteLine("PASS delayed desktop, taskbar, stable state and Explorer restart");
string exe=@"D:\Program Files (x86)\neko\NekoBridge.exe";
Check(DataLocation.StartupCommand(exe,true)==$"\"{exe}\" --startup","Run entry launches without an elevation argument");
Check(DataLocation.StartupCommand(exe,false)==null,"disabled startup has no Run entry");
Check(DataLocation.IsStartupInvocation(["--startup"]),"new login command");
Check(DataLocation.IsStartupInvocation(["--background","--request-startup-elevation"]),"legacy login command");
Check(!DataLocation.IsStartupInvocation(["--background"]),"update restart is not a login and cannot ask for elevation");
Check(!DataLocation.IsStartupInvocation([]),"Start menu is not a login");

string fixture=Directory.CreateTempSubdirectory("neko-startup-smoke-").FullName;
string settings=Path.Combine(fixture,"settings.json");
try
{
    Check(DataLocation.ReadStartupPreferences(fixture)==(false,false),"missing settings default to no startup");
    File.WriteAllText(settings,"""{"StartWithWindows":true}""");
    Check(DataLocation.ReadStartupPreferences(fixture)==(true,false),"old settings default to normal startup");
    File.WriteAllText(settings,"""{"StartWithWindows":true,"StartWithWindowsAsAdministrator":false}""");
    Check(DataLocation.ReadStartupPreferences(fixture)==(true,false),"saved disable-elevation wins over a stale Run switch");
    File.WriteAllText(settings,"""{"StartWithWindows":true,"StartWithWindowsAsAdministrator":true}""");
    Check(DataLocation.ReadStartupPreferences(fixture)==(true,true),"explicit opt-in persists");
    File.WriteAllText(settings,"""{"StartWithWindows":false,"StartWithWindowsAsAdministrator":true}""");
    Check(DataLocation.ReadStartupPreferences(fixture)==(false,false),"disabled startup never elevates");
}
finally
{
    File.Delete(settings);
    Directory.Delete(fixture);
}
Console.WriteLine("PASS startup command, invocation and saved preferences");

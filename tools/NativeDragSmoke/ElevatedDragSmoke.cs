using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;

internal static class ElevatedDragSmoke
{
    internal const string FixtureArgument="--medium-drag-fixture";

    internal static async Task<IReadOnlyList<string>> Capture(string root,string file,BridgeNode node)
    {
        if(!DragSourceAccess.Elevated||DragSourceAccess.CurrentIntegrityLevel()<0x3000)
            throw new UnauthorizedAccessException("Run this regression smoke as administrator");
        if(NativeDragBridge.SystemLeftDown||!NativeMethods.GetCursorPos(out var original))
            throw new IOException("Mouse is not idle; refusing to start smoke drag");
        using var bridge=new NativeDragBridge(node,Console.WriteLine);
        var launch=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta=new Thread(()=>
        {
            try { DragSourceAccess.Launch(Environment.ProcessPath!,$"{FixtureArgument} \"{root}\""); launch.SetResult(); }
            catch(Exception ex) { launch.SetException(ex); }
        }){IsBackground=true};
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        try
        {
            using var startup=new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await launch.Task.WaitAsync(startup.Token);
            while(!File.Exists(Path.Combine(root,"ready")))
            {
                if(File.Exists(Path.Combine(root,"result")))throw new IOException(File.ReadAllText(Path.Combine(root,"result")));
                await Task.Delay(20,startup.Token);
            }
            string[] data=File.ReadAllLines(Path.Combine(root,"ready"));
            DragSourceAccess.VerifyWorker(uint.Parse(data[0],CultureInfo.InvariantCulture),Environment.ProcessPath!);
            int x=int.Parse(data[1],CultureInfo.InvariantCulture),y=int.Parse(data[2],CultureInfo.InvariantCulture);
            int top=System.Windows.Forms.Screen.PrimaryScreen!.Bounds.Top;
            if(y<top||y>top+4||!NativeDragBridge.SystemLeftDown)
                throw new IOException("Fixture did not hold an active drag at the screen edge");
            using var capture=new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var paths=await bridge.CaptureAtEdgeAsync(x,y,capture.Token);
            if(paths.Count!=1||paths[0]!=file)throw new IOException("Captured wrong file from medium OLE source");
            Console.WriteLine("PASS high-integrity NekoBridge captured an actual medium-integrity Windows Shell IDataObject drag at the screen edge");
            return paths;
        }
        finally
        {
            File.WriteAllText(Path.Combine(root,"stop"),"");
            if(launch.Task.IsCompletedSuccessfully)
            {
                for(int i=0;i<60&&!File.Exists(Path.Combine(root,"result"));i++) await Task.Delay(25);
            }
            if(launch.Task.IsCompletedSuccessfully)NativeMethods.MoveCursor(original.X,original.Y);
        }
    }

    internal static int RunFixture(string root)
    {
        try
        {
            if(DragSourceAccess.Elevated||DragSourceAccess.CurrentIntegrityLevel()!=0x2000)
                throw new UnauthorizedAccessException("OLE fixture must be medium integrity");
            CaptureSmoke.Run(Path.Combine(root,"sample.txt"),edge:true,async(position,ct)=>
            {
                File.WriteAllLines(Path.Combine(root,"pending"),new[]{Environment.ProcessId.ToString(CultureInfo.InvariantCulture),position.X.ToString(CultureInfo.InvariantCulture),position.Y.ToString(CultureInfo.InvariantCulture)});
                File.Move(Path.Combine(root,"pending"),Path.Combine(root,"ready"));
                while(!File.Exists(Path.Combine(root,"stop")))await Task.Delay(20,ct);
            },shellData:true).GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(root,"result"),"OK");
            return 0;
        }
        catch(Exception ex)
        {
            if(Directory.Exists(root))File.WriteAllText(Path.Combine(root,"result"),ex.ToString());
            return 1;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;

internal static class DragHealthSmoke
{
    internal static async Task Check(BridgeNode node,CancellationToken ct)
    {
        using var router=new InputRouter(node,Console.WriteLine);
        using var drag=new NativeDragBridge(Console.WriteLine);
        await router.Ready.WaitAsync(ct);
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var type=typeof(InputRouter);
        Guid session=Guid.NewGuid();
        type.GetField("_fileDragId",flags)!.SetValue(router,session);
        type.GetField("_fileDragSource",flags)!.SetValue(router,node.LocalId);
        type.GetField("_leftDown",flags)!.SetValue(router,true);
        bool actualLeft=NativeDragBridge.SystemLeftDown;
        var queue=new Queue<Action>();
        var stalled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unavailable=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseLock=new ManualResetEventSlim();
        var lockEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lockExited=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder=new Thread(()=>
        {
            try
            {
                lock(type.GetField("_gate",flags)!.GetValue(router)!){lockEntered.TrySetResult();releaseLock.Wait(ct);}
                lockExited.TrySetResult();
            }
            catch(Exception ex){lockExited.TrySetException(ex);}
        }){IsBackground=true};
        bool holderStarted=false;
        int posts=0;
        using var monitor=new DragHealthMonitor(router,drag,action=>{lock(queue){queue.Enqueue(action);posts++;}},(id,state)=>
        {
            if(id!=session)throw new Exception("Health observation changed session identity");
            DragDiagnostics.Stage(id,"session-health "+state);
            if(state.StartsWith("state=ui-probe-completed ",StringComparison.Ordinal))resumed.TrySetResult();
            if(state.StartsWith("state=cleared ",StringComparison.Ordinal))cleared.TrySetResult();
            if(state.StartsWith("state=unavailable ",StringComparison.Ordinal)&&state.Contains("input [stateLockBusy=True]",StringComparison.Ordinal))unavailable.TrySetResult();
            foreach(string field in state.Split(' '))
                if(field.StartsWith("uiWaitingMs=",StringComparison.Ordinal)&&long.Parse(field[12..],System.Globalization.CultureInfo.InvariantCulture)>=1000)
                    stalled.TrySetResult();
        });
        try
        {
            await stalled.Task.WaitAsync(ct);
            holder.Start();holderStarted=true;await lockEntered.Task.WaitAsync(ct);
            await unavailable.Task.WaitAsync(ct);
            releaseLock.Set();await lockExited.Task.WaitAsync(ct);
            lock(queue)
            {
                if(posts!=1||queue.Count!=1)throw new Exception("An unresponsive UI accumulated health probes");
                queue.Dequeue()();
            }
            await resumed.Task.WaitAsync(ct);
            if(!router.LeftDown||router.CaptureDiagnostics().Session!=session||NativeDragBridge.SystemLeftDown!=actualLeft)
                throw new Exception("Observation altered logical or native input while the UI was unavailable");
            router.FinishFileDrag(cancelNativeSource:false);
            type.GetField("_leftDown",flags)!.SetValue(router,false);
            await cleared.Task.WaitAsync(ct);
            string report=DragDiagnostics.Snapshot(session,router.DiagnosticState,drag.DiagnosticState);
            if(!report.Contains("state=unavailable",StringComparison.Ordinal)||!report.Contains("state=ui-probe-completed",StringComparison.Ordinal)
                ||!report.Contains("state=cleared",StringComparison.Ordinal))throw new Exception("Recovery lost its recent persisted diagnostic window");
            Console.WriteLine("PASS background drag health records UI delay, busy input lock and recovery with one outstanding probe, preserves input and retains its diagnostic window without an error event");
        }
        finally
        {
            monitor.Dispose();
            releaseLock.Set();if(holderStarted)await lockExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
            type.GetField("_leftDown",flags)!.SetValue(router,false);
            router.FinishFileDrag(cancelNativeSource:false);
            lock(queue){while(queue.TryDequeue(out var action))action();}
        }
    }
}

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Windows.Input;

namespace NekoBridge.Windows.DragDrop;

// Observation only. No native input, cancellation, recovery or drop decisions.
// The single outstanding UI probe cannot grow a queue while the UI is stalled.
internal sealed class DragHealthMonitor : IDisposable
{
    private readonly InputRouter router;
    private readonly NativeDragBridge drag;
    private readonly Action<Action> post;
    private readonly Action<Guid,string> record;
    private readonly Timer timer;
    private int sampling,uiPending,disposed;
    private long probeSent,lastDelayMs;
    private Guid lastSession;

    internal DragHealthMonitor(InputRouter router,NativeDragBridge drag,Action<Action> post,Action<Guid,string> record)
    {
        this.router=router;this.drag=drag;this.post=post;this.record=record;
        timer=new Timer(_=>Sample(),null,TimeSpan.Zero,TimeSpan.FromSeconds(1));
    }
    private void Sample()
    {
        if(Interlocked.Exchange(ref sampling,1)!=0)return;
        try
        {
            if(Volatile.Read(ref disposed)!=0)return;
            var input=router.CaptureDiagnostics();var native=drag.CaptureDiagnostics();
            Guid session=input.Session!=Guid.Empty?input.Session:native.Session;
            bool available=input.Available&&native.Available;
            if(session==Guid.Empty&&lastSession==Guid.Empty&&available)return;
            if(Volatile.Read(ref uiPending)==0)
            {
                long sent=Stopwatch.GetTimestamp();
                Guid probeSession=session==Guid.Empty?lastSession:session;
                Volatile.Write(ref probeSent,sent);Volatile.Write(ref uiPending,1);
                post(()=>
                {
                    long delay=(long)Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                    Interlocked.Exchange(ref lastDelayMs,delay);
                    Volatile.Write(ref uiPending,0);
                    if(delay>=1000)_=Task.Run(()=>Record(probeSession,$"state=ui-probe-completed uiDelayMs={delay}"));
                });
            }
            long waiting=Volatile.Read(ref uiPending)==0?0:(long)Stopwatch.GetElapsedTime(Volatile.Read(ref probeSent)).TotalMilliseconds;
            string state=$"state={(!available?"unavailable":session==Guid.Empty?"cleared":"active")} uiProbePending={Volatile.Read(ref uiPending)!=0} uiWaitingMs={waiting} uiLastDelayMs={Interlocked.Read(ref lastDelayMs)} input [{input.State}] native [{native.State}]";
            Record(session==Guid.Empty?lastSession:session,state);
            if(available)lastSession=session;
        }
        catch(Exception ex){DragDiagnostics.Failure("health-sample",ex,lastSession==Guid.Empty?null:lastSession);}
        finally{Volatile.Write(ref sampling,0);}
    }
    private void Record(Guid session,string state)
    {
        if(Volatile.Read(ref disposed)!=0)return;
        try{record(session,state);}
        catch(Exception ex){DragDiagnostics.Failure("health-record",ex,session);}
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)==0)timer.Dispose();
    }
}

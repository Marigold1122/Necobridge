using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Drawing;
using System.Runtime.InteropServices;
using Forms=System.Windows.Forms;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;

internal static class CaptureSmoke
{
    [DllImport("user32.dll")] static extern nint WindowFromPoint(NativeMethods.Point point);
    internal static Task Check(NativeDragBridge bridge,string file,bool edge=false) =>
        Run(file,edge,async(position,ct)=>
        {
            var paths=await bridge.CaptureAtEdgeAsync(position.X,position.Y,ct);
            if(paths.Count!=1||paths[0]!=file)throw new IOException("Captured wrong file");
        });

    internal static Task Run(string file,bool edge,Func<NativeMethods.Point,CancellationToken,Task> captureFile,bool shellData=false,bool returnToSource=false)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            try
            {
                var screen=Forms.Screen.PrimaryScreen!.Bounds;
                var cursor=new NativeMethods.Point{X=screen.Left+screen.Width/2,Y=screen.Top+screen.Height/2};
                using var window=new Forms.Form{FormBorderStyle=Forms.FormBorderStyle.None,ShowInTaskbar=false,TopMost=true,StartPosition=Forms.FormStartPosition.Manual,Bounds=new Rectangle(cursor.X-24,cursor.Y-24,48,48)};
                bool returned=false;
                var sourceFinished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var returnTargetReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int returning=0;
                if(returnToSource)
                {
                    window.AllowDrop=true;
                    void OnTarget(object? sender,Forms.DragEventArgs e)
                    {
                        e.Effect=Forms.DragDropEffects.Copy;
                        if(Volatile.Read(ref returning)!=0)returnTargetReady.TrySetResult();
                    }
                    window.DragEnter+=OnTarget;
                    window.DragOver+=OnTarget;
                    window.DragDrop+=(_,e)=>
                    {
                        returned=e.Data?.GetData(Forms.DataFormats.FileDrop) is string[] paths&&paths.Length==1&&paths[0]==file;
                        e.Effect=returned?Forms.DragDropEffects.Copy:Forms.DragDropEffects.None;
                    };
                }
                int pressed=0;
                void ReleaseButton()
                {
                    if(Interlocked.Exchange(ref pressed,0)!=0)NativeMethods.InjectMouse(0,0,4);
                }
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var cleanup=timeout.Token.Register(()=>
                {
                    ReleaseButton();
                    done.TrySetException(new TimeoutException("Source helper never completed native capture"));
                    try{window.BeginInvoke(new Action(window.Close));}catch(InvalidOperationException){}
                });
                int cancel=0;
                Task? capture=null;
                using var timer=new Forms.Timer{Interval=150};
                timer.Tick+=(_,_)=>
                {
                    timer.Stop();
                    capture=Task.Run(async()=>
                    {
                        try
                        {
                            NativeMethods.GetCursorPos(out var position);
                            await captureFile(position,timeout.Token);
                            if(returnToSource)
                            {
                                if(!NativeDragBridge.SystemLeftDown)throw new IOException("Source button did not remain held");
                                Volatile.Write(ref returning,1);
                                NativeMethods.MoveCursor(cursor.X,cursor.Y+8);
                                await returnTargetReady.Task.WaitAsync(timeout.Token);
                                if(!NativeMethods.GetCursorPos(out var hit)||WindowFromPoint(hit)!=window.Handle)
                                    throw new IOException("Return cursor missed the source-side drop target");
                                ReleaseButton();
                                await sourceFinished.Task.WaitAsync(timeout.Token);
                            }
                        }
                        finally{Interlocked.Exchange(ref cancel,1);ReleaseButton();}
                    });
                };
                window.QueryContinueDrag+=(_,e)=>{if(Volatile.Read(ref cancel)!=0||timeout.IsCancellationRequested)e.Action=Forms.DragAction.Cancel;};
                window.MouseDown+=(sender,args)=>
                {
                    if(args.Button!=Forms.MouseButtons.Left)return;
                    try
                    {
                        var shell=shellData?ShellDrop.OpenFileData(file):null;
                        try
                        {
                            timer.Start();
                            // OLE's initial input wait needs a real coordinate change, not a posted message.
                            using var move=new System.Threading.Timer(_=>NativeMethods.MoveCursor(cursor.X+2,edge?screen.Top+2:cursor.Y),null,75,Timeout.Infinite);
                            if(shell!=null)
                            {
                                int result=OleNative.DoDragDrop(shell,new FixtureDragSource(()=>Volatile.Read(ref cancel)!=0||timeout.IsCancellationRequested,returnToSource),1,out uint effect);
                                Marshal.ThrowExceptionForHR(result);
                                if(returnToSource&&(result!=OleNative.Drop||effect!=1||!returned))
                                {
                                    if(capture?.IsFaulted==true)capture.GetAwaiter().GetResult();
                                    throw new IOException($"Original Shell drag did not drop after returning: hr=0x{result:X8}, effect={effect}, callback={returned}");
                                }
                            }
                            else
                            {
                                var data=new Forms.DataObject();data.SetData(Forms.DataFormats.FileDrop,new[]{file});
                                window.DoDragDrop(data,Forms.DragDropEffects.Copy);
                            }
                            sourceFinished.TrySetResult();
                        }
                        finally{if(shell!=null)Marshal.ReleaseComObject(shell);}
                        if(capture==null)throw new IOException("Source drag ended before capture");
                        capture.GetAwaiter().GetResult();
                    }
                    catch(Exception ex){done.TrySetException(ex);}
                    finally{ReleaseButton();window.Close();}
                };
                using var click=new Forms.Timer{Interval=100};
                click.Tick+=(_,_)=>
                {
                    click.Stop();
                    if(NativeDragBridge.SystemLeftDown)
                    {
                        done.TrySetException(new IOException("Left button was already held; refusing to start smoke drag"));
                        window.Close();return;
                    }
                    if(!NativeMethods.SetCursorPos(cursor.X,cursor.Y))
                    {
                        done.TrySetException(new IOException("Unable to position cursor over source fixture"));window.Close();return;
                    }
                    NativeMethods.GetCursorPos(out var actual);
                    if(WindowFromPoint(actual)!=window.Handle)
                    {
                        done.TrySetException(new IOException($"Source helper does not own cursor hit-test at {actual.X},{actual.Y} (expected {cursor.X},{cursor.Y}); refusing click"));window.Close();return;
                    }
                    Interlocked.Exchange(ref pressed,1);
                    NativeMethods.InjectMouse(0,0,2);
                };
                window.Shown+=(_,_)=>click.Start();
                Forms.Application.Run(window);
                if(!done.Task.IsCompleted)Console.WriteLine(edge?"PASS native FileDrop capture at top parking edge":"PASS native FileDrop capture at screen center");
                done.TrySetResult();
            }
            catch(Exception ex){done.TrySetException(ex);}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.IsBackground=true;thread.Start();return done.Task;
    }

    [ComVisible(true),ClassInterface(ClassInterfaceType.None)]
    private sealed class FixtureDragSource(Func<bool> cancelled,bool dropOnRelease) : IDropSource
    {
        public int QueryContinueDrag(bool escape,uint keys)
        {
            if(escape||cancelled())return OleNative.Cancel;
            if((keys&1)!=0)return OleNative.Ok;
            return dropOnRelease?OleNative.Drop:OleNative.Cancel;
        }
        public int GiveFeedback(uint effect) => OleNative.DefaultCursors;
    }
}

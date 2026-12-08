using System;
using System.Collections.Generic;
using System.Reflection;
using NekoBridge.Core;
using NekoBridge.Windows.DragDrop;
using NekoBridge.Windows.Input;

internal static class HandoffInputSmoke
{
    // Exercise the actual hook handler, without synthesizing desktop movement.
    // The caller has completed its native operations before entering this probe.
    internal static void Check(InputRouter router,Guid local,Guid remote)
    {
        var type=typeof(InputRouter);
        lock(type.GetField("_gate",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(router)!)
        {
        var names=new[]{"_owner","_active","_dragStarting","_leftDown","_edgePending","_pendingLocalEdge","_edgeRetreated","_dragCrossingBlocked","_generation","_parkController","_x","_y","_targetWidth","_targetHeight","_move","_dropPending","_fileDragSource","_fileDragId","_localSourcePress","_localSourceEnded"};
        var saved=new Dictionary<FieldInfo,object?>();
        foreach(string name in names){var f=type.GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!;saved.Add(f,f.GetValue(router));}
        void Set(string name,object? value)=>type.GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(router,value);
        object? Get(string name)=>type.GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(router);
        var handler=type.GetMethod("HandlePhysical",BindingFlags.Instance|BindingFlags.NonPublic)!;
        try
        {
            Set("_owner",Guid.Empty);Set("_parkController",Guid.Empty);Set("_dragStarting",true);Set("_leftDown",true);Set("_edgePending",false);
            Set("_active",remote);Set("_targetWidth",1920);Set("_targetHeight",1080);Set("_x",300d);Set("_y",300d);
            if(!NativeMethods.GetCursorPos(out var cursor))throw new Exception("Cannot inspect cursor for handoff input test");
            var move=new object[]{new PhysicalInput("move",cursor.X+24,cursor.Y+12)};
            Set("_move",null);
            if(!(bool)handler.Invoke(router,move)!||(double)Get("_x")! != 300||Get("_move")!=null)
                throw new Exception("Remote startup admitted movement before OLE captured the helper press");
            router.DragStarted();
            handler.Invoke(router,move);
            double expectedX=300+InputRouter.NormalizePointerDelta(24,router.Width,1920);
            if(Math.Abs((double)Get("_x")!-expectedX)>0.001||Get("_move")==null)throw new Exception("Remote movement did not resume after OLE startup");
            Set("_x",300d);Set("_y",300d);
            // The native pointer has since been parked elsewhere. An event
            // observed before that relocation still owns its original delta.
            handler.Invoke(router,new object[]{new PhysicalInput("move",cursor.X+724,cursor.Y+312,
                PointerOriginX:cursor.X+700,PointerOriginY:cursor.Y+300)});
            if(Math.Abs((double)Get("_x")!-expectedX)>0.001
                ||Math.Abs((double)Get("_y")!-(300+InputRouter.NormalizePointerDelta(12,router.Height,1080)))>0.001)
                throw new Exception("Source parking turned an observed 24/12 move into a screen-wide jump");
            Console.WriteLine("PASS queued physical movement retains its hook-time origin across source parking, without a speed threshold or displacement clamp");
            Set("_dragStarting",true);Set("_active",local);
            bool blocked=(bool)handler.Invoke(router,new object[]{new PhysicalInput("move",router.Left+router.Width/2,router.Top+router.Height/2)})!;
            if(!blocked)throw new Exception("Local startup let pre-handoff cursor movement reach Windows");
            router.DragStarted();
            blocked=(bool)handler.Invoke(router,new object[]{new PhysicalInput("move",router.Left+router.Width/2,router.Top+router.Height/2)})!;
            if(blocked)throw new Exception("Local movement did not resume after OLE startup");
            Console.WriteLine("PASS local and remote handoffs hold pointer at entry until startup acknowledgement, then resume movement; no desktop input injected");
            Set("_edgePending",true);Set("_pendingLocalEdge",LayoutSide.Left);Set("_edgeRetreated",false);
            handler.Invoke(router,[new PhysicalInput("move",router.Left+2,router.Top+20)]);
            if(router.EdgeRetreated)throw new Exception("Small edge motion cancelled capture");
            handler.Invoke(router,[new PhysicalInput("move",router.Left+20,router.Top+20)]);
            if(!router.EdgeRetreated)throw new Exception("Retreat did not cancel the pending edge");
            router.CancelCrossing();
            if(router.EdgeRetreated||(bool)Get("_dragCrossingBlocked")!)
                throw new Exception("Retreat prevented retry before releasing the held button");
            Console.WriteLine("PASS retreat cancels pending capture and permits retry while the button is still held");
            Set("_dropPending",true);Set("_fileDragSource",remote);Set("_fileDragId",Guid.NewGuid());
            bool swallowed=(bool)handler.Invoke(router,[new PhysicalInput("move",router.Left+30,router.Top+30)])!;
            if(swallowed)throw new Exception("Preparing a finished drop swallowed desktop mouse movement");
            var buttons=(HashSet<int>)type.GetField("_physicalButtons",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(router)!;
            bool hadRight=buttons.Contains(2);
            try
            {
                swallowed=(bool)handler.Invoke(router,[new PhysicalInput("button",Data:2)])!;
                if(swallowed||(bool)Get("_dropPending")!)
                    throw new Exception("Pending drop swallowed the next local click");
            }
            finally{if(!hadRight)buttons.Remove(2);}
            Console.WriteLine("PASS pending drop leaves local movement and clicks available");
            if(NativeDragBridge.SystemLeftDown)throw new Exception("Source release bookkeeping probe requires an idle mouse");
            Guid held=Guid.NewGuid();
            Set("_active",remote);Set("_dragStarting",false);Set("_leftDown",true);Set("_fileDragSource",local);Set("_fileDragId",held);
            Set("_localSourcePress",held);Set("_localSourceEnded",false);
            bool hadLeft=buttons.Contains(1);
            try
            {
                buttons.Add(1);
                router.FinishFileDrag(cancelNativeSource:false);
                router.ReleaseSessionSourceButton(held);
                if((Guid)Get("_localSourcePress")! !=held||!(bool)Get("_localSourceEnded")!)
                    throw new Exception("Ending the file gesture lost the original native press owner");
                swallowed=(bool)handler.Invoke(router,[new PhysicalInput("button",Data:1,Flags:1)])!;
                if(swallowed||(Guid)Get("_localSourcePress")! !=Guid.Empty)
                    throw new Exception("The ended source did not receive its physical release");
                Set("_localSourcePress",held);Set("_localSourceEnded",false);Set("_leftDown",false);
                router.ReleaseSessionSourceButton(held);
                if((Guid)Get("_localSourcePress")! !=Guid.Empty)throw new Exception("Late native exit could not release the original press after gesture cleanup");
                Set("_localSourcePress",held);Set("_localSourceEnded",true);Set("_active",local);
                handler.Invoke(router,[new PhysicalInput("button",Data:1)]);
                router.ReleaseSessionSourceButton(held);
                if((Guid)Get("_localSourcePress")! !=Guid.Empty||(bool)Get("_localSourceEnded")!||!router.LeftDown)
                    throw new Exception("Old source cleanup changed a new physical press");
            }
            finally{if(hadLeft)buttons.Add(1);else buttons.Remove(1);}
            Console.WriteLine("PASS retained source press survives file-gesture cleanup, receives its real release and cannot release a newer press");
        }
        finally{foreach(var entry in saved)entry.Key.SetValue(router,entry.Value);}
        }
    }
}

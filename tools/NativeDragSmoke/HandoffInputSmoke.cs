using System;
using System.Collections.Generic;
using System.Reflection;
using NekoBridge.Core;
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
        var names=new[]{"_owner","_active","_dragStarting","_leftDown","_edgePending","_pendingLocalEdge","_edgeRetreated","_dragCrossingBlocked","_generation","_parkController","_x","_y","_targetWidth","_targetHeight","_move","_dropPending","_fileDragSource","_fileDragId"};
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
        }
        finally{foreach(var entry in saved)entry.Key.SetValue(router,entry.Value);}
        }
    }
}

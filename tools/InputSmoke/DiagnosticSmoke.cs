using System;
using System.IO;
using System.Linq;
using NekoBridge.Core;
using NekoBridge.Windows.Input;

internal static class DiagnosticSmoke
{
    internal static void Run()
    {
        using var keys=new InputDiagnostics("",()=>"",_=>{},false);
        if(!keys.IsMark(0x77,[0xA2,0xA5])||!keys.IsMark(0x77,[0x11,0x12])||
            keys.IsMark(0x77,[0x11])||keys.IsMark(0x76,[0x11,0x12])||keys.IsMark(0x77,[0x11,0x12,0x10]))throw new Exception("Marker chord");
        keys.SetShortcut(6,0x4B);
        if(!keys.IsMark(0x4B,[0xA3,0xA0])||keys.IsMark(0x77,[0x11,0x12])||keys.IsMark(0x4B,[0x11,0x10,0x5C]))throw new Exception("Custom chord");
        var folder=Directory.CreateTempSubdirectory("NekoInput-");
        try
        {
            var log=new System.Collections.Generic.List<string>();
            using var d=new InputDiagnostics(folder.FullName,()=>"role=receiver",log.Add,false);
            long t=Environment.TickCount64;
            var packet=new ControlMessage{Kind="button",Data=1,InputSequence=135,Text="PRIVATE",Payload="PRIVATE",X=973145};
            foreach(string stage in new[]{"queued","sent","received","injected"})d.Packet(stage,packet);
            d.Packet("sent",packet with{Kind="key",InputSequence=777777});
            d.Packet("sent",packet with{Kind="move",InputSequence=888888});
            d.KeyActivity();d.KeyActivity();d.Step(t,false,false,0,"0",false);
            if(folder.GetFiles().Length!=0)throw new Exception("Idle disk writes");
            d.Record("history-flash",source:"隐藏 原因=失焦");
            d.Record("焦点预警",source:"前台切换");
            d.Record("点击后",source:"前台与命中不同");
            d.Step(t+100,false,false,0,"0",false);
            string auto=File.ReadAllText(folder.GetFiles("*.txt").Single().FullName);
            if(!auto.Contains("前台反复切换")||!auto.Contains("快速失焦")||!auto.Contains("隐藏 原因=失焦")||!auto.Contains("点击后前台不同=1"))throw new Exception("Focus alerts");
            d.Mark();d.Step(t+1200,false,false,0,"0",false);
            string Read()=>File.ReadAllText(folder.GetFiles("*.txt").Single().FullName);
            string snap=Read();
            if(!snap.Contains("快照")||!snap.Contains("手动")||snap.Split("seq=135").Length!=5||snap.Split("键盘活动").Length!=2||
                new[]{"PRIVATE","973145","777777","888888"}.Any(snap.Contains))throw new Exception("Privacy / pipeline");
            d.Step(t+17000,false,false,0,"0",false);
            if(!Read().Contains("结束")||folder.GetFiles().Length!=1)throw new Exception("Final save");
            for(int i=0;i<3000;i++)d.Record("raw",1,true);
            for(int i=1;i<=21;i++)File.WriteAllText(Path.Combine(folder.FullName,$"input-202001{i:00}-000000-000.txt"),"old");
            d.Mark();d.Step(t+18000,false,false,0,"0",false);
            if(!folder.GetFiles().Any(f=>File.ReadAllText(f.FullName).Contains("队列丢弃(累计)=952")))throw new Exception("Bounded queue");
            if(folder.GetFiles("*.txt").Length!=20)throw new Exception("Rotation");
            foreach(int vk in new[]{0x2E,0x41,0x43,0x56})
            {
                if(vk!=0x2E&&MacroWatch.Name(vk)!=null)throw new Exception("Bare letter leaked");
                var watch=new MacroWatch();
                string name=MacroWatch.Name(vk,true)??throw new Exception("Missing action");
                for(int i=0;i<6;i++)
                {
                    var trace=new InputTrace(i*200,"key-local",Source:name);
                    if(watch.Observe(trace with{Up=true})!=null||watch.Observe(trace with{Stage="key-sent"})!=null||
                        (watch.Observe(trace)!=null)!=(i==5))throw new Exception("Macro threshold");
                }
            }
            var repeat=new RepeatCounter();
            for(int i=0;i<5;i++)if(repeat.Update(i*100,false,0,"V")!=null)throw new Exception("Early alert");
            if(repeat.Update(1001,false,0,"V")!=null)throw new Exception("Expired burst");
            for(int i=0;i<5;i++){repeat.Update(1010+i,true,0,"V");var info=repeat.Update(1010+i,false,0,"V");if(i==4&&info?.Contains("期间松开=5")!=true)throw new Exception("Cycles");}
            using(var macro=new InputDiagnostics(folder.FullName,()=>"receiver",log.Add,false))
            {
                macro.RawSide(12345678,8);macro.RawSide(12345678,9);
                for(int i=0;i<6;i++)macro.RawKey(87654321,0x56,false);
                macro.RawKey(87654321,0x56,true);
                macro.Key("key-local",0x56,false,false,999999);
                macro.Key("key-local",0x42,false,true,888888);
                macro.Packet("sent",packet with{Kind="key",X=0x2E,InputSequence=123456});
                for(int i=0;i<6;i++)macro.Key("key-remote",0x56,false,true,100+i);
                macro.Step(Environment.TickCount64,false,false,0,"0",false);
                var report=folder.GetFiles("*.txt").Select(file=>File.ReadAllText(file.FullName)).Single(x=>x.Contains("粘贴 1秒内"));
                if(!report.Contains("D1 X2+")||!report.Contains("D1 X2-")||!report.Contains("key-raw-D2 V 重复后首次松开")||!report.Contains("期间松开=0")||report.Contains("87654321"))throw new Exception("Raw repeat privacy");
                if(report.Contains("999999")||report.Contains("888888")||!report.Contains("key-sent Delete+ seq=123456")||!report.Contains("粘贴 按下=6"))throw new Exception("Macro report");
            }
            Console.WriteLine("PASS macro thresholds, stage deduplication, automatic snapshots and bare letter privacy");
            using var failed=new InputDiagnostics(folder.GetFiles().First().FullName,()=>"busy",log.Add,false);
            failed.Record("queue-full");failed.Step(t,false,false,0,"0",false);
            if(!log.Last().Contains("保存失败"))throw new Exception("Disk error not reported");
            Console.WriteLine("PASS focus alerts, history flash, local snapshots, bounded queue, privacy filter, disk failure isolation");
        }
        finally{foreach(var file in folder.GetFiles())file.Delete();folder.Delete();}
    }
}

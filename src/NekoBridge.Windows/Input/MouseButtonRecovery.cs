using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace NekoBridge.Windows.Input;

// Only releases are used. Pointer motion remains exclusively the LL hook pixel path.
internal sealed class MouseButtonRecovery : Forms.NativeWindow,IDisposable
{
    private readonly bool _keyboard;
    private readonly Action<int> _release;
    private readonly Action<string> _log;
    private readonly InputDiagnostics? _trace;
    internal MouseButtonRecovery(Action<int> release,Action<string> log,InputDiagnostics? trace=null)
    {
        _trace=trace;
        _release=release;_log=log;
        CreateHandle(new Forms.CreateParams{Caption="NekoBridge button recovery",Parent=new nint(-3)});
        var devices=new[]{new Device{Page=1,Usage=2,Flags=0x100,Target=Handle}};
        if(!RegisterRawInputDevices(devices,1,(uint)Marshal.SizeOf<Device>()))
        {DestroyHandle();throw new Win32Exception(Marshal.GetLastWin32Error(),"无法注册鼠标松键恢复");}
        if(trace!=null)
        {
            devices[0].Usage=6;
            _keyboard=RegisterRawInputDevices(devices,1,(uint)Marshal.SizeOf<Device>());
            if(!_keyboard)_log($"原始键盘诊断不可用，错误 {Marshal.GetLastWin32Error()}，鼠标恢复不受影响。");
        }
    }
    protected override void WndProc(ref Forms.Message m)
    {
        if(m.Msg==0xFF)
        {
            try
            {
                uint size=0,header=(uint)Marshal.SizeOf<Header>();
                if(GetRawInputData(m.LParam,0x10000003,0,ref size,header)==uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if(size>=header+16&&size<=4096)
                {
                    nint buffer=Marshal.AllocHGlobal((int)size);
                    try
                    {
                        if(GetRawInputData(m.LParam,0x10000003,buffer,ref size,header)==uint.MaxValue)
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        var h=Marshal.PtrToStructure<Header>(buffer);
                        if(h.Type==1&&_keyboard&&size>=header+16)
                        {
                            int vk=(ushort)Marshal.ReadInt16(buffer,(int)header+6);
                            _trace?.RawKey(h.Device,vk,(Marshal.ReadInt16(buffer,(int)header+2)&1)!=0);
                        }
                        if(h.Type==0&&size>=header+24)
                        {
                            ushort flags=unchecked((ushort)Marshal.ReadInt16(buffer,(int)header+4));
                            if(_trace!=null&&(flags&15)!=0)
                                for(int bit=0;bit<4;bit++)
                                    if((flags&(1<<bit))!=0)_trace.Record("raw",bit/2+1,(bit&1)!=0,source:h.Device==0?"unknown":"device");
                            if(_trace!=null&&(flags&0x3C0)!=0)
                                for(int bit=6;bit<=9;bit++)if((flags&(1<<bit))!=0)_trace.RawSide(h.Device,bit);
                            if(h.Device!=0)for(int button=1;button<=5;button++)
                                if((flags&(1<<(button*2-1)))!=0)_release(button);
                        }
                    }
                    finally{Marshal.FreeHGlobal(buffer);}
                }
            }
            catch(Exception ex){_log($"鼠标松键恢复失败：{ex.Message}");}
        }
        base.WndProc(ref m);
    }
    public void Dispose()
    {
        var devices=new[]{new Device{Page=1,Usage=2,Flags=1}};
        if(!RegisterRawInputDevices(devices,1,(uint)Marshal.SizeOf<Device>()))_log("注销鼠标松键恢复失败。");
        if(_keyboard)
        {
            devices[0].Usage=6;
            if(!RegisterRawInputDevices(devices,1,(uint)Marshal.SizeOf<Device>()))_log("注销原始键盘诊断失败。");
        }
        DestroyHandle();
    }
    [StructLayout(LayoutKind.Sequential)] private struct Device{public ushort Page,Usage;public uint Flags;public nint Target;}
    [StructLayout(LayoutKind.Sequential)] private struct Header{public uint Type,Size;public nint Device;public nuint Param;}
    [DllImport("user32.dll",SetLastError=true)] private static extern bool RegisterRawInputDevices(Device[] devices,uint count,uint size);
    [DllImport("user32.dll",SetLastError=true)] private static extern uint GetRawInputData(nint input,uint command,nint data,ref uint size,uint headerSize);
}

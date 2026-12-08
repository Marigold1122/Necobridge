using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading.Tasks;
using NekoBridge.Windows.DragDrop;

internal static class ShellDrop
{
    [ComVisible(true),ClassInterface(ClassInterfaceType.None)]
    internal sealed class ObservedTarget(IDropTarget shell,TaskCompletionSource entered,TaskCompletionSource reentered,TaskCompletionSource dropped,Action? onDrop=null):IDropTarget
    {
        private int enters;
        internal Action? BeforeOver;
        internal Action? Left;
        internal Action<IDataObject>? DeferredCopy;
        public int DragEnter(IDataObject data,uint keys,Point point,ref uint effect)
        {
            Console.WriteLine($"Native target DragEnter keys={keys} effect={effect}");
            if(data is IDataObjectAsyncCapability asynchronous)asynchronous.SetAsyncMode(DeferredCopy!=null);
            int result=shell.DragEnter(data,keys,point,ref effect);
            if(result>=0&&effect==1){entered.TrySetResult();if(++enters>1)reentered.TrySetResult();}
            return result;
        }
        public int DragOver(uint keys,Point point,ref uint effect){BeforeOver?.Invoke();return shell.DragOver(keys,point,ref effect);}
        public int DragLeave(){int result=shell.DragLeave();Left?.Invoke();return result;}
        public int Drop(IDataObject data,uint keys,Point point,ref uint effect)
        {
            onDrop?.Invoke();
            if(DeferredCopy!=null){shell.DragLeave();DeferredCopy(data);effect=1;return 0;}
            try
            {
                int result=shell.Drop(data,keys,point,ref effect);Marshal.ThrowExceptionForHR(result);
                if(effect!=1)throw new InvalidOperationException("Shell rejected native copy");
                dropped.TrySetResult();return result;
            }
            catch(Exception ex){dropped.TrySetException(ex);return Marshal.GetHRForException(ex);}
        }
    }
    internal static IDataObject OpenFileData(string source)
    {
        var iid=typeof(IShellItem).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(source,0,in iid,out var item));
        try
        {
            Guid handler=new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4"),dataId=typeof(IDataObject).GUID;
            Marshal.ThrowExceptionForHR(item.BindToHandler(0,in handler,in dataId,out var pointer));
            try{return (IDataObject)Marshal.GetObjectForIUnknown(pointer);}
            finally{Marshal.Release(pointer);}
        }
        finally{Marshal.ReleaseComObject(item);}
    }

    internal static IDropTarget Open(string destination)
    {
        Directory.CreateDirectory(destination);
        var iid=typeof(IShellItem).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(destination,0,in iid,out var item));
        try
        {
            Guid handler=new("3981E225-F559-11D3-8E3A-00C04F6837D5"),targetId=typeof(IDropTarget).GUID;
            Marshal.ThrowExceptionForHR(item.BindToHandler(0,in handler,in targetId,out var pointer));
            try{return (IDropTarget)Marshal.GetObjectForIUnknown(pointer);}
            finally{Marshal.Release(pointer);}
        }
        finally{Marshal.ReleaseComObject(item);}
    }
    internal static void Check(IDataObject data,string destination,IReadOnlyDictionary<string,byte[]?> expected)
    {
        var target=Open(destination);
        try
        {
            if(data is IDataObjectAsyncCapability asynchronous)asynchronous.SetAsyncMode(false);
            uint effect=1;
            Marshal.ThrowExceptionForHR(target.DragEnter(data,1,new Point(),ref effect));
            if(effect!=1){target.DragLeave();throw new Exception("Windows Shell refused file data object on DragEnter");}
            effect=1;
            Marshal.ThrowExceptionForHR(target.Drop(data,0,new Point(),ref effect));
            Verify(destination,expected);
        }
        finally{Marshal.ReleaseComObject(target);}
    }
    internal static void Verify(string destination,IReadOnlyDictionary<string,byte[]?> expected)
    {
        foreach(var entry in expected)
        {
            string path=Path.Combine(destination,entry.Key);
            if(entry.Value==null){if(!Directory.Exists(path))throw new Exception("Windows Shell did not create expected directory");}
            else if(!File.Exists(path)||!File.ReadAllBytes(path).AsSpan().SequenceEqual(entry.Value))
                throw new Exception($"Windows Shell did not write exact contents for {entry.Key}; exists={File.Exists(path)}, actualLength={(File.Exists(path)?new FileInfo(path).Length:-1)}, expectedLength={entry.Value.Length}");
        }
        Console.WriteLine("PASS Windows Shell native folder drop writes all expected files and directories");
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Point{public int X,Y;}
    [ComImport,Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        [PreserveSig]int BindToHandler(nint context,in Guid handler,in Guid iid,out nint result);
    }
    [ComImport,ComVisible(true),Guid("00000122-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropTarget
    {
        [PreserveSig]int DragEnter([MarshalAs(UnmanagedType.Interface)]IDataObject data,uint keys,Point point,ref uint effect);
        [PreserveSig]int DragOver(uint keys,Point point,ref uint effect);
        [PreserveSig]int DragLeave();
        [PreserveSig]int Drop([MarshalAs(UnmanagedType.Interface)]IDataObject data,uint keys,Point point,ref uint effect);
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]static extern int SHCreateItemFromParsingName(string path,nint context,in Guid iid,[MarshalAs(UnmanagedType.Interface)]out IShellItem item);
}

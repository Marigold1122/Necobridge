using System;
using System.IO;
using System.ComponentModel;

namespace NekoBridge.Windows;

internal static class DragDiagnostics
{
    private static readonly object Gate=new();
    internal static void Failure(string stage,Exception error,Guid? session=null)
        => Write($"{(session is {} id?$"{id:N} ":"")}{stage} {error.GetType().FullName} HRESULT=0x{error.HResult:X8}{(error is Win32Exception native?$" Win32={native.NativeErrorCode}":"")}");
    internal static void Stage(Guid session,string stage)=>Write($"{session:N} {stage}");
    internal static void Cursor(Guid session,string stage)
        => Stage(session,Input.NativeMethods.GetCursorPos(out var point)?$"{stage} cursor=({point.X},{point.Y})":$"{stage} cursor=unavailable");
    private static void Write(string entry)
    {
        lock(Gate)
        {
            try
            {
                string directory=NekoBridge.Storage.DataLocation.Resolve();
                Directory.CreateDirectory(directory);
                string path=Path.Combine(directory,"drag-diagnostics.log");
                if(File.Exists(path)&&new FileInfo(path).Length>262144)File.Move(path,path+".previous",true);
                File.AppendAllText(path,$"{DateTimeOffset.Now:O} {entry}\n");
            }
            catch(IOException){}
            catch(UnauthorizedAccessException){}
        }
    }
}

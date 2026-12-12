using System;
using System.IO;
using System.ComponentModel;
using NekoBridge.Core;
using System.Linq;
using System.Text.Json;

namespace NekoBridge.Windows;

internal static class DragDiagnostics
{
    private static readonly object Gate=new();
    internal static void Failure(string stage,Exception error,Guid? session=null)
        => Write($"{(session is {} id?$"{id:N} ":"")}failure-{stage} {error.GetType().FullName} HRESULT=0x{error.HResult:X8}{(error is Win32Exception native?$" Win32={native.NativeErrorCode}":"")}");
    internal static void Stage(Guid session,string stage)=>Write($"{session:N} {stage}");
    internal static void Session(Guid local,FileDragMessage packet,string stage,double? elapsedMs=null)
        => Stage(packet.SessionId,$"session-{stage} protocol={packet.Version} local={local:N} controller={packet.ControllerId:N} source={packet.SourceId:N} target={packet.TargetId:N} hover={packet.HoverEpoch} input={packet.InputSequence} inputEpoch={packet.InputEpochId:N} geometry={packet.GeometryId:N} offer={packet.OfferId:N} drop={packet.DropId:N} action={packet.Action} state={packet.State} files={packet.FilesFound} returned={packet.ReturnedToSource}{(elapsedMs is {} elapsed?$" elapsedMs={elapsed.ToString("F1",System.Globalization.CultureInfo.InvariantCulture)}":"")}");
    internal static void DesktopContext(Guid session,string role)
    {
        try
        {
            var shell=DragDrop.DragSourceAccess.DesktopPermission();
            Stage(session,$"desktop-context role={role} elevated={DragDrop.DragSourceAccess.Elevated} integrity=0x{DragDrop.DragSourceAccess.CurrentIntegrityLevel():X} shellElevated={shell.Elevated} shellIntegrity=0x{shell.Integrity:X}");
        }
        catch(Exception ex){Failure("desktop-context",ex,session);}
    }
    internal static void Cursor(Guid session,string stage)
        => Stage(session,Input.NativeMethods.GetCursorPos(out var point)?$"{stage} cursor=({point.X},{point.Y})":$"{stage} cursor=unavailable");
    internal static string Snapshot(Guid session,string input,string native)
    {
        string header=$"session={session:N}\ninput {input}\nnative {native}\n";
        string tail;
        lock(Gate)
        {
            string path=Path.Combine(NekoBridge.Storage.DataLocation.Resolve(),"drag-diagnostics.log");
            tail=string.Join("\n",new[]{path+".previous",path}.Where(File.Exists)
                .SelectMany(File.ReadAllLines).Where(line=>line.Contains($" {session:N} session-",StringComparison.Ordinal)
                    ||line.Contains($" {session:N} desktop-context ",StringComparison.Ordinal)
                    ||line.Contains($" {session:N} failure-",StringComparison.Ordinal)));
        }
        int available=DragDrop.DragDiagnosticExchange.MaximumText-header.Length;
        if(available<0)throw new InvalidOperationException("Diagnostic state exceeds its fixed limit.");
        return header+(tail.Length>available?tail[^available..]:tail);
    }
    internal static void Remote(Guid peer,Guid session,string snapshot)
        =>Write(JsonSerializer.Serialize(new{Peer=peer,Session=session,Snapshot=snapshot}),"drag-remote-diagnostics.log");
    private static void Write(string entry,string filename="drag-diagnostics.log")
    {
        lock(Gate)
        {
            try
            {
                string directory=NekoBridge.Storage.DataLocation.Resolve();
                Directory.CreateDirectory(directory);
                string path=Path.Combine(directory,filename);
                if(File.Exists(path)&&new FileInfo(path).Length>262144)File.Move(path,path+".previous",true);
                File.AppendAllText(path,$"{DateTimeOffset.Now:O} {entry}\n");
            }
            catch(IOException){}
            catch(UnauthorizedAccessException){}
        }
    }
}

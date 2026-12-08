using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Windows.DragDrop;

internal static class DesktopDragWireSmoke
{
    internal static async Task Check(CancellationToken ct)
    {
        Guid session=Guid.NewGuid();
        var frame=new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.FileData,Index=42,Data=new byte[65536]};
        frame.Data[0]=13;frame.Data[^1]=99;
        using var stream=new MemoryStream();
        await DesktopDragWire.WriteAsync(stream,frame,ct);stream.Position=0;
        var read=await DesktopDragWire.ReadAsync(stream,session,ct);
        if(read.Index!=42||read.Data==null||!read.Data.AsSpan().SequenceEqual(frame.Data))throw new Exception("Agent framing changed file bytes");
        stream.Position=0;await Reject(()=>DesktopDragWire.ReadAsync(stream,Guid.NewGuid(),ct));
        var invalid=frame with {Index=-1};
        await Reject(()=>DesktopDragWire.WriteAsync(new MemoryStream(),invalid,ct));
        await Reject(()=>DesktopDragWire.WriteAsync(new MemoryStream(),frame with {Data=new byte[65537]},ct));
        await Reject(()=>DesktopDragWire.WriteAsync(new MemoryStream(),frame with {Event=DesktopDragEvent.Move},ct));
        await Reject(()=>DesktopDragWire.WriteAsync(new MemoryStream(),frame with {SessionId=Guid.Empty},ct));
        await Reject(()=>DesktopDragWire.WriteAsync(new MemoryStream(),new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.CopyEnded},ct));
        await Reject(()=>DesktopDragWire.WriteAsync(new MemoryStream(),new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.Prepare},ct));
        byte[] header=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(header,int.MaxValue);
        await Reject(()=>DesktopDragWire.ReadAsync(new MemoryStream(header),session,ct));
        BinaryPrimitives.WriteInt32LittleEndian(header,20);
        await Reject(()=>DesktopDragWire.ReadAsync(new MemoryStream(header),session,ct));
        byte[] bad=JsonSerializer.SerializeToUtf8Bytes(new{SessionId=session,Event=999});
        using var malformed=new MemoryStream();BinaryPrimitives.WriteInt32LittleEndian(header,bad.Length);malformed.Write(header);malformed.Write(bad);malformed.Position=0;
        await Reject(()=>DesktopDragWire.ReadAsync(malformed,session,ct));
        Console.WriteLine("PASS desktop target agent framing validates session, event, bounded content, indexes, result, metadata and truncated/oversize frames");
    }
    private static async Task Reject(Func<Task> action)
    {
        try{await action();throw new Exception("Invalid desktop agent frame was accepted");}
        catch(Exception ex)when(ex is IOException or InvalidDataException){}
    }
}

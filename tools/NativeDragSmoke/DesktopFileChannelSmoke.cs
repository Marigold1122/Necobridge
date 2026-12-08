using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;
using NekoBridge.Windows.DragDrop;

internal static class DesktopFileChannelSmoke
{
    internal static async Task Check(CancellationToken ct)
    {
        Guid session=Guid.NewGuid();
        string name="NekoBridge-ContentSmoke-"+Guid.NewGuid().ToString("N");
        using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
        using var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        using var controlServer=new NamedPipeServerStream(name+"-control",PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
        using var controlClient=new NamedPipeClientStream(".",name+"-control",PipeDirection.InOut,PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct),client.ConnectAsync(ct),controlServer.WaitForConnectionAsync(ct),controlClient.ConnectAsync(ct));
        byte[] bytes=new byte[150123];for(int i=0;i<bytes.Length;i++)bytes[i]=(byte)(i%251);
        var file=new FileEntry{Index=0,RelativePath="payload.bin",Length=bytes.Length};
        var zero=new FileEntry{Index=1,RelativePath="zero.txt",Length=0};
        var offer=new FileOffer{Id=Guid.NewGuid(),Entries=new(){file,zero},TotalBytes=bytes.Length,ItemCount=2};
        var opened=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Stream> Source(FileEntry entry,CancellationToken token)
        {
            if(entry.Index==0){opened.TrySetResult();await resume.Task.WaitAsync(token);return new MemoryStream(bytes,false);}
            return new MemoryStream(Array.Empty<byte>(),false);
        }
        Task serving=DesktopFileChannel.ServeAsync(server,session,offer,Source,ct);
        using(var channel=new DesktopFileChannel(client,session))
        {
            await using(var input=await channel.OpenAsync(file,ct))
            {
                await opened.Task.WaitAsync(ct);
                using var received=new MemoryStream();
                Task reading=input.CopyToAsync(received,ct);
                var incomingControl=DesktopDragWire.ReadAsync(controlServer,session,ct);
                await DesktopDragWire.WriteAsync(controlClient,new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.Move,X=123,Y=456},ct);
                var move=await incomingControl;
                if(move.Event!=DesktopDragEvent.Move||move.X!=123||move.Y!=456||reading.IsCompleted)
                    throw new Exception("A blocked content request prevented native control messages");
                resume.TrySetResult();await reading;
                if(!received.ToArray().AsSpan().SequenceEqual(bytes))throw new Exception("Agent file channel changed content across chunk boundaries");
            }
            await using(var empty=await channel.OpenAsync(zero,ct))
            {
                if(await empty.ReadAsync(new byte[1],ct)!=0)throw new Exception("Zero-byte agent file did not finish exactly");
            }
        }
        await serving.WaitAsync(ct);
        foreach(var response in new[]{
            new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.FileData,Index=1,Data=new byte[]{1}},
            new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.FileData,Index=0,Data=new byte[]{1,2}},
            new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.FileEnd,Index=0},
            new DesktopDragFrame{SessionId=session,Event=DesktopDragEvent.Failed,Index=0,Error="expected failure"}})
            await Reject(session,response,ct);
        Console.WriteLine("PASS real agent content pipes preserve multi-chunk/zero-byte files, leave control responsive while content stalls and reject mismatched/overlong/short/failed responses");
    }
    private static async Task Reject(Guid session,DesktopDragFrame response,CancellationToken ct)
    {
        string name="NekoBridge-BadContent-"+Guid.NewGuid().ToString("N");
        using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
        using var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct),client.ConnectAsync(ct));
        using var channel=new DesktopFileChannel(client,session);
        async Task Respond()
        {
            var request=await DesktopDragWire.ReadAsync(server,session,ct);
            if(request.Event!=DesktopDragEvent.OpenFile)throw new Exception("Invalid test content request");
            await DesktopDragWire.WriteAsync(server,response,ct);
        }
        Task responding=Respond();
        await using var file=await channel.OpenAsync(new FileEntry{Index=0,Length=1,RelativePath="one.bin"},ct);
        try{_ =await file.ReadAsync(new byte[3],ct);throw new Exception("Invalid file response was accepted");}
        catch(Exception ex)when(ex is IOException or InvalidDataException){}
        await responding;
    }
}

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

internal enum DesktopDragEvent { None, Prepare, Ready, Commit, Started, Move, Release, Cancel, Accepted, Cancelled, Failed, CopyEnded, OpenFile, FileData, FileEnd }

internal sealed record DesktopDragFrame
{
    public DesktopDragEvent Event { get; init; }
    public Guid SessionId { get; init; }
    public FileOffer? Offer { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Index { get; init; }
    public byte[]? Data { get; init; }
    public NativeCopyResult? Result { get; init; }
    public string? Error { get; init; }

    internal void Validate()
    {
        if(SessionId==Guid.Empty||!Enum.IsDefined(Event)||Event==DesktopDragEvent.None||Error?.Length>512)
            throw new InvalidDataException("桌面拖放代理消息无效。");
        if(Event==DesktopDragEvent.Prepare)
        {
            if(Offer==null||Offer.Id==Guid.Empty||Offer.Entries==null||Offer.Entries.Count is <1 or >10000||Offer.TotalBytes<0)
                throw new InvalidDataException("桌面拖放代理缺少有效清单。");
        }
        else if(Offer!=null)throw new InvalidDataException("桌面拖放消息包含非预期清单。");
        if(Event==DesktopDragEvent.FileData)
        {
            if(Data==null||Data.Length is <1 or >65536)throw new InvalidDataException("桌面拖放内容块无效。");
        }
        else if(Data!=null)throw new InvalidDataException("桌面控制消息不能包含文件正文。");
        if(Event==DesktopDragEvent.CopyEnded)
        {
            if(Result==null||(Result.Effect&~1u)!=0)throw new InvalidDataException("桌面复制结果无效。");
        }
        else if(Result!=null)throw new InvalidDataException("桌面消息包含非预期复制结果。");
        if((Event is DesktopDragEvent.OpenFile or DesktopDragEvent.FileData or DesktopDragEvent.FileEnd)&&(Index is <0 or >=10000))
            throw new InvalidDataException("桌面文件索引无效。");
    }
}

// Control and content use separate instances of this framing. A content read
// never holds the control writer used for pointer movement or cancellation.
internal static class DesktopDragWire
{
    private const int MaxFrame=2*1024*1024;
    private static readonly JsonSerializerOptions Json=new(){MaxDepth=24,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingDefault};
    internal static async Task WriteAsync(Stream pipe,DesktopDragFrame frame,CancellationToken ct)
    {
        frame.Validate();
        byte[] payload=JsonSerializer.SerializeToUtf8Bytes(frame,Json);
        if(payload.Length>MaxFrame)throw new InvalidDataException("桌面拖放消息超过大小限制。");
        byte[] header=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(header,payload.Length);
        await pipe.WriteAsync(header,ct).ConfigureAwait(false);
        await pipe.WriteAsync(payload,ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }
    internal static async Task<DesktopDragFrame> ReadAsync(Stream pipe,Guid sessionId,CancellationToken ct)
    {
        byte[] header=new byte[4];await pipe.ReadExactlyAsync(header,ct).ConfigureAwait(false);
        int length=BinaryPrimitives.ReadInt32LittleEndian(header);
        if(length is <=0 or >MaxFrame)throw new InvalidDataException("桌面拖放消息长度无效。");
        byte[] payload=new byte[length];await pipe.ReadExactlyAsync(payload,ct).ConfigureAwait(false);
        DesktopDragFrame frame;
        try{frame=JsonSerializer.Deserialize<DesktopDragFrame>(payload,Json)??throw new InvalidDataException("桌面拖放消息为空。");}
        catch(JsonException ex){throw new InvalidDataException("桌面拖放消息格式无效。",ex);}
        frame.Validate();
        if(frame.SessionId!=sessionId)throw new InvalidDataException("桌面代理消息属于另一份拖放会话。");
        return frame;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NekoBridge.Core;

namespace NekoBridge.Windows.DragDrop;

// One content channel serializes file downloads. Native input has its own pipe
// and never takes this semaphore. Seekable Shell streams still use the existing
// local RemoteFileCache; this pipe only carries their bounded download bytes.
internal sealed class DesktopFileChannel : IDisposable
{
    private readonly Stream pipe;
    private readonly Guid session;
    internal DesktopFileChannel(Stream pipe,Guid session){this.pipe=pipe;this.session=session;}
    private readonly SemaphoreSlim reader=new(1,1);
    private int disposed;
    internal async Task<Stream> OpenAsync(FileEntry entry,CancellationToken ct)
    {
        await reader.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
            if(entry.IsDirectory||entry.Index is <0 or >=10000||entry.Length<0)throw new InvalidDataException("桌面代理文件条目无效。");
            await DesktopDragWire.WriteAsync(pipe,new DesktopDragFrame{Event=DesktopDragEvent.OpenFile,SessionId=session,Index=entry.Index},ct).ConfigureAwait(false);
            return new ContentStream(this,entry);
        }
        catch{reader.Release();throw;}
    }

    internal static async Task ServeAsync(Stream pipe,Guid session,FileOffer offer,
        Func<FileEntry,CancellationToken,Task<Stream>> openFile,CancellationToken ct)
    {
        var entries=offer.Entries.Where(e=>!e.IsDirectory).ToDictionary(e=>e.Index);
        var requested=new HashSet<int>();
        while(true)
        {
            DesktopDragFrame request;
            try{request=await DesktopDragWire.ReadAsync(pipe,session,ct).ConfigureAwait(false);}
            catch(EndOfStreamException){return;}
            if(request.Event!=DesktopDragEvent.OpenFile||!entries.TryGetValue(request.Index,out var entry)||!requested.Add(request.Index))
                throw new InvalidDataException("桌面代理请求了清单以外或重复的文件内容。");
            try
            {
                await using Stream source=await openFile(entry,ct).ConfigureAwait(false);
                byte[] buffer=new byte[65536];long remaining=entry.Length;
                while(remaining>0)
                {
                    int count=await source.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,remaining)),ct).ConfigureAwait(false);
                    if(count==0)throw new EndOfStreamException("来源内容短于清单长度。");
                    await DesktopDragWire.WriteAsync(pipe,new DesktopDragFrame{Event=DesktopDragEvent.FileData,SessionId=session,Index=entry.Index,Data=buffer.AsSpan(0,count).ToArray()},ct).ConfigureAwait(false);
                    remaining-=count;
                }
                if(await source.ReadAsync(buffer.AsMemory(0,1),ct).ConfigureAwait(false)!=0)throw new IOException("来源内容长于清单长度。");
                await DesktopDragWire.WriteAsync(pipe,new DesktopDragFrame{Event=DesktopDragEvent.FileEnd,SessionId=session,Index=entry.Index},ct).ConfigureAwait(false);
            }
            catch(Exception ex)when(!ct.IsCancellationRequested)
            {
                await DesktopDragWire.WriteAsync(pipe,new DesktopDragFrame{Event=DesktopDragEvent.Failed,SessionId=session,Index=entry.Index,Error="无法完整读取来源文件。"},ct).ConfigureAwait(false);
                if(ex is OperationCanceledException)throw new IOException("来源文件连接已中断。",ex);
                throw;
            }
        }
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)==0)pipe.Dispose();
    }

    private sealed class ContentStream(DesktopFileChannel owner,FileEntry entry) : Stream
    {
        private long position;
        private byte[]? block;
        private int offset;
        private bool ended,closed;
        public override bool CanRead=>!closed;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>entry.Length;
        public override long Position{get=>position;set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>ReadAsync(buffer.AsMemory(offset,count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> output,CancellationToken ct=default)
        {
            ObjectDisposedException.ThrowIf(closed,this);
            if(output.Length==0||ended)return 0;
            if(block==null||offset==block.Length)
            {
                var frame=await DesktopDragWire.ReadAsync(owner.pipe,owner.session,ct).ConfigureAwait(false);
                if(frame.Index!=entry.Index)throw new InvalidDataException("桌面代理文件响应索引不匹配。");
                if(frame.Event==DesktopDragEvent.Failed)throw new IOException(frame.Error??"来源内容读取失败。");
                if(frame.Event==DesktopDragEvent.FileEnd)
                {
                    if(position!=entry.Length)throw new EndOfStreamException("桌面代理文件正文不完整。");
                    ended=true;return 0;
                }
                if(frame.Event!=DesktopDragEvent.FileData||frame.Data!.Length>entry.Length-position)
                    throw new InvalidDataException("桌面代理文件内容超出清单范围。");
                block=frame.Data;offset=0;
            }
            int count=Math.Min(output.Length,block.Length-offset);
            block.AsMemory(offset,count).CopyTo(output);offset+=count;position+=count;return count;
        }
        protected override void Dispose(bool disposing)
        {
            if(!closed)
            {
                closed=true;
                // An abandoned file cannot leave unread frames for another file.
                if(!ended)owner.Dispose();
                owner.reader.Release();
            }
            base.Dispose(disposing);
        }
        public override void Flush(){}
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long length)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }
}

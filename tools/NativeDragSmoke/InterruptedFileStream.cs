using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// Test-only wrapper: consume a real TLS body prefix before the caller closes
// the paired connection. No fabricated bytes or network exception are returned.
internal sealed class InterruptedFileStream(Stream source,Action<long> disconnect) : Stream
{
    private bool interrupted;
    public override bool CanRead=>source.CanRead;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>source.Length;
    public override long Position{get=>source.Position;set=>throw new NotSupportedException();}
    public override int Read(byte[] buffer,int offset,int count)=>ReadAsync(buffer.AsMemory(offset,count)).AsTask().GetAwaiter().GetResult();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
    {
        if(!interrupted&&buffer.Length>4096)buffer=buffer[..4096];
        int read=await source.ReadAsync(buffer,ct).ConfigureAwait(false);
        if(!interrupted&&read>0)
        {
            if(source.Position>=source.Length)throw new InvalidOperationException("Interruption fixture consumed the entire file");
            interrupted=true;disconnect(source.Position);
        }
        return read;
    }
    protected override void Dispose(bool disposing){if(disposing)source.Dispose();base.Dispose(disposing);}
    public override void Flush()=>throw new NotSupportedException();
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}

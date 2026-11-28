using LibVLCSharp.Shared;
using VaultMedia.Core;
namespace VaultMedia.Playback;

public sealed class EncryptedMediaInput : MediaInput
{
    private readonly EncryptedMediaStream stream;
    public EncryptedMediaInput(EncryptedMediaStream source) { stream = source; CanSeek = true; }
    private volatile bool _stop; private Exception? _error;
    private long _readCalls, _seekCalls;
    public Exception? LastError => Volatile.Read(ref _error);
    public int BufferCapacityBytes => stream.BufferCapacityBytes;
    public long BlocksDecrypted => stream.BlocksDecrypted;
    public long ReadCalls => Interlocked.Read(ref _readCalls);
    public long SeekCalls => Interlocked.Read(ref _seekCalls);
    public void RequestStop() => _stop = true;
    public override bool Open(out ulong size)
    {
        size = 0; CanSeek = true;
        if (_stop) return false;
        try { stream.Position = 0; size = (ulong)stream.Length; return true; }
        catch (Exception e) { Volatile.Write(ref _error, e); return false; }
    }
    public override unsafe int Read(nint buf, uint length)
    {
        if (_stop || (buf == 0 && length != 0)) return -1;
        try { Interlocked.Increment(ref _readCalls); return stream.Read(new Span<byte>((void*)buf, (int)Math.Min(length, (uint)int.MaxValue))); }
        catch (Exception e) { Volatile.Write(ref _error, e); return -1; }
    }
    public override bool Seek(ulong offset)
    {
        if (_stop || offset > long.MaxValue) return false;
        try { Interlocked.Increment(ref _seekCalls); stream.Position = (long)offset; return true; }
        catch (Exception e) { Volatile.Write(ref _error, e); return false; }
    }
    public override void Close() { }
    protected override void Dispose(bool disposing) { if (disposing) { RequestStop(); stream.Dispose(); } base.Dispose(disposing); }
}

using System.Buffers;
using System.Security.Cryptography;
namespace VaultMedia.Core;

public sealed class EncryptedMediaStream : Stream
{
    private readonly object _gate = new(); private readonly Stream _source; private readonly bool _leaveOpen;
    private readonly long _length; private readonly int _chunk; private readonly byte[] _hash, _plain, _cipher; private readonly AesGcm _aes;
    private long _position, _cacheIndex = -1, _blocks, _ciphertextBytesRead; private bool _disposed, _faulted;
    public EncryptedMediaStream(string path, ReadOnlySpan<char> password)
        : this(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess), password) { }
    public EncryptedMediaStream(Stream source, ReadOnlySpan<char> password, bool leaveOpen = false)
    {
        _source = source; _leaveOpen = leaveOpen; byte[]? key = null, plain = null, cipher = null; AesGcm? aes = null;
        try
        {
            var opened = OpenHeader(source, password, out var header); key = opened.Key; _length = opened.Length; _chunk = opened.Chunk;
            _hash = SHA256.HashData(header); aes = new AesGcm(key, 16);
            plain = ArrayPool<byte>.Shared.Rent(_chunk); cipher = ArrayPool<byte>.Shared.Rent(_chunk + 16);
            _aes = aes; _plain = plain; _cipher = cipher;
        }
        catch
        {
            aes?.Dispose(); if (plain is not null) ArrayPool<byte>.Shared.Return(plain, true); if (cipher is not null) ArrayPool<byte>.Shared.Return(cipher, true);
            if (!leaveOpen) source.Dispose(); throw;
        }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
    }
    private static (long Length, int Chunk, byte[] Key) OpenHeader(Stream source, ReadOnlySpan<char> password, out byte[] header)
    {
        if (!source.CanRead || !source.CanSeek) throw new ArgumentException("需要可定位读取的密文流。");
        source.Position = 0;
        header = new byte[ContainerFormat.HeaderSize];
        source.ReadExactly(header);
        return ContainerFormat.Open(header, source.Length, password);
    }

    public static void AuthenticateHeader(Stream source, ReadOnlySpan<char> password)
    {
        var opened = OpenHeader(source, password, out _);
        CryptographicOperations.ZeroMemory(opened.Key);
    }

    public int BufferCapacityBytes => _plain.Length + _cipher.Length;
    public int ChunkSize => _chunk;
    public long BlocksDecrypted => Interlocked.Read(ref _blocks);
    public long CiphertextBytesRead => Interlocked.Read(ref _ciphertextBytesRead);
    public override bool CanRead => !_disposed && !_faulted; public override bool CanSeek => CanRead; public override bool CanWrite => false;
    public override long Length { get { lock (_gate) { Ensure(); return _length; } } }
    public override long Position { get { lock (_gate) { Ensure(); return _position; } } set => Seek(value, SeekOrigin.Begin); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> target)
    {
        lock (_gate)
        {
            Ensure(); int total = 0;
            while (!target.IsEmpty && _position < _length)
            {
                Load(_position / _chunk); var offset = (int)(_position % _chunk);
                var n = (int)Math.Min(target.Length, Math.Min(_chunk - offset, _length - _position));
                _plain.AsSpan(offset, n).CopyTo(target); target = target[n..]; _position += n; total += n;
            }
            return total;
        }
    }
    private void Load(long index)
    {
        if (_cacheIndex == index) return; _cacheIndex = -1;
        var n = (int)Math.Min(_chunk, _length - checked(index * _chunk));
        Span<byte> nonce = stackalloc byte[12]; Span<byte> aad = stackalloc byte[44];
        try
        {
            _source.Position = checked(128 + index * ((long)_chunk + 16)); _source.ReadExactly(_cipher.AsSpan(0, n + 16));
            ContainerFormat.Block(_hash, index, n, nonce, aad); _aes.Decrypt(nonce, _cipher.AsSpan(0, n), _cipher.AsSpan(n, 16), _plain.AsSpan(0, n), aad);
            _cacheIndex = index; Interlocked.Increment(ref _blocks); Interlocked.Add(ref _ciphertextBytesRead, n + 16);
        }
        catch { _faulted = true; CryptographicOperations.ZeroMemory(_plain); throw; }
    }
    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_gate)
        {
            Ensure(); var p = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => checked(_position + offset), SeekOrigin.End => checked(_length + offset), _ => throw new ArgumentOutOfRangeException(nameof(origin)) };
            if (p < 0) throw new IOException("不能跳转到文件起点之前。"); return _position = p;
        }
    }
    public override void Flush() { lock (_gate) Ensure(); }
    public override void SetLength(long n) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) lock (_gate) { if (_disposed) return; _disposed = true; _aes.Dispose(); ArrayPool<byte>.Shared.Return(_plain, true); ArrayPool<byte>.Shared.Return(_cipher, true); if (!_leaveOpen) _source.Dispose(); }
        base.Dispose(disposing);
    }
    private void Ensure() { ObjectDisposedException.ThrowIf(_disposed, this); if (_faulted) throw new IOException("媒体读取失败，需重新打开。"); }
}

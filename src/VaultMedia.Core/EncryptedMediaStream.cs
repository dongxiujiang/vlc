using System.Buffers;
using System.Security.Cryptography;

namespace VaultMedia.Core;

public sealed class EncryptedMediaStream : Stream
{
    private const int DefaultFileBufferSize = 65536;
    private readonly object _gate = new();
    private readonly Stream _source;
    private readonly bool _leaveOpen;
    private readonly long _length;
    private readonly int _chunk;
    private readonly byte[] _hash, _plain0, _plain1, _cipher;
    private readonly AesGcm _aes;
    private long _position, _cacheIndex0 = -1, _cacheIndex1 = -1, _blocks, _ciphertextBytesRead;
    private int _lastUsedSlot = 1;
    private bool _disposed, _faulted;

    public EncryptedMediaStream(string path, ReadOnlySpan<char> password, MediaKeyCache? keyCache = null)
        : this(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultFileBufferSize, FileOptions.RandomAccess), password, false, keyCache) { }

    public EncryptedMediaStream(Stream source, ReadOnlySpan<char> password, bool leaveOpen = false, MediaKeyCache? keyCache = null)
    {
        _source = source;
        _leaveOpen = leaveOpen;
        byte[]? key = null, plain0 = null, plain1 = null, cipher = null;
        AesGcm? aes = null;
        try
        {
            var header = ReadHeader(source);
            var hash = SHA256.HashData(header);
            var headerHash = keyCache is not null ? Convert.ToHexString(hash) : null;
            if (keyCache is not null && keyCache.TryOpen(headerHash!, source.Length, out var cachedLength, out var cachedChunk, out aes))
            {
                _length = cachedLength;
                _chunk = cachedChunk;
            }
            else
            {
                var opened = ContainerFormat.Open(header, source.Length, password);
                key = opened.Key;
                _length = opened.Length;
                _chunk = opened.Chunk;
                aes = new AesGcm(key, 16);
                keyCache?.Store(headerHash!, _length, _chunk, key);
            }
            _hash = hash;
            plain0 = ArrayPool<byte>.Shared.Rent(_chunk);
            plain1 = ArrayPool<byte>.Shared.Rent(_chunk);
            cipher = ArrayPool<byte>.Shared.Rent(_chunk);
            _aes = aes!;
            _plain0 = plain0;
            _plain1 = plain1;
            _cipher = cipher;
        }
        catch
        {
            aes?.Dispose();
            if (plain0 is not null) ArrayPool<byte>.Shared.Return(plain0, true);
            if (plain1 is not null) ArrayPool<byte>.Shared.Return(plain1, true);
            if (cipher is not null) ArrayPool<byte>.Shared.Return(cipher, true);
            if (!leaveOpen) source.Dispose();
            throw;
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] ReadHeader(Stream source)
    {
        if (!source.CanRead || !source.CanSeek) throw new ArgumentException("需要可定位读取的密文流。");
        source.Position = 0;
        var header = new byte[ContainerFormat.HeaderSize];
        source.ReadExactly(header);
        return header;
    }

    public static void AuthenticateHeader(Stream source, ReadOnlySpan<char> password) =>
        _ = AuthenticateHeader(source, password, keyCache: null);

    public static string AuthenticateHeader(Stream source, ReadOnlySpan<char> password, MediaKeyCache? keyCache)
    {
        var header = ReadHeader(source);
        var headerHash = Convert.ToHexString(SHA256.HashData(header));
        if (keyCache is not null && keyCache.ContainsValidHeader(headerHash, source.Length))
            return headerHash;
        var opened = ContainerFormat.Open(header, source.Length, password);
        try
        {
            keyCache?.Store(headerHash, opened.Length, opened.Chunk, opened.Key);
            return headerHash;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(opened.Key);
        }
    }

    public int BufferCapacityBytes => _plain0.Length + _plain1.Length + _cipher.Length;
    public int ChunkSize => _chunk;
    public long BlocksDecrypted => Interlocked.Read(ref _blocks);
    public long CiphertextBytesRead => Interlocked.Read(ref _ciphertextBytesRead);
    public override bool CanRead => !_disposed && !_faulted;
    public override bool CanSeek => CanRead;
    public override bool CanWrite => false;
    public override long Length { get { lock (_gate) { Ensure(); return _length; } } }
    public override long Position { get { lock (_gate) { Ensure(); return _position; } } set => Seek(value, SeekOrigin.Begin); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> target)
    {
        lock (_gate)
        {
            Ensure();
            int total = 0;
            while (!target.IsEmpty && _position < _length)
            {
                var plain = Load(_position / _chunk);
                var offset = (int)(_position % _chunk);
                var n = (int)Math.Min(target.Length, Math.Min(_chunk - offset, _length - _position));
                plain.AsSpan(offset, n).CopyTo(target);
                target = target[n..];
                _position += n;
                total += n;
            }
            return total;
        }
    }

    private byte[] Load(long index)
    {
        if (_cacheIndex0 == index) { _lastUsedSlot = 0; return _plain0; }
        if (_cacheIndex1 == index) { _lastUsedSlot = 1; return _plain1; }

        int slot = _cacheIndex0 == -1 ? 0 : _cacheIndex1 == -1 ? 1 : 1 - _lastUsedSlot;
        byte[] target;
        if (slot == 0) { _cacheIndex0 = -1; target = _plain0; }
        else { _cacheIndex1 = -1; target = _plain1; }

        var n = (int)Math.Min(_chunk, _length - checked(index * _chunk));
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[44];
        Span<byte> tag = stackalloc byte[ContainerFormat.TagSize];
        try
        {
            _source.Position = checked(128 + index * ((long)_chunk + ContainerFormat.TagSize));
            _source.ReadExactly(_cipher.AsSpan(0, n));
            _source.ReadExactly(tag);
            ContainerFormat.Block(_hash, index, n, nonce, aad);
            _aes.Decrypt(nonce, _cipher.AsSpan(0, n), tag, target.AsSpan(0, n), aad);
            if (slot == 0) _cacheIndex0 = index;
            else _cacheIndex1 = index;
            _lastUsedSlot = slot;
            Interlocked.Increment(ref _blocks);
            Interlocked.Add(ref _ciphertextBytesRead, n + ContainerFormat.TagSize);
            return target;
        }
        catch
        {
            _faulted = true;
            _cacheIndex0 = -1;
            _cacheIndex1 = -1;
            CryptographicOperations.ZeroMemory(_plain0);
            CryptographicOperations.ZeroMemory(_plain1);
            throw;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_gate)
        {
            Ensure();
            var p = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(_length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (p < 0) throw new IOException("不能跳转到文件起点之前。");
            return _position = p;
        }
    }

    public override void Flush() { lock (_gate) Ensure(); }
    public override void SetLength(long n) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _aes.Dispose();
                ArrayPool<byte>.Shared.Return(_plain0, true);
                ArrayPool<byte>.Shared.Return(_plain1, true);
                ArrayPool<byte>.Shared.Return(_cipher, true);
                if (!_leaveOpen) _source.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    private void Ensure()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted) throw new IOException("媒体读取失败，需重新打开。");
    }
}

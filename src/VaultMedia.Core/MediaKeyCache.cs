using System.Security.Cryptography;

namespace VaultMedia.Core;

/// <summary>
/// Bounded, session-scoped cache of unwrapped per-file content keys.
/// Must be bound to a single authenticated password session and disposed immediately on lock.
/// </summary>
public sealed class MediaKeyCache : IDisposable
{
    private sealed class Entry(long length, int chunk, byte[] key, LinkedListNode<string> node)
    {
        public long Length { get; } = length;
        public int Chunk { get; } = chunk;
        public byte[] Key { get; } = key;
        public LinkedListNode<string> Node { get; } = node;
    }

    private readonly object _gate = new();
    private readonly int _maxEntries;
    private readonly Dictionary<string, Entry> _entries;
    private readonly LinkedList<string> _order = new();
    private bool _disposed;

    public MediaKeyCache(int maxEntries = 512)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
        _entries = new Dictionary<string, Entry>(Math.Min(maxEntries, 64), StringComparer.Ordinal);
    }

    public int Count
    {
        get { lock (_gate) return _disposed ? 0 : _entries.Count; }
    }

    internal bool TryOpen(string headerHash, long fileLength, out long length, out int chunk, out AesGcm? aes)
    {
        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(headerHash, out var entry))
            {
                length = 0;
                chunk = 0;
                aes = null;
                return false;
            }
            if (ContainerFormat.EncodedLength(entry.Length, entry.Chunk) != fileLength)
                throw new InvalidDataException("加密文件长度不符。");
            _order.Remove(entry.Node);
            _order.AddFirst(entry.Node);
            length = entry.Length;
            chunk = entry.Chunk;
            aes = new AesGcm(entry.Key, 16);
            return true;
        }
    }

    internal bool ContainsValidHeader(string headerHash, long fileLength)
    {
        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(headerHash, out var entry)) return false;
            if (ContainerFormat.EncodedLength(entry.Length, entry.Chunk) != fileLength)
                throw new InvalidDataException("加密文件长度不符。");
            _order.Remove(entry.Node);
            _order.AddFirst(entry.Node);
            return true;
        }
    }

    internal void Store(string headerHash, long length, int chunk, ReadOnlySpan<byte> key)
    {
        lock (_gate)
        {
            if (_disposed || _entries.ContainsKey(headerHash)) return;
            while (_entries.Count >= _maxEntries && _order.Last is { } oldest)
            {
                _order.RemoveLast();
                if (_entries.Remove(oldest.Value, out var evicted))
                    CryptographicOperations.ZeroMemory(evicted.Key);
            }
            var copy = key.ToArray();
            var node = _order.AddFirst(headerHash);
            _entries[headerHash] = new Entry(length, chunk, copy, node);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                CryptographicOperations.ZeroMemory(entry.Key);
            _entries.Clear();
            _order.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _entries.Values)
                CryptographicOperations.ZeroMemory(entry.Key);
            _entries.Clear();
            _order.Clear();
        }
    }
}

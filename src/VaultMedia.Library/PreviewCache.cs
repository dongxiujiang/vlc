using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace VaultMedia.Library;

// Small BGRA thumbnails are encrypted at rest. Decoded pixels exist only for the visible list rows.
public sealed record MediaPreview(int Width, int Height, long DurationMs, string Kind, byte[] Pixels)
{
    public static MediaPreview Audio(long duration) => new(0, 0, duration, "audio", []);
}

public sealed class PreviewCache : IDisposable
{
    private const int MaximumPayload = 2 * 1024 * 1024;
    private const int BinaryHeaderSize = 25;
    private static ReadOnlySpan<byte> BinaryMagic => "VTB1"u8;

    private readonly string _folder;
    private readonly object _gate = new();
    private readonly AesGcm _aes;
    private bool _disposed;

    public PreviewCache(string folder, ReadOnlySpan<char> password)
    {
        _folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(_folder);
        var saltPath = Path.Combine(_folder, "cache.salt");
        byte[] salt;
        if (File.Exists(saltPath)) salt = File.ReadAllBytes(saltPath);
        else
        {
            salt = RandomNumberGenerator.GetBytes(16);
            try { using var output = new FileStream(saltPath, FileMode.CreateNew); output.Write(salt); }
            catch (IOException) { salt = File.ReadAllBytes(saltPath); }
        }
        if (salt.Length != 16) throw new InvalidDataException("缩略图缓存盐值无效。");
        Span<byte> key = stackalloc byte[32];
        try
        {
            VaultMedia.Core.PasswordKeyDerivation.Pbkdf2Sha256(password, salt, key, 600000);
            _aes = new AesGcm(key, 16);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public MediaPreview? Read(string fingerprint)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var path = CachePath(fingerprint);
            if (!File.Exists(path)) return null;
            byte[]? plain = null;
            try
            {
                var info = new FileInfo(path);
                if (info.Length < 28 || info.Length > MaximumPayload + 28) return null;
                var bytes = File.ReadAllBytes(path);
                plain = new byte[bytes.Length - 28];
                Span<byte> aad = stackalloc byte[64];
                Encoding.ASCII.GetBytes(fingerprint, aad);
                _aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, aad);
                return DecodeBinary(plain);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or CryptographicException) { return null; }
            finally { if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
        }
    }

    public void Write(string fingerprint, MediaPreview preview)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var plain = EncodeBinary(preview);
            var path = CachePath(fingerprint);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                if (plain.Length > MaximumPayload) throw new ArgumentException("预览图过大。");
                var bytes = new byte[plain.Length + 28];
                RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
                Span<byte> aad = stackalloc byte[64];
                Encoding.ASCII.GetBytes(fingerprint, aad);
                _aes.Encrypt(bytes.AsSpan(0, 12), plain, bytes.AsSpan(28), bytes.AsSpan(12, 16), aad);
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private static byte[] EncodeBinary(MediaPreview preview)
    {
        byte flags = preview.Kind == "audio" ? (byte)0 : (byte)1;
        ReadOnlySpan<byte> payload = preview.Pixels;
        byte[]? compressed = null;
        if (preview.Pixels.Length > 64)
        {
            using var buffer = new MemoryStream(preview.Pixels.Length / 2);
            using (var deflate = new DeflateStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                deflate.Write(preview.Pixels, 0, preview.Pixels.Length);
            if (buffer.Length < preview.Pixels.Length)
            {
                compressed = buffer.ToArray();
                payload = compressed;
                flags |= 2;
            }
        }
        var output = new byte[BinaryHeaderSize + payload.Length];
        BinaryMagic.CopyTo(output);
        output[4] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(5), preview.Width);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(9), preview.Height);
        BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(13), preview.DurationMs);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(21), preview.Pixels.Length);
        payload.CopyTo(output.AsSpan(BinaryHeaderSize));
        if (compressed is not null) CryptographicOperations.ZeroMemory(compressed);
        return output;
    }

    private static MediaPreview? DecodeBinary(byte[] plain)
    {
        if (plain.Length < BinaryHeaderSize || !plain.AsSpan(0, 4).SequenceEqual(BinaryMagic)) return null;
        byte flags = plain[4];
        bool isVideo = (flags & 1) != 0;
        bool compressed = (flags & 2) != 0;
        int width = BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(5));
        int height = BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(9));
        long duration = BinaryPrimitives.ReadInt64LittleEndian(plain.AsSpan(13));
        int expectedLength = BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(21));
        if (width < 0 || height < 0 || width > 640 || height > 360 || expectedLength != width * height * 4) return null;
        if (expectedLength == 0) return new(width, height, duration, isVideo ? "video" : "audio", []);
        byte[] pixels = new byte[expectedLength];
        if (!compressed)
        {
            if (plain.Length - BinaryHeaderSize != expectedLength) return null;
            plain.AsSpan(BinaryHeaderSize, expectedLength).CopyTo(pixels);
        }
        else
        {
            using var input = new MemoryStream(plain, BinaryHeaderSize, plain.Length - BinaryHeaderSize, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            int total = 0;
            while (total < expectedLength)
            {
                int read = deflate.Read(pixels, total, expectedLength - total);
                if (read == 0) return null;
                total += read;
            }
            if (deflate.ReadByte() != -1) return null;
        }
        return new(width, height, duration, isVideo ? "video" : "audio", pixels);
    }

    private string CachePath(string id)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid cache identity.");
        return Path.Combine(_folder, id.ToUpperInvariant() + ".vthumb");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _aes.Dispose();
        }
    }
}

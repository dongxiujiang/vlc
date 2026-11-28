using System.Buffers.Binary;
using System.Security.Cryptography;

namespace VaultMedia.Core;

internal static class ContainerFormat
{
    public const int HeaderSize = 128, TagSize = 16;
    public static ReadOnlySpan<byte> Magic => "VLTAV002"u8;
    public static void ValidateChunk(int n)
    {
        if (n < 65536 || n > 4194304 || (n & (n - 1)) != 0) throw new InvalidDataException("Invalid chunk size.");
    }
    public static long EncodedLength(long n, int chunk)
    {
        if (n < 0) throw new InvalidDataException("Invalid media length.");
        return checked(128 + n + (n / chunk + (n % chunk == 0 ? 0 : 1)) * 16);
    }
    public static byte[] Create(long length, int chunk, int iterations, ReadOnlySpan<char> password, ReadOnlySpan<byte> contentKey)
    {
        ValidateChunk(chunk); ValidateIterations(iterations);
        var h = new byte[128]; Magic.CopyTo(h);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(8), 2);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(12), 128);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(16), chunk);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(20), iterations);
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(24), length);
        RandomNumberGenerator.Fill(h.AsSpan(32, 44));
        Span<byte> key = stackalloc byte[32];
        try
        {
            PasswordKeyDerivation.Pbkdf2Sha256(password, h.AsSpan(32, 16), key, iterations);
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(h.AsSpan(64, 12), contentKey, h.AsSpan(76, 32), h.AsSpan(108, 16), h.AsSpan(0, 76));
            return h;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    public static (long Length, int Chunk, byte[] Key) Open(byte[] h, long fileLength, ReadOnlySpan<char> password)
    {
        if (h.Length != 128 || !h.AsSpan(0, 8).SequenceEqual(Magic) || BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(8)) != 2
            || BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(12)) != 128 || BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(124)) != 0)
            throw new InvalidDataException("不是支持的加密媒体，或文件头已损坏。");
        var chunk = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(16)); ValidateChunk(chunk);
        var iterations = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(20)); ValidateIterations(iterations);
        var length = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(24));
        if (EncodedLength(length, chunk) != fileLength) throw new InvalidDataException("加密文件长度不符。");
        Span<byte> wrapping = stackalloc byte[32]; var key = new byte[32];
        try
        {
            PasswordKeyDerivation.Pbkdf2Sha256(password, h.AsSpan(32, 16), wrapping, iterations);
            using var aes = new AesGcm(wrapping, 16);
            aes.Decrypt(h.AsSpan(64, 12), h.AsSpan(76, 32), h.AsSpan(108, 16), key, h.AsSpan(0, 76));
            return (length, chunk, key);
        }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
        finally { CryptographicOperations.ZeroMemory(wrapping); }
    }
    public static void Block(ReadOnlySpan<byte> hash, long index, int size, Span<byte> nonce, Span<byte> aad)
    {
        "DATA"u8.CopyTo(nonce); BinaryPrimitives.WriteInt64LittleEndian(nonce[4..], index);
        hash.CopyTo(aad); BinaryPrimitives.WriteInt64LittleEndian(aad[32..], index); BinaryPrimitives.WriteInt32LittleEndian(aad[40..], size);
    }
    private static void ValidateIterations(int n)
    { if (n < 100000 || n > 2000000) throw new InvalidDataException("Invalid password work factor."); }
}

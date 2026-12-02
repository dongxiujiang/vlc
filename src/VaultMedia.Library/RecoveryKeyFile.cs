using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace VaultMedia.Library;

// A portable bearer credential. The digest detects accidental damage, not forgery.
public static class RecoveryKeyFile
{
    private static ReadOnlySpan<byte> Magic => "VMDXKEY1"u8;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int Prefix = 12, Digest = 32, MaxBytes = 64 * 1024;

    public static void Write(Stream destination, char[] secret)
    {
        int length = Utf8.GetByteCount(secret);
        if (length is < 1 or > MaxBytes) throw new InvalidDataException("密钥长度无效。");
        var data = new byte[Prefix + length + Digest];
        try
        {
            Magic.CopyTo(data);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), length);
            Utf8.GetBytes(secret, data.AsSpan(Prefix, length));
            SHA256.HashData(data.AsSpan(0, Prefix + length), data.AsSpan(Prefix + length));
            destination.Write(data);
            destination.Flush();
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public static char[] Read(Stream source)
    {
        Span<byte> header = stackalloc byte[Prefix];
        source.ReadExactly(header);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        if (!header[..8].SequenceEqual(Magic) || length is < 1 or > MaxBytes)
            throw new InvalidDataException("请选择有效的 VaultMedia .dxkey 密钥文件。");
        var data = new byte[Prefix + length + Digest];
        try
        {
            header.CopyTo(data);
            source.ReadExactly(data.AsSpan(Prefix));
            Span<byte> hash = stackalloc byte[Digest];
            SHA256.HashData(data.AsSpan(0, Prefix + length), hash);
            if (source.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(hash, data.AsSpan(Prefix + length)))
                throw new InvalidDataException("密钥文件校验失败，请选择完整的备份。");
            return Utf8.GetChars(data, Prefix, length);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public static bool Matches(Stream source, char[] expected)
    {
        char[] read = Read(source);
        try { return read.AsSpan().SequenceEqual(expected); }
        finally { Array.Clear(read); }
    }
}

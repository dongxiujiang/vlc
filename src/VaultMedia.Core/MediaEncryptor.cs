using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
namespace VaultMedia.Core;

public sealed record EncryptionOptions(int ChunkSize = 1048576, int PasswordIterations = 600000);
public readonly record struct EncryptionProgress(long CompletedBytes, long TotalBytes);
public static class MediaEncryptor
{
    public static void EncryptFile(string sourcePath, string destinationPath, ReadOnlySpan<char> password,
        EncryptionOptions? options = null, IProgress<EncryptionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("输入输出不能是同一文件。");
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        EncryptStream(input, input.Length, destinationPath, password, options, progress, cancellationToken);
    }
    public static void EncryptStream(Stream source, long length, string destinationPath, ReadOnlySpan<char> password,
        EncryptionOptions? options = null, IProgress<EncryptionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var destination = Path.GetFullPath(destinationPath);
        if (!string.Equals(Path.GetExtension(destination), ".dx", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("输出需使用 .dx 后缀。");
        if (File.Exists(destination)) throw new IOException("目标已存在，不会覆盖。");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        bool created = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
            {
                created = true;
                EncryptTo(source, length, output, password, options, progress, cancellationToken);
                output.Flush(true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false);
        }
        finally { if (created && File.Exists(temporary)) File.Delete(temporary); }
    }

    public static long GetEncryptedLength(long length, int chunkSize = 1048576)
    {
        ContainerFormat.ValidateChunk(chunkSize);
        return ContainerFormat.EncodedLength(length, chunkSize);
    }

    // The caller owns both streams and publishes the destination only after a successful close.
    public static void EncryptTo(Stream source, long length, Stream output, ReadOnlySpan<char> password,
        EncryptionOptions? options = null, IProgress<EncryptionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (password.Length < 8) throw new ArgumentException("密码至少需要 8 个字符。");
        options ??= new(); ContainerFormat.ValidateChunk(options.ChunkSize);
        _ = ContainerFormat.EncodedLength(length, options.ChunkSize);
        var key = RandomNumberGenerator.GetBytes(32); byte[]? plain = null, cipher = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var header = ContainerFormat.Create(length, options.ChunkSize, options.PasswordIterations, password, key);
            var hash = SHA256.HashData(header);
            using var aes = new AesGcm(key, 16); CryptographicOperations.ZeroMemory(key);
            plain = ArrayPool<byte>.Shared.Rent(options.ChunkSize); cipher = ArrayPool<byte>.Shared.Rent(options.ChunkSize);
            var tag = new byte[ContainerFormat.TagSize];
            output.Write(header, 0, header.Length);
            Span<byte> nonce = stackalloc byte[12]; Span<byte> aad = stackalloc byte[44];
            long done = 0, index = 0; var timer = Stopwatch.StartNew(); progress?.Report(new(0, length));
            while (done < length)
            {
                cancellationToken.ThrowIfCancellationRequested(); var n = (int)Math.Min(options.ChunkSize, length - done);
                source.ReadExactly(plain.AsSpan(0, n)); ContainerFormat.Block(hash, index++, n, nonce, aad);
                aes.Encrypt(nonce, plain.AsSpan(0, n), cipher.AsSpan(0, n), tag, aad);
                output.Write(cipher, 0, n); output.Write(tag, 0, tag.Length); done += n;
                if (timer.ElapsedMilliseconds >= 100) { progress?.Report(new(done, length)); timer.Restart(); }
            }
            if (source.ReadByte() != -1) throw new IOException("输入长度发生变化。");
            cancellationToken.ThrowIfCancellationRequested();
            output.Flush();
            progress?.Report(new(length, length));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (plain is not null) ArrayPool<byte>.Shared.Return(plain, true);
            if (cipher is not null) ArrayPool<byte>.Shared.Return(cipher, true);
        }
    }
}

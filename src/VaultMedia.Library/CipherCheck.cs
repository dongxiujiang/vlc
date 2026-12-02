using System.Security.Cryptography;
using VaultMedia.Core;

namespace VaultMedia.Library;

public sealed record CipherCheck(MediaSource File, string Reason, string? HeaderHash, long Length)
{
    private const string DamagedContent = "内容校验失败";

    // Null means the current credential authenticated this header. An I/O error is never deletion evidence.
    public static CipherCheck? Inspect(MediaSource file, ReadOnlySpan<char> password, bool verifyContent = false, CancellationToken token = default)
    {
        using var stream = file.Open();
        long length = stream.Length;
        Span<byte> header = stackalloc byte[128];
        int used = stream.ReadAtLeast(header, header.Length, false);
        string reason;
        try
        {
            if (!verifyContent) { EncryptedMediaStream.AuthenticateHeader(stream, password); return null; }
            using var decoded = new EncryptedMediaStream(stream, password, leaveOpen: true);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                do { token.ThrowIfCancellationRequested(); } while (decoded.Read(buffer) != 0);
                return null;
            }
            catch (CryptographicException) { reason = DamagedContent; }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (CryptographicException) { reason = "当前密码未通过验证"; }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or OverflowException)
        { reason = "文件头或长度异常"; }
        return new(file, reason, Convert.ToHexString(SHA256.HashData(header[..used])), length);
    }

    public bool StillFails(ReadOnlySpan<char> password, CancellationToken token = default)
    {
        if (HeaderHash is null) return false;
        var check = Inspect(File, password, Reason == DamagedContent, token);
        return check?.HeaderHash == HeaderHash && check.Length == Length && check.Reason == Reason;
    }
}

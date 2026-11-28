using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace VaultMedia.Library;

// Small BGRA thumbnails are encrypted at rest. Decoded pixels exist only for the visible list rows.
public sealed record MediaPreview(int Width, int Height, long DurationMs, string Kind, byte[] Pixels)
{
    public static MediaPreview Audio(long duration) => new(0, 0, duration, "audio", []);
}

public sealed class PreviewCache : IDisposable
{
    private const int MaximumPayload = 2 * 1024 * 1024;
    private readonly string _folder; private readonly object _gate = new(); private readonly byte[] _key;
    private bool _disposed;
    public PreviewCache(string folder, ReadOnlySpan<char> password)
    {
        _folder = Path.GetFullPath(folder); Directory.CreateDirectory(_folder);
        var saltPath = Path.Combine(_folder, "cache.salt"); byte[] salt;
        if (File.Exists(saltPath)) salt = File.ReadAllBytes(saltPath);
        else
        {
            salt = RandomNumberGenerator.GetBytes(16);
            try { using var output = new FileStream(saltPath, FileMode.CreateNew); output.Write(salt); }
            catch (IOException) { salt = File.ReadAllBytes(saltPath); }
        }
        if (salt.Length != 16) throw new InvalidDataException("缩略图缓存盐值无效。");
        _key = new byte[32];
        VaultMedia.Core.PasswordKeyDerivation.Pbkdf2Sha256(password, salt, _key, 600000);
    }
    public MediaPreview? Read(string fingerprint)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var path = CachePath(fingerprint); if (!File.Exists(path)) return null;
            byte[]? plain = null;
            try
            {
                var info = new FileInfo(path); if (info.Length < 28 || info.Length > MaximumPayload + 28) return null;
                var bytes = File.ReadAllBytes(path); plain = new byte[bytes.Length - 28];
                using var aes = new AesGcm(_key, 16);
                aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, Encoding.ASCII.GetBytes(fingerprint));
                var result = JsonSerializer.Deserialize(plain, VaultMediaJsonContext.Default.MediaPreview);
                if (result is null || result.Width < 0 || result.Height < 0 || result.Width > 640 || result.Height > 360
                    || result.Pixels.Length != result.Width * result.Height * 4) return null;
                return result;
            }
            catch (Exception e) when (e is IOException or JsonException or CryptographicException) { return null; }
            finally { if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
        }
    }
    public void Write(string fingerprint, MediaPreview preview)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var plain = JsonSerializer.SerializeToUtf8Bytes(preview, VaultMediaJsonContext.Default.MediaPreview);
            var path = CachePath(fingerprint); var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
            try
            {
                if (plain.Length > MaximumPayload) throw new ArgumentException("预览图过大。");
                var bytes = new byte[plain.Length + 28]; RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
                using var aes = new AesGcm(_key, 16);
                aes.Encrypt(bytes.AsSpan(0, 12), plain, bytes.AsSpan(28), bytes.AsSpan(12, 16), Encoding.ASCII.GetBytes(fingerprint));
                File.WriteAllBytes(temporary, bytes); File.Move(temporary, path, true);
            }
            finally { CryptographicOperations.ZeroMemory(plain); if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
    private string CachePath(string id)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid cache identity.");
        return Path.Combine(_folder, id.ToUpperInvariant() + ".vthumb");
    }
    public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; CryptographicOperations.ZeroMemory(_key); } }
}

using System.Security.Cryptography;
namespace VaultMedia.Library;

public sealed record MediaSource(string Id, string DisplayName, long Size, Func<Stream> Open)
{
    public bool IsEncrypted { get; init; } = true;
    public string? ParentId { get; init; }
    public static MediaSource FromPath(string path)
    {
        var full = Path.GetFullPath(path); var info = new FileInfo(full);
        return new(full, info.Name, info.Length,
            () => new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.RandomAccess));
    }
    // File identity is bound to the authenticated, per-encryption-random header, not only the filename.
    public string Fingerprint()
    {
        using var input = Open();
        return Fingerprint(input);
    }
    public static string Fingerprint(Stream input)
    {
        Span<byte> header = stackalloc byte[128]; input.ReadExactly(header);
        if (!header[..8].SequenceEqual("VLTAV002"u8)) throw new InvalidDataException("不是加密媒体格式。");
        return Convert.ToHexString(SHA256.HashData(header));
    }
}

public static class FolderScanner
{
    public static IEnumerable<MediaSource> Scan(string folder, bool recursive, CancellationToken token = default)
    {
        var root = Path.GetFullPath(folder);
        var options = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in Directory.EnumerateFiles(root, "*", options))
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(Path.GetExtension(path), ".dx", StringComparison.OrdinalIgnoreCase)) continue;
            MediaSource? source = null;
            try { source = MediaSource.FromPath(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (source is not null) yield return source;
        }
    }
}

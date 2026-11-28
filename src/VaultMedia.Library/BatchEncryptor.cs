using VaultMedia.Core;
namespace VaultMedia.Library;

public readonly record struct BatchProgress(int Index, int Count, string Name, long CompletedBytes, long TotalBytes);
public sealed record BatchItemResult(string InputId, string? OutputPath, string? Error);

public static class BatchEncryptor
{
    public static async Task<IReadOnlyList<BatchItemResult>> RunAsync(IReadOnlyList<MediaSource> inputs, string outputFolder,
        ReadOnlyMemory<char> password, IProgress<BatchProgress>? progress = null, CancellationToken cancellationToken = default,
        EncryptionOptions? options = null)
    {
        if (password.Length < 8) throw new ArgumentException("密码至少需要 8 个字符。");
        Directory.CreateDirectory(outputFolder);
        return await Task.Run(() =>
        {
            var results = new List<BatchItemResult>();
            for (int index = 0; index < inputs.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested(); var source = inputs[index];
                var output = AvailablePath(outputFolder, source.DisplayName);
                var report = new InlineProgress(p => progress?.Report(new(index + 1, inputs.Count, source.DisplayName, p.CompletedBytes, p.TotalBytes)));
                try
                {
                    long size = source.Size;
                    if (size < 0)
                    {
                        using var probe = source.Open();
                        size = probe.CanSeek ? probe.Length : CountBytes(probe, cancellationToken);
                    }
                    using var stream = source.Open();
                    MediaEncryptor.EncryptStream(stream, size, output, password.Span, options, report, cancellationToken);
                    results.Add(new(source.Id, output, null));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.Cryptography.CryptographicException)
                { results.Add(new(source.Id, null, e.Message)); }
            }
            return (IReadOnlyList<BatchItemResult>)results;
        }, cancellationToken);
    }
    private static long CountBytes(Stream input, CancellationToken token)
    {
        var buffer = new byte[65536];
        long size = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, buffer.Length);
                if (count == 0) return size;
                size = checked(size + count);
            }
        }
        finally { Array.Clear(buffer); }
    }
    private static string AvailablePath(string directory, string name)
    {
        var cleaned = new string(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        cleaned = Path.GetFileNameWithoutExtension(cleaned).TrimEnd(' ', '.');
        if (cleaned.Length == 0) cleaned = "media";
        if (cleaned.Length > 160) cleaned = cleaned[..160];
        for (int i = 0; ; i++)
        {
            var candidate = Path.Combine(directory, cleaned + (i == 0 ? "" : $" ({i})") + ".dx");
            if (!File.Exists(candidate)) return candidate;
        }
    }
    private sealed class InlineProgress(Action<EncryptionProgress> callback) : IProgress<EncryptionProgress>
    { public void Report(EncryptionProgress value) => callback(value); }
}

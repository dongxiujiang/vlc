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
                    using var stream = source.Open();
                    MediaEncryptor.EncryptStream(stream, source.Size, output, password.Span, options, report, cancellationToken);
                    results.Add(new(source.Id, output, null));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.Cryptography.CryptographicException)
                { results.Add(new(source.Id, null, e.Message)); }
            }
            return (IReadOnlyList<BatchItemResult>)results;
        }, cancellationToken);
    }
    private static string AvailablePath(string directory, string name)
    {
        var cleaned = new string(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        if (cleaned.Length == 0) cleaned = "media";
        if (cleaned.Length > 160) cleaned = cleaned[..160];
        for (int i = 0; ; i++)
        {
            var candidate = Path.Combine(directory, cleaned + (i == 0 ? "" : $" ({i})") + ".vmedia");
            if (!File.Exists(candidate)) return candidate;
        }
    }
    private sealed class InlineProgress(Action<EncryptionProgress> callback) : IProgress<EncryptionProgress>
    { public void Report(EncryptionProgress value) => callback(value); }
}

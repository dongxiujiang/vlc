using VaultMedia.Core;
namespace VaultMedia.Library;

public readonly record struct BatchProgress(int Index, int Count, string Name, long CompletedBytes, long TotalBytes);
public sealed record BatchItemResult(string InputId, string? OutputPath, string? Error);

public static class BatchEncryptor
{
    public static async Task<IReadOnlyList<BatchItemResult>> RunAsync(IReadOnlyList<MediaSource> inputs, string outputFolder,
        ReadOnlyMemory<char> password, IProgress<BatchProgress>? progress = null, CancellationToken cancellationToken = default,
        EncryptionOptions? options = null, int maxWorkers = 1)
    {
        if (password.Length < 8) throw new ArgumentException("密码至少需要 8 个字符。");
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWorkers, 1);
        Directory.CreateDirectory(outputFolder);
        var results = new BatchItemResult?[inputs.Count];
        if (maxWorkers == 1 || inputs.Count <= 1)
        {
            return await Task.Run(() =>
            {
                for (int index = 0; index < inputs.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var source = inputs[index];
                    var output = AvailablePath(outputFolder, source.DisplayName);
                    var report = new InlineProgress(p => progress?.Report(new(index + 1, inputs.Count, source.DisplayName, p.CompletedBytes, p.TotalBytes)));
                    results[index] = EncryptSingle(source, output, password.Span, options, report, cancellationToken);
                }
                return (IReadOnlyList<BatchItemResult>)results!;
            }, cancellationToken);
        }

        var pathGate = new object();
        var reserved = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        int completedCount = 0;
        var rootDrive = Path.GetPathRoot(Path.GetFullPath(outputFolder));
        long? AvailableSpace(MediaSource _)
        {
            if (string.IsNullOrEmpty(rootDrive)) return null;
            try { return new DriveInfo(rootDrive).AvailableFreeSpace; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        }

        await FileBatchScheduler.RunAsync(inputs, Math.Min(maxWorkers, inputs.Count), AvailableSpace, async index =>
        {
            var source = inputs[index];
            string output;
            lock (pathGate)
            {
                output = AvailablePath(outputFolder, source.DisplayName, reserved);
                reserved.Add(output);
            }
            var report = new InlineProgress(p =>
            {
                int done = Volatile.Read(ref completedCount);
                progress?.Report(new(Math.Min(inputs.Count, done + 1), inputs.Count, source.DisplayName, p.CompletedBytes, p.TotalBytes));
            });
            results[index] = await Task.Run(() => EncryptSingle(source, output, password.Span, options, report, cancellationToken), cancellationToken);
            Interlocked.Increment(ref completedCount);
            return true;
        }, cancellationToken);
        return Array.ConvertAll(results, r => r!);
    }

    private static BatchItemResult EncryptSingle(MediaSource source, string output, ReadOnlySpan<char> password,
        EncryptionOptions? options, IProgress<EncryptionProgress>? report, CancellationToken cancellationToken)
    {
        try
        {
            long size = GetSourceLength(source, cancellationToken);
            using var stream = source.Open();
            MediaEncryptor.EncryptStream(stream, size, output, password, options, report, cancellationToken);
            return new(source.Id, output, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.Cryptography.CryptographicException)
        { return new(source.Id, null, e.Message); }
    }
    public static void VerifyAndDeleteOriginal(MediaSource original, MediaSource saved, ReadOnlySpan<char> secret,
        Action<MediaSource> delete, CancellationToken token, IProgress<EncryptionProgress>? progress = null)
    {
        if (original.IsEncrypted || !saved.IsEncrypted || original.Id == saved.Id)
            throw new IOException("无法确认源文件身份。");
        token.ThrowIfCancellationRequested();
        // Reopen the final document, authenticate every encrypted chunk and compare to the current original.
        using (var decoded = new EncryptedMediaStream(saved.Open(), secret))
        using (var source = original.Open())
        {
            const int verificationBufferSize = 256 * 1024;
            var actual = System.Buffers.ArrayPool<byte>.Shared.Rent(verificationBufferSize);
            var expected = System.Buffers.ArrayPool<byte>.Shared.Rent(verificationBufferSize);
            try
            {
                int count;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while ((count = decoded.Read(actual.AsSpan(0, verificationBufferSize))) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (source.ReadAtLeast(expected.AsSpan(0, count), count, false) != count ||
                        !actual.AsSpan(0, count).SequenceEqual(expected.AsSpan(0, count)))
                        throw new IOException("副本与当前源文件内容不同，已保留源文件。");
                    if (progress is not null && timer.ElapsedMilliseconds >= 200)
                    {
                        progress.Report(new(decoded.Position, decoded.Length));
                        timer.Restart();
                    }
                }
                if (source.ReadByte() != -1) throw new IOException("源文件已变化，已保留源文件。");
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(actual, clearArray: true);
                System.Buffers.ArrayPool<byte>.Shared.Return(expected, clearArray: true);
            }
        }
        token.ThrowIfCancellationRequested();
        delete(original);
    }

    public static MediaSource ChangeFilePassword(MediaSource original, char[] current, char[] replacement,
        Func<MediaSource, MediaSource> writeCopy, Action<MediaSource> prepareCommit, Action<MediaSource> delete, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!original.IsEncrypted || replacement.Length < 8 || current.AsSpan().SequenceEqual(replacement))
            throw new ArgumentException("请选择密文并输入不同的新密码（至少 8 个字符）。");
        long length;
        using (var decoded = new EncryptedMediaStream(original.Open(), current)) length = decoded.Length;
        var plain = new MediaSource(original.Id, original.DisplayName, length,
            () => new EncryptedMediaStream(original.Open(), current)) { IsEncrypted = false };
        var updated = writeCopy(plain);
        if (updated.Id == original.Id) throw new IOException("新旧文件必须独立保存。");
        bool deletingOriginal = false;
        try
        {
            VerifyAndDeleteOriginal(plain, updated, replacement, _ =>
            {
                prepareCommit(updated);
                token.ThrowIfCancellationRequested();
                deletingOriginal = true;
                delete(original);
            }, token);
            return updated;
        }
        catch
        {
            // A provider may have committed a deletion before reporting an error.
            if (!deletingOriginal) delete(updated);
            throw;
        }
    }

    public static long GetSourceLength(MediaSource source, CancellationToken token)
    {
        if (source.Size >= 0) return source.Size;
        using var input = source.Open();
        if (input.CanSeek) return input.Length;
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
    public static string EncryptedName(string name)
    {
        var cleaned = new string(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        cleaned = Path.GetFileNameWithoutExtension(cleaned).TrimEnd(' ', '.');
        if (cleaned.Length == 0) cleaned = "media";
        if (cleaned.Length > 160) cleaned = cleaned[..160];
        return cleaned + ".dx";
    }

    private static string AvailablePath(string directory, string name, HashSet<string>? reserved = null)
    {
        string cleaned = Path.GetFileNameWithoutExtension(EncryptedName(name));
        for (int i = 0; ; i++)
        {
            var candidate = Path.Combine(directory, cleaned + (i == 0 ? "" : $" ({i})") + ".dx");
            if (!File.Exists(candidate) && (reserved is null || !reserved.Contains(candidate))) return candidate;
        }
    }
    private sealed class InlineProgress(Action<EncryptionProgress> callback) : IProgress<EncryptionProgress>
    { public void Report(EncryptionProgress value) => callback(value); }
}

using VaultMedia.Core;

namespace VaultMedia.Library;

public static class FileBatchScheduler
{
    // A slot stays occupied through verification and optional deletion. A false result
    // stops new work; tasks already holding a slot are always joined before returning.
    public static async Task RunAsync(IReadOnlyList<MediaSource> files, int maxWorkers,
        Func<MediaSource, long?> availableBytes, Func<int, Task<bool>> process, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWorkers, 1);
        var active = new List<(Task<bool> Task, long? Size)>();
        int next = 0;
        bool stopped = false;
        try
        {
            while (active.Count > 0 || (!stopped && next < files.Count))
            {
                while (!stopped && next < files.Count && active.Count < maxWorkers)
                {
                    token.ThrowIfCancellationRequested();
                    var file = files[next];
                    long? size = file.Size < 0 ? null : MediaEncryptor.GetEncryptedLength(file.Size);
                    if (active.Count > 0 && (size is null || active.Any(job => job.Size is null))) break;
                    // Conservatively reserve the full output of each active file. With one
                    // file's worth of free space, the next file waits for verified deletion.
                    if (active.Count > 0 && availableBytes(file) is long free &&
                        size > free - active.Sum(job => job.Size.GetValueOrDefault())) break;
                    active.Add((process(next++), size));
                }
                var finished = await Task.WhenAny(active.Select(job => job.Task));
                active.RemoveAt(active.FindIndex(job => job.Task == finished));
                if (!await finished) stopped = true;
            }
            token.ThrowIfCancellationRequested();
        }
        finally { await Task.WhenAll(active.Select(job => job.Task)); }
    }
}

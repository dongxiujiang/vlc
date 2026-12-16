using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using VaultMedia.Core;
using VaultMedia.Library;
namespace VaultMedia.Playback;

/// <summary>One low-resolution decoder at a time. Playback continues using its native GPU view.</summary>
public sealed class PreviewService(LibVLC engine, PreviewCache cache, MediaKeyCache? keyCache = null)
{
    private readonly SemaphoreSlim _worker = new(1);
    private const int Width = 256, Height = 144;

    public async Task<MediaPreview> GetAsync(MediaSource source, ReadOnlyMemory<char> password, CancellationToken token)
    {
        await _worker.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var id = await Task.Run(source.Fingerprint, token);
            var existing = cache.Read(id); if (existing is not null) return existing;
            var preview = await DecodeAsync(source, password, token);
            token.ThrowIfCancellationRequested(); cache.Write(id, preview); return preview;
        }
        finally { _worker.Release(); }
    }

    private async Task<MediaPreview> DecodeAsync(MediaSource source, ReadOnlyMemory<char> password, CancellationToken token)
    {
        using var stream = await Task.Run(() => new EncryptedMediaStream(source.Open(), password.Span, keyCache: keyCache), token);
        using var input = new EncryptedMediaInput(stream); using var media = new Media(engine, input);
        media.AddOption(":no-audio"); media.AddOption(":no-spu"); media.AddOption(":avcodec-hw=none");
        using var player = new MediaPlayer(engine);
        var pixels = Marshal.AllocHGlobal(Width * Height * 4);
        var capture = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameGate = new object(); int copied = 0;
        MediaPlayer.LibVLCVideoLockCb lockFrame = (_, planes) => { Monitor.Enter(frameGate); Marshal.WriteIntPtr(planes, pixels); return 0; };
        MediaPlayer.LibVLCVideoUnlockCb unlockFrame = (_, _, _) => Monitor.Exit(frameGate);
        MediaPlayer.LibVLCVideoDisplayCb display = (_, _) =>
        {
            if (Interlocked.CompareExchange(ref copied, 1, 0) != 0) return;
            lock (frameGate)
            {
                var bytes = new byte[Width * Height * 4]; Marshal.Copy(pixels, bytes, 0, bytes.Length);
                for (int i = 3; i < bytes.Length; i += 4) bytes[i] = 255;
                capture.TrySetResult(bytes);
            }
        };
        player.SetVideoFormat("RV32", Width, Height, Width * 4); player.SetVideoCallbacks(lockFrame, unlockFrame, display);
        player.Playing += (_, _) => started.TrySetResult();
        player.EncounteredError += (_, _) => { var error = new IOException("无法读取预览图。"); started.TrySetException(error); capture.TrySetException(error); };
        try
        {
            if (!player.Play(media)) throw new IOException("无法开始读取预览。");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
            if (media.Tracks.Length > 0 && media.Tracks.All(t => t.TrackType != TrackType.Video)) return MediaPreview.Audio(player.Length);
            var bytes = await capture.Task.WaitAsync(TimeSpan.FromSeconds(8), token);
            return new(Width, Height, Math.Max(0, player.Length), "video", bytes);
        }
        finally
        {
            input.RequestStop(); await Task.Run(player.Stop);
            // Stop joins VLC threads before the callback buffer/delegates are released.
            Marshal.FreeHGlobal(pixels); GC.KeepAlive(lockFrame); GC.KeepAlive(unlockFrame); GC.KeepAlive(display);
        }
    }
}

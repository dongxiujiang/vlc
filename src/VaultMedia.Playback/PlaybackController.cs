using LibVLCSharp.Shared;
using VaultMedia.Core;
using VaultMedia.Library;
namespace VaultMedia.Playback;

public sealed class PlaybackController : IAsyncDisposable
{
    private readonly LibVLC _vlc; private readonly SemaphoreSlim _gate = new(1);
    private Media? _media; private EncryptedMediaInput? _input;
    public MediaPlayer Player { get; }
    public PlaybackPreferences Preferences { get; set; } = new();
    public Exception? InputError => _input?.LastError;
    public bool HasMedia => _media is not null;
    public PlaybackController(LibVLC engine) { _vlc = engine; Player = new(engine) { EnableHardwareDecoding = true }; }

    public async Task PlayAsync(MediaSource source, ReadOnlyMemory<char> password, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            var stream = await Task.Run(() => new EncryptedMediaStream(source.Open(), password.Span), token);
            try { token.ThrowIfCancellationRequested(); await StopInside(); }
            catch { stream.Dispose(); throw; }
            _input = new(stream); _media = new(_vlc, _input); _media.AddOption(":no-metadata-network-access");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Playing(object? s, EventArgs e) => started.TrySetResult();
            void Error(object? s, EventArgs e) => started.TrySetException(new IOException("播放引擎无法解码该媒体。"));
            Player.Playing += Playing; Player.EncounteredError += Error;
            try
            {
                if (!Player.Play(_media)) throw new IOException("无法开始播放。");
                await started.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                if (Player.SetRate(Preferences.Validate().Rate) != 0) throw new IOException("该媒体不支持所选倍速。");
            }
            catch { await StopInside(); throw; }
            finally { Player.Playing -= Playing; Player.EncounteredError -= Error; }
        }
        finally { _gate.Release(); }
    }
    public bool SetRate(float rate)
    {
        if (!PlaybackPreferences.Rates.Contains(rate)) return false;
        if (HasMedia && Player.SetRate(rate) != 0) return false;
        Preferences = Preferences with { Rate = rate }; return true;
    }
    public void Skip(int direction)
    { if (HasMedia && Player.IsSeekable) Player.Time = Preferences.SeekTarget(Player.Time, Player.Length, direction); }
    public void Pause() { if (HasMedia) Player.Pause(); }
    public async Task StopAsync() { await _gate.WaitAsync(); try { await StopInside(); } finally { _gate.Release(); } }
    private async Task StopInside()
    {
        _input?.RequestStop(); await Task.Run(Player.Stop); Player.Media = null;
        _media?.Dispose(); _media = null; _input?.Dispose(); _input = null;
    }
    public async ValueTask DisposeAsync() { await StopAsync(); Player.Dispose(); _gate.Dispose(); }
}

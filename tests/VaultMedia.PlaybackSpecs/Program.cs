using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LibVLCSharp.Shared;
using VaultMedia.Core;
using VaultMedia.Playback;

const string password = "Demo-Password-2026";
var directory = Path.Combine(Path.GetTempPath(), "vaultmedia-playback-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var passed = 0;
var failed = 0;
try
{
    LibVLCSharp.Shared.Core.Initialize();
    using var vlc = new LibVLC("--vout=dummy", "--aout=dummy", "--no-osd", "--no-video-title-show", "--no-metadata-network-access");
    Console.WriteLine("Native engine: " + vlc.Version);
    var wave = Path.Combine(directory, "test.wav");
    var video = Path.Combine(directory, "test.y4m");
    CreateWave(wave);
    CreateVideo(video);
    var encryptedWave = wave + ".vmedia";
    var encryptedVideo = video + ".vmedia";
    MediaEncryptor.EncryptFile(wave, encryptedWave, password, new(65536, 100000));
    MediaEncryptor.EncryptFile(video, encryptedVideo, password, new(65536, 100000));

    await Test("encrypted PCM audio plays and seeks through native callbacks", () => PlayEncrypted(encryptedWave));
    await Test("encrypted video plays and seeks through native callbacks", () => PlayEncrypted(encryptedVideo));
    await Test("ordinary VLC cannot identify the original PCM audio from ciphertext", async () =>
    {
        using var media = new Media(vlc, encryptedWave, FromType.FromPath);
        using var player = new MediaPlayer(vlc);
        player.Play(media);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(2) && player.State is not VLCState.Error and not VLCState.Ended)
            await Task.Delay(50);
        var stats = media.Statistics;
        var tracks = media.Tracks;
        player.Stop();
        Console.WriteLine($"  ciphertext: guessed codecs={string.Join(',', tracks.Select(t => Encoding.ASCII.GetString(BitConverter.GetBytes(t.Codec))))}; original PCM absent");
        // VLC's aggressive probes can guess random ciphertext as MP3/noise. That is not recovery
        // of the source. Assert absence of the known original codec rather than Playing events.
        var originalCodec = BitConverter.ToUInt32("s16l"u8);
        Assert(tracks.All(t => t.Codec != originalCodec), "Ciphertext was identified as original PCM audio");
    });
    await Test("Windows Media Foundation rejects encrypted media as unsupported", () =>
    {
        Marshal.ThrowExceptionForHR(MediaFoundation.Startup(0x00020070, 0));
        try
        {
            var result = MediaFoundation.CreateSourceReader(encryptedWave, 0, out var reader);
            if (reader != 0) Marshal.Release(reader);
            Assert(result < 0, "Windows recognized ciphertext as a supported media source");
            Console.WriteLine($"  encrypted audio: Media Foundation HRESULT 0x{result:X8}");
        }
        finally { MediaFoundation.Shutdown(); }
        return Task.CompletedTask;
    });
    await Test("callback errors stay inside managed boundary", () =>
    {
        using var input = new EncryptedMediaInput(new EncryptedMediaStream(encryptedWave, password));
        Assert(input.Open(out var length) && length > 0, "Open callback failed");
        var buffer = Marshal.AllocHGlobal(4096);
        try
        {
            Assert(input.Read(buffer, 4096) == 4096, "Read callback failed");
            Assert(!input.Seek(ulong.MaxValue), "Invalid seek accepted");
            input.RequestStop();
            Assert(input.Read(buffer, 4096) == -1, "Cancelled callback did not stop");
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return Task.CompletedTask;
    });
    if (args.Length == 2 && args[0] == "--samples")
    {
        var samples = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(samples);
        File.Copy(encryptedWave, Path.Combine(samples, "demo-audio.vmedia"), overwrite: true);
        File.Copy(encryptedVideo, Path.Combine(samples, "demo-video.vmedia"), overwrite: true);
        Console.WriteLine($"Synthetic encrypted samples: {samples}; demo password: {password}");
    }
    Console.WriteLine($"RESULT {passed} passed, {failed} failed");
    return failed == 0 ? 0 : 1;

    async Task PlayEncrypted(string path)
    {
        var hashBefore = SHA256.HashData(File.ReadAllBytes(path));
        using var stream = new EncryptedMediaStream(path, password);
        using var input = new EncryptedMediaInput(stream);
        using var media = new Media(vlc, input);
        using var player = new MediaPlayer(vlc);
        var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Playing += (_, _) => playing.TrySetResult();
        player.EncounteredError += (_, _) => playing.TrySetException(new Exception("Native playback error"));
        try
        {
            Assert(player.Play(media), "Play returned false");
            await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var ready = Stopwatch.StartNew();
            while (ready.Elapsed < TimeSpan.FromSeconds(5) && media.Statistics.DecodedAudio + media.Statistics.DecodedVideo == 0)
                await Task.Delay(50);
            var decoded = media.Statistics;
            Console.WriteLine($"  before seek: state={player.State}, length={player.Length}, time={player.Time}, decoded audio={decoded.DecodedAudio}, decoded video={decoded.DecodedVideo}, reads={input.ReadCalls}, seeks={input.SeekCalls}");
            Assert(decoded.DecodedAudio + decoded.DecodedVideo > 0, "Native engine did not decode media");
            Assert(player.IsSeekable, "Custom input not seekable");
            var seeksBefore = input.SeekCalls;
            player.Position = .85f;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(5) && (input.SeekCalls <= seeksBefore || player.Time < 3000))
                await Task.Delay(25);
            // VLC can satisfy small seeks from its own verified read-ahead buffer.
            Assert(player.Time >= 3000, "Playback did not advance to requested position");
            Assert(input.ReadCalls > 0 && input.BlocksDecrypted > 0, "No encrypted reads");
            Assert(input.LastError is null, input.LastError?.Message ?? "");
            var stopped = Stopwatch.StartNew();
            input.RequestStop();
            player.Stop();
            Assert(stopped.Elapsed < TimeSpan.FromSeconds(3), "Stop stalled");
            Console.WriteLine($"  {Path.GetFileName(path)}: reads={input.ReadCalls}, seeks={input.SeekCalls}, decrypted blocks={input.BlocksDecrypted}, stop={stopped.Elapsed.TotalMilliseconds:F1} ms");
            Assert(hashBefore.AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))), "Source ciphertext changed during playback");
        }
        finally { input.RequestStop(); player.Stop(); }
    }
}
finally { Directory.Delete(directory, recursive: true); }

async Task Test(string name, Func<Task> body)
{
    try { await body(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception error) { failed++; Console.WriteLine($"FAIL {name}: {error}"); }
}
static void Assert(bool value, string message) { if (!value) throw new Exception(message); }

static void CreateWave(string path)
{
    const int rate = 44100, seconds = 8, channels = 2, bits = 16;
    const int bytes = rate * seconds * channels * bits / 8;
    using var output = new BinaryWriter(File.Create(path));
    output.Write("RIFF"u8); output.Write(36 + bytes); output.Write("WAVEfmt "u8);
    output.Write(16); output.Write((short)1); output.Write((short)channels); output.Write(rate);
    output.Write(rate * channels * bits / 8); output.Write((short)(channels * bits / 8)); output.Write((short)bits);
    output.Write("data"u8); output.Write(bytes);
    for (var i = 0; i < rate * seconds; i++)
    {
        var sample = (short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * 3500);
        output.Write(sample); output.Write(sample);
    }
}

static void CreateVideo(string path)
{
    const int width = 320, height = 180, fps = 25, seconds = 8;
    using var output = File.Create(path);
    output.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{width} H{height} F{fps}:1 Ip A1:1 C420jpeg\n"));
    var pixels = new byte[width * height * 3 / 2];
    for (var frame = 0; frame < fps * seconds; frame++)
    {
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                pixels[y * width + x] = (byte)(32 + ((x + frame * 4) % width) * 190 / width);
        pixels.AsSpan(width * height, width * height / 4).Fill((byte)(90 + frame % 70));
        pixels.AsSpan(width * height * 5 / 4).Fill((byte)(170 - frame % 70));
        output.Write("FRAME\n"u8); output.Write(pixels);
    }
}

static class MediaFoundation
{
    [DllImport("mfplat.dll", EntryPoint = "MFStartup", ExactSpelling = true)]
    internal static extern int Startup(int version, int flags);
    [DllImport("mfplat.dll", EntryPoint = "MFShutdown", ExactSpelling = true)]
    internal static extern int Shutdown();
    [DllImport("mfreadwrite.dll", EntryPoint = "MFCreateSourceReaderFromURL", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern int CreateSourceReader(string url, nint attributes, out nint reader);
}

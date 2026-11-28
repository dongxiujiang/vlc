using System.Diagnostics;
using System.Security.Cryptography;
using LibVLCSharp.Shared;
using VaultMedia.Core;
using VaultMedia.Library;
using VaultMedia.Playback;

if (args.Length < 1) { Console.Error.WriteLine("Usage: NativeSpecs <synthetic-media-path> [libvlc-directory]"); return 2; }
var root = Path.Combine(Path.GetTempPath(), "vaultmedia-native-v02-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
const string password = "Native-test-password-2026"; int passed = 0, failed = 0;
try
{
    LibVLCSharp.Shared.Core.Initialize(!OperatingSystem.IsLinux() && args.Length > 1 ? args[1] : null);
    using var engine = new LibVLC("--vout=dummy", "--aout=dummy", "--no-osd", "--no-video-title-show", "--no-metadata-network-access");
    var encrypted = Path.Combine(root, "test.dx"); MediaEncryptor.EncryptFile(args[0], encrypted, password);
    var source = MediaSource.FromPath(encrypted); var hash = SHA256.HashData(File.ReadAllBytes(encrypted));
    await Test("native VLC plays encrypted H.264/AAC and applies playback rate", async () =>
    {
        await using var controller = new PlaybackController(engine);
        // A dummy video output has no GPU surface; exercise software decoding here.
        // Hardware decoding must be checked with the real platform VideoView.
        controller.Player.EnableHardwareDecoding = false;
        await controller.PlayAsync(source, password.AsMemory());
        foreach (var rate in PlaybackPreferences.Rates) Assert(controller.SetRate(rate), "VLC rejected rate " + rate);
        Assert(controller.SetRate(2f) && Math.Abs(controller.Player.Rate - 2f) < .01f, "rate not applied");
        await Until(() => controller.Player.Time > 200, TimeSpan.FromSeconds(5));
        var start = controller.Player.Time; await Task.Delay(1000); var advance = controller.Player.Time - start;
        Assert(advance > 1200, "2x speed did not advance playback fast enough: " + advance);
        using var current = controller.Player.Media;
        Assert(current is not null && current.Statistics.DecodedVideo > 0 && current.Statistics.DecodedAudio > 0, "audio/video were not both decoded");
        Console.WriteLine($"  2x playback advanced {advance} ms in 1000 ms wall time");
        Assert(controller.InputError is null, "decrypt callback failed");
        await controller.StopAsync();
    });
    await Test("native seeks honor 5/10/15 second forward/backward settings", async () =>
    {
        await using var controller = new PlaybackController(engine); controller.Player.EnableHardwareDecoding = false; await controller.PlayAsync(source, password.AsMemory()); controller.Player.SetPause(true);
        foreach (var step in PlaybackPreferences.SeekSteps)
        {
            controller.Preferences = new() { SeekSeconds = step };
            controller.Player.Time = 16000; await Until(() => Math.Abs(controller.Player.Time - 16000) < 300, TimeSpan.FromSeconds(4));
            controller.Skip(-1); var expected = 16000 - step * 1000;
            await Until(() => Math.Abs(controller.Player.Time - expected) < 350, TimeSpan.FromSeconds(4));
            controller.Skip(1); await Until(() => Math.Abs(controller.Player.Time - 16000) < 450, TimeSpan.FromSeconds(4));
        }
    });
    foreach (var file in new[] { MediaSource.FromPath(args[0]) with { IsEncrypted = false }, source })
    {
        await Test($"reopens {(file.IsEncrypted ? "encrypted" : "plain")} media at the selected time after EOF", async () =>
        {
            await using var controller = new PlaybackController(engine);
            controller.Player.EnableHardwareDecoding = false;
            await controller.PlayAsync(file, password.AsMemory());
            await Until(() => controller.Player.IsSeekable && controller.Player.Length > 0, TimeSpan.FromSeconds(5));
            var length = controller.Player.Length;
            controller.Player.Time = length - 1400;
            await Until(() => controller.Player.State == VLCState.Ended, TimeSpan.FromSeconds(7));
            long target = length / 3;
            await controller.PlayAsync(file, password.AsMemory(), startTimeMs: target);
            await Until(() => controller.Player.Time >= target && controller.Player.Time < target + 2000, TimeSpan.FromSeconds(3));
            var resumed = controller.Player.Time;
            await Until(() => controller.Player.Time > resumed + 500, TimeSpan.FromSeconds(3));
            Assert(controller.Player.IsPlaying && controller.InputError is null, "replay failed to advance");
        });
    }
    await Test("thumbnail decodes to memory and encrypted cache serves the next request", async () =>
    {
        using var cache = new PreviewCache(Path.Combine(root, "previews"), password); var previews = new PreviewService(engine, cache);
        var watch = Stopwatch.StartNew(); var first = await previews.GetAsync(source, password.AsMemory(), CancellationToken.None);
        Assert(first.Kind == "video" && first.Width > 0 && first.Pixels.Length == first.Width * first.Height * 4, "thumbnail missing");
        Assert(first.Pixels.Where((_, i) => i % 4 != 3).Distinct().Count() > 10, "thumbnail blank");
        Console.WriteLine($"  first thumbnail: {first.Width}x{first.Height}, {watch.Elapsed.TotalMilliseconds:F1} ms");
        watch.Restart(); var second = await previews.GetAsync(source, password.AsMemory(), CancellationToken.None);
        Assert(first.Pixels.AsSpan().SequenceEqual(second.Pixels), "cached preview differs");
        Console.WriteLine($"  encrypted cache hit: {watch.Elapsed.TotalMilliseconds:F1} ms");
        Assert(Directory.GetFiles(root, "*.png", SearchOption.AllDirectories).Length == 0 && Directory.GetFiles(root, "*.jpg", SearchOption.AllDirectories).Length == 0, "plaintext preview created");
    });
    await Test("cancelled thumbnail request releases the worker for later requests", async () =>
    {
        using var cache = new PreviewCache(Path.Combine(root, "cancel-preview"), password); var service = new PreviewService(engine, cache);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        try { await service.GetAsync(source, password.AsMemory(), cts.Token); throw new Exception("cancellation ignored"); } catch (OperationCanceledException) { }
        var preview = await service.GetAsync(source, password.AsMemory(), CancellationToken.None); Assert(preview.Pixels.Length > 0, "worker stuck after cancellation");
    });
    Assert(hash.AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(encrypted))), "native operations modified ciphertext");
    Console.WriteLine($"RESULT: {passed} passed, {failed} failed"); return failed == 0 ? 0 : 1;
}
finally { Directory.Delete(root, true); }

async Task Test(string name, Func<Task> body)
{ try { await body(); passed++; Console.WriteLine("PASS " + name); } catch (Exception e) { failed++; Console.WriteLine("FAIL " + name + ": " + e); } }
static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
static async Task Until(Func<bool> condition, TimeSpan limit)
{
    var watch = Stopwatch.StartNew(); while (!condition()) { if (watch.Elapsed > limit) throw new TimeoutException("Native playback did not reach expected state."); await Task.Delay(30); }
}

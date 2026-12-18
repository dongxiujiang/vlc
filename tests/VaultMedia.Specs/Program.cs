using System.Security.Cryptography;
using System.Text;
using VaultMedia.Core;
using VaultMedia.Library;

var root = Path.Combine(Path.GetTempPath(), "vaultmedia-v02-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
const string password = "测试密码-Windows-Android-2026"; const int chunk = 65536; int passed = 0, failed = 0;
try
{
    if (args.Contains("--large-batch"))
    {
        await LargeBatch.Run(root, args.Contains("--parallel"));
        return 0;
    }
    await TestAsync("file workers overlap, refill a finished slot, and join siblings on cancellation", async () =>
    {
        var files = Enumerable.Range(0, 4).Select(n => new MediaSource(n.ToString(), $"{n}.mp4", 100, () => Stream.Null)).ToArray();
        var started = files.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var release = files.Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        using var cancel = new CancellationTokenSource();
        var batch = FileBatchScheduler.RunAsync(files, 2, _ => long.MaxValue, i =>
        {
            started[i].SetResult(); return release[i].Task;
        }, cancel.Token);
        Assert(started[0].Task.IsCompleted && started[1].Task.IsCompleted && !started[2].Task.IsCompleted, "wrong starting width");
        release[1].SetResult(true);
        await started[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel(); release[2].SetResult(true);
        Assert(!batch.IsCompleted, "batch released active sibling");
        release[0].SetResult(true);
        try { await batch; throw new Exception("Expected cancellation"); } catch (OperationCanceledException) { }
        Assert(!started[3].Task.IsCompleted, "started after cancellation");
    });
    await TestAsync("limited space serializes work and output failure stops the remaining queue", async () =>
    {
        var source = new MediaSource("a", "a.mp4", 1000, () => Stream.Null);
        var files = Enumerable.Repeat(source, 4).ToArray();
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var batch = FileBatchScheduler.RunAsync(files, 4, _ => MediaEncryptor.GetEncryptedLength(1000), i =>
        {
            calls++; return i == 0 ? first.Task : Task.FromResult(false);
        }, default);
        Assert(calls == 1, "overcommitted space");
        first.SetResult(true);
        await batch;
        Assert(calls == 2, "did not stop on failure");
    });
    foreach (var length in new[] { 0, 1, chunk - 1, chunk, chunk + 1, chunk * 5 + 67 })
        await Test($"round trip / random / cross-block reads: {length}", () =>
        {
            var data = new byte[length]; new Random(length).NextBytes(data); var path = Encrypt(data);
            var before = SHA256.HashData(File.ReadAllBytes(path));
            using (var reader = new EncryptedMediaStream(path, password))
            {
                var recovered = new byte[length]; reader.ReadExactly(recovered); Assert(recovered.AsSpan().SequenceEqual(data), "round trip mismatch");
                for (int i = 0; i < 40; i++)
                {
                    var offset = length == 0 ? 0 : new Random(i).Next(length); var size = Math.Min(90000, length - offset);
                    reader.Position = offset; var result = new byte[size]; reader.ReadExactly(result);
                    Assert(result.AsSpan().SequenceEqual(data.AsSpan(offset, size)), "seek mismatch");
                }
                Assert(reader.BufferCapacityBytes <= chunk * 3, "reader allocated unbounded buffers");
            }
            Assert(before.AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))), "playback modified ciphertext");
        });
    await Test("portable key restores old and new media after discarding all local credentials", () =>
    {
        foreach (var credential in new[] { Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), "特殊符号/+和中文旧绑定", System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)) })
        {
            var secret = credential.ToCharArray();
            using var backup = new MemoryStream();
            RecoveryKeyFile.Write(backup, secret);
            backup.Position = 0;
            Assert(RecoveryKeyFile.Matches(backup, secret), "failed backup readback");
            byte[] media = RandomNumberGenerator.GetBytes(chunk * 2 + 1);
            using var encrypted = new MemoryStream();
            using (var input = new MemoryStream(media)) MediaEncryptor.EncryptTo(input, media.Length, encrypted, secret, new(chunk, 100000));
            Array.Clear(secret);
            using var externalBackup = new MemoryStream(backup.ToArray());
            var recovered = RecoveryKeyFile.Read(externalBackup);
            using var externalFile = new MemoryStream(encrypted.ToArray());
            using var playback = new EncryptedMediaStream(externalFile, recovered);
            Array.Clear(recovered);
            byte[] result = new byte[media.Length];
            playback.ReadExactly(result);
            Assert(result.SequenceEqual(media), "restored media differs");
            using var other = new MemoryStream(encrypted.ToArray());
            Throws<CryptographicException>(() => EncryptedMediaStream.AuthenticateHeader(other, "unrelated-binding"));
        }
    });
    await Test("incomplete, corrupted, oversized and trailing key data are rejected", () =>
    {
        using var backup = new MemoryStream();
        RecoveryKeyFile.Write(backup, "bound-credential".ToCharArray());
        var data = backup.ToArray();
        Throws<EndOfStreamException>(() => RecoveryKeyFile.Read(new MemoryStream(data[..^1])));
        Throws<InvalidDataException>(() => RecoveryKeyFile.Read(new MemoryStream([.. data, 0])));
        data[12] ^= 1;
        Throws<InvalidDataException>(() => RecoveryKeyFile.Read(new MemoryStream(data)));
        Array.Fill(data, (byte)127, 8, 4);
        Throws<InvalidDataException>(() => RecoveryKeyFile.Read(new MemoryStream(data)));
        data[0] ^= 1;
        Throws<InvalidDataException>(() => RecoveryKeyFile.Read(new MemoryStream(data)));
    });
    await Test("cipher cleanup distinguishes failed credentials, damaged data and replaced files", () =>
    {
        var path = Encrypt(new byte[chunk + 7]);
        var file = MediaSource.FromPath(path);
        Assert(CipherCheck.Inspect(file, password, true) is null, "healthy file classified as failed");
        var failure = CipherCheck.Inspect(file, "other-password")!;
        Assert(failure.StillFails("other-password") && !failure.StillFails(password), "must recheck with current password");
        var bytes = File.ReadAllBytes(path); bytes[^1] ^= 1; File.WriteAllBytes(path, bytes);
        var corrupt = CipherCheck.Inspect(file, password, true)!;
        Assert(corrupt.StillFails(password) && CipherCheck.Inspect(file, password) is null, "bad payload not identified");
        Throws<OperationCanceledException>(() => corrupt.StillFails(password, new CancellationToken(true)));
        File.WriteAllBytes(path, [1, 2]);
        Assert(!failure.StillFails("other-password") && !corrupt.StillFails(password), "stale file selected for deletion");
        Assert(CipherCheck.Inspect(file, password)!.StillFails(password), "cannot inspect truncated header");
        Assert(!new CipherCheck(file, "read error", null, -1).StillFails(password), "I/O failure treated as safe to delete");
    });
    await Test("password change verifies replacement before deleting old file, preserving both on ambiguous delete", () =>
    {
        var data = RandomNumberGenerator.GetBytes(chunk * 3 + 9);
        var original = MediaSource.FromPath(Encrypt(data));
        char[] current = password.ToCharArray();
        char[] replacement = "new-file-password".ToCharArray();
        string dest = Path.Combine(root, "replacement.dx");
        bool damage = true;
        MediaSource Save(MediaSource plain)
        {
            using var input = plain.Open();
            using (var output = File.Create(dest))
                MediaEncryptor.EncryptTo(input, plain.Size, output, replacement, new(chunk, 100000));
            if (damage) { var bytes = File.ReadAllBytes(dest); bytes[^1] ^= 1; File.WriteAllBytes(dest, bytes); }
            return MediaSource.FromPath(dest);
        }
        void Delete(MediaSource file) => File.Delete(file.Id);
        Throws<CryptographicException>(() => BatchEncryptor.ChangeFilePassword(original, current, replacement, Save, _ => {}, Delete, default));
        Assert(File.Exists(original.Id) && !File.Exists(dest), "failed verification lost original");
        damage = false;
        using var cancel = new CancellationTokenSource();
        Throws<OperationCanceledException>(() => BatchEncryptor.ChangeFilePassword(original, current, replacement, Save, _ => cancel.Cancel(), Delete, cancel.Token));
        Assert(File.Exists(original.Id) && !File.Exists(dest), "interruption before deletion lost original");
        Throws<IOException>(() => BatchEncryptor.ChangeFilePassword(original, current, replacement, Save, _ => {}, _ => throw new IOException(), default));
        Assert(File.Exists(original.Id) && File.Exists(dest), "ambiguous deletion discarded verified replacement");
        var saved = BatchEncryptor.ChangeFilePassword(original, current, replacement, Save, _ => {}, Delete, default);
        Assert(!File.Exists(original.Id) && CipherCheck.Inspect(saved, current) is not null, "old password still usable");
        using var reader = new EncryptedMediaStream(saved.Open(), replacement);
        var decoded = new byte[data.Length]; reader.ReadExactly(decoded);
        Assert(decoded.SequenceEqual(data), "changed file content");
    });
    await Test("folder unlock authenticates only the header and checks the container length", () =>
    {
        string path = Encrypt(new byte[chunk + 17]);
        using var input = File.OpenRead(path);
        EncryptedMediaStream.AuthenticateHeader(input, password);
        Assert(input.Position == 128 && input.CanRead, "unexpected payload read or closed stream");
        Throws<CryptographicException>(() => EncryptedMediaStream.AuthenticateHeader(input, "wrong-password"));
        byte[] data = File.ReadAllBytes(path);
        using var truncated = new MemoryStream(data, 0, data.Length - 1);
        Throws<InvalidDataException>(() => EncryptedMediaStream.AuthenticateHeader(truncated, password));
    });
    await Test("direct output propagates cancellation and a full destination without changing the source", () =>
    {
        var data = new byte[chunk * 3 + 1];
        new Random(39).NextBytes(data);
        var digest = SHA256.HashData(data);
        using var input = new MemoryStream(data);
        using var cancel = new CancellationTokenSource();
        using var interrupted = new CheckedOutput(() => cancel.Cancel());
        Throws<OperationCanceledException>(() => MediaEncryptor.EncryptTo(input, data.Length, interrupted,
            password, new(chunk, 100000), cancellationToken: cancel.Token));
        input.Position = 0;
        using var full = new CheckedOutput(() => throw new IOException("Destination full"));
        Throws<IOException>(() => MediaEncryptor.EncryptTo(input, data.Length, full, password, new(chunk, 100000)));
        Assert(interrupted.Length < MediaEncryptor.GetEncryptedLength(data.Length, chunk) &&
            digest.SequenceEqual(SHA256.HashData(data)), "failure modified source or completed output");
    });
    await Test("renaming a legacy header to dx does not enable playback", () =>
    {
        var path = Encrypt([1, 2, 3]);
        using (var file = File.OpenWrite(path))
        {
            file.Write("VLTAV001"u8);
            file.Write([1, 0, 0, 0]);
        }
        Throws<InvalidDataException>(() => { using var reader = new EncryptedMediaStream(path, password); });
    });
    await Test("source deletion requires a complete authenticated match and an active request", () =>
    {
        byte[] data = RandomNumberGenerator.GetBytes(chunk * 2 + 11);
        string output = Encrypt(data);
        var saved = MediaSource.FromPath(output);
        var original = new MediaSource("ordinary", "source.mp4", data.Length, () => new MemoryStream(data)) { IsEncrypted = false };
        int deletes = 0;
        void Delete(MediaSource file) { Assert(file == original, "wrong source"); deletes++; }
        BatchEncryptor.VerifyAndDeleteOriginal(original, saved, password, Delete, default);
        data[^1] ^= 1;
        Throws<IOException>(() => BatchEncryptor.VerifyAndDeleteOriginal(original, saved, password, Delete, default));
        data[^1] ^= 1;
        Throws<OperationCanceledException>(() => BatchEncryptor.VerifyAndDeleteOriginal(original, saved, password, Delete, new CancellationToken(true)));
        Throws<CryptographicException>(() => BatchEncryptor.VerifyAndDeleteOriginal(original, saved, "incorrect-password", Delete, default));
        byte[] bytes = File.ReadAllBytes(output); bytes[^1] ^= 1; File.WriteAllBytes(output, bytes);
        Throws<CryptographicException>(() => BatchEncryptor.VerifyAndDeleteOriginal(original, saved, password, Delete, default));
        Assert(deletes == 1, "deletion must only run on verified success");
    });
    await Test("wrong password rejected, including empty input", () =>
    {
        foreach (var n in new[] { 0, 42 }) { var path = Encrypt(new byte[n]); Throws<CryptographicException>(() => { using var s = new EncryptedMediaStream(path, "incorrect-password"); }); }
    });
    await Test("tampered block exposes no plaintext", () =>
    {
        var path = Encrypt(new byte[chunk * 2]); var bytes = File.ReadAllBytes(path); bytes[140] ^= 1; File.WriteAllBytes(path, bytes);
        using var reader = new EncryptedMediaStream(path, password); var sentinel = Enumerable.Repeat((byte)41, 10).ToArray();
        Throws<CryptographicException>(() => reader.ReadExactly(sentinel)); Assert(sentinel.All(b => b == 41), "unauthenticated plaintext leaked");
        Throws<IOException>(() => reader.ReadByte());
    });
    await Test("truncation / append / reorder rejected", () =>
    {
        var path = Encrypt(new byte[chunk * 2]); var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^1]); Throws<InvalidDataException>(() => { using var s = new EncryptedMediaStream(path, password); });
        File.WriteAllBytes(path, [.. bytes, 0]); Throws<InvalidDataException>(() => { using var s = new EncryptedMediaStream(path, password); });
        var first = bytes.AsSpan(128, chunk + 16).ToArray(); bytes.AsSpan(128 + chunk + 16).CopyTo(bytes.AsSpan(128)); first.CopyTo(bytes, 128 + chunk + 16); File.WriteAllBytes(path, bytes);
        using var reader = new EncryptedMediaStream(path, password); Throws<CryptographicException>(() => reader.ReadByte());
    });
    await Test("last-block seek reads one block only", () =>
    {
        using var reader = new EncryptedMediaStream(Encrypt(new byte[chunk * 10]), password);
        reader.Seek(-1, SeekOrigin.End); Assert(reader.ReadByte() == 0 && reader.BlocksDecrypted == 1, "seek decrypted preceding blocks");
        reader.Seek(-2, SeekOrigin.End); Assert(reader.ReadByte() == 0 && reader.BlocksDecrypted == 1, "same-block cache missed");
    });
    await Test("nonseekable original input encrypts without staging", () =>
    {
        var data = new byte[chunk + 17]; new Random(9).NextBytes(data); using var source = new ForwardOnly(data);
        var path = Path.Combine(root, Guid.NewGuid() + ".dx"); MediaEncryptor.EncryptStream(source, data.Length, path, password, new(chunk, 100000));
        using var reader = new EncryptedMediaStream(path, password); var got = new byte[data.Length]; reader.ReadExactly(got); Assert(got.AsSpan().SequenceEqual(data), "forward stream failed");
    });
    await Test("all playback rates and 5/10/15 second seek settings persist", () =>
    {
        var settings = Path.Combine(root, "settings.json");
        foreach (var rate in PlaybackPreferences.Rates) foreach (var step in PlaybackPreferences.SeekSteps)
        {
            var p = new PlaybackPreferences { Rate = rate, SeekSeconds = step, LastFolder = Path.Combine(root, "示例媒体") }; p.Save(settings); Assert(PlaybackPreferences.Load(settings) == p, "preferences did not persist");
            Assert(p.SeekTarget(20000, 100000, 1) == 20000 + step * 1000, "forward step");
            Assert(p.SeekTarget(20000, 100000, -1) == 20000 - step * 1000, "backward step");
            Assert(p.SeekTarget(100, 1000, -1) == 0 && p.SeekTarget(950, 1000, 1) == 999, "bounds");
            Assert(p.SeekTarget(long.MaxValue - 2, 0, 1) == long.MaxValue, "overflow");
        }
        Assert(new PlaybackPreferences { Rate = float.NaN, SeekSeconds = 7, Volume = 180, OrientationLock = "invalid" }.Validate() == new PlaybackPreferences(), "invalid preferences accepted");
        foreach (var mode in PlaybackPreferences.OrientationModes)
        {
            var oriented = new PlaybackPreferences { OrientationLock = mode.ToUpperInvariant() };
            oriented.Save(settings);
            Assert(PlaybackPreferences.Load(settings).OrientationLock == mode, $"orientation lock {mode} did not persist");
        }
        var tracked = new PlaybackPreferences { Volume = 65, LastEncryptionSourceFolder = Path.Combine(root, "源视频"), EncryptionOutputFolder = Path.Combine(root, "密文输出") };
        for (int i = 0; i < 12; i++) tracked = tracked.RememberEncryptionFolder(Path.Combine(root, $"vault-{i}"));
        tracked = tracked.RememberEncryptionFolder(Path.Combine(root, "vault-3"));
        tracked.Save(settings);
        var loaded = PlaybackPreferences.Load(settings);
        Assert(loaded == tracked, "encryption path history roundtrip");
        Assert(loaded.Volume == 65, "volume roundtrip");
        Assert(loaded.RecentEncryptionFolders.Length == PlaybackPreferences.MaxRecentEncryptionFolders, "recent encryption folders bounded");
        Assert(loaded.RecentEncryptionFolders[0].EndsWith("vault-3", StringComparison.Ordinal), "recent encryption folder promoted");
        var retained = loaded.RetainEncryptionFolders(path => path.EndsWith("vault-3", StringComparison.Ordinal) ? path : null);
        Assert(retained.RecentEncryptionFolders.Length == 1 && retained.RecentEncryptionFolders[0].EndsWith("vault-3", StringComparison.Ordinal), "retain encryption folders filter");
    });
    await TestAsync("multi-select encryption, duplicate names and per-file failures", async () =>
    {
        var folder = Path.Combine(root, "batch"); var data = new byte[chunk];
        var sources = new[] { new MediaSource("a", "clip.mp4", data.Length, () => new MemoryStream(data)), new MediaSource("b", "clip.mp4", -1, () => new ForwardOnly(data)), new MediaSource("c", "../../bad.mp4", 8, () => new MemoryStream([1])), new MediaSource("d", "../safe.wav", 3, () => new MemoryStream([1, 2, 3])) };
        var results = await BatchEncryptor.RunAsync(sources, folder, password.AsMemory(), options: new(chunk, 100000));
        Assert(results.Count == 4 && results.Count(r => r.Error is null) == 3, "batch did not continue after failure");
        Assert(Path.GetFileName(results[0].OutputPath) == "clip.dx" && Path.GetFileName(results[1].OutputPath) == "clip (1).dx", "incorrect output names");
        using var unknownLength = new EncryptedMediaStream(results[1].OutputPath!, password);
        Assert(unknownLength.Length == data.Length, "unknown-length document was truncated");
        foreach (var r in results.Where(r => r.OutputPath is not null)) Assert(Path.GetFullPath(r.OutputPath!).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar), "output escaped folder");
        Assert(Directory.GetFiles(folder, "*.partial").Length == 0, "partial residue");
    });
    await TestAsync("batch cancellation retains completed items and cleans current partial", async () =>
    {
        var folder = Path.Combine(root, "cancel"); using var cts = new CancellationTokenSource();
        var sources = Enumerable.Range(0, 3).Select(i => new MediaSource(i.ToString(), i + ".mp4", chunk, () => new MemoryStream(new byte[chunk]))).ToArray();
        try { await BatchEncryptor.RunAsync(sources, folder, password.AsMemory(), new InlineProgress(p => { if (p.Index == 2) cts.Cancel(); }), cts.Token, new(chunk, 100000)); throw new Exception("cancel not observed"); }
        catch (OperationCanceledException) { }
        Assert(Directory.GetFiles(folder, "*.dx").Length == 1, "completed item lost or cancelled item retained");
        Assert(Directory.GetFiles(folder, "*.partial").Length == 0, "cancelled partial left behind");
    });
    await Test("folder scan is recursive, case insensitive and ignores previews", () =>
    {
        var folder = Path.Combine(root, "scan"); Directory.CreateDirectory(Path.Combine(folder, "child"));
        File.WriteAllBytes(Path.Combine(folder, "a.DX"), [1]); File.WriteAllBytes(Path.Combine(folder, "b.vthumb"), [1]); File.WriteAllBytes(Path.Combine(folder, "child", "c.dx"), [1]);
        File.WriteAllBytes(Path.Combine(folder, "old.vmedia"), [1]);
        Assert(FolderScanner.Scan(folder, false).Count() == 1 && FolderScanner.Scan(folder, true).Count() == 2, "folder scan mismatch");
    });
    await Test("preview persists encrypted, wrong password and tampering fail", () =>
    {
        var folder = Path.Combine(root, "previews"); var id = new string('A', 64); var pixels = Enumerable.Repeat((byte)0x33, 64 * 36 * 4).ToArray();
        using (var cache = new PreviewCache(folder, password))
        {
            cache.Write(id, new(64, 36, 12000, "video", pixels)); var restored = cache.Read(id)!;
            Assert(restored.Pixels.AsSpan().SequenceEqual(pixels), "preview mismatch");
            var encoded = File.ReadAllBytes(Path.Combine(folder, id + ".vthumb")); Assert(encoded.AsSpan().IndexOf(pixels.AsSpan(0, 128)) < 0, "preview persisted plaintext");
            encoded[^1] ^= 1; File.WriteAllBytes(Path.Combine(folder, id + ".vthumb"), encoded); Assert(cache.Read(id) is null, "tampered thumbnail accepted");
            cache.Write(id, MediaPreview.Audio(15000));
        }
        using var wrong = new PreviewCache(folder, "incorrect-password"); Assert(wrong.Read(id) is null, "wrong cache password accepted");
    });
    await Test("encrypted identity changes when the same original is encrypted twice", () =>
    {
        var a = MediaSource.FromPath(Encrypt([1, 2, 3])); var b = MediaSource.FromPath(Encrypt([1, 2, 3])); Assert(a.Fingerprint() != b.Fingerprint(), "key/salt reuse");
    });
    await Test("2-slot LRU cache avoids re-decrypting alternating seeks within 3-chunk budget", () =>
    {
        using var reader = new EncryptedMediaStream(Encrypt(new byte[chunk * 10]), password);
        Assert(reader.BufferCapacityBytes <= chunk * 3, "exceeded 3-chunk buffer budget");
        for (int i = 0; i < 6; i++)
        {
            reader.Position = 0; Assert(reader.ReadByte() == 0, "block 0 read");
            reader.Seek(-1, SeekOrigin.End); Assert(reader.ReadByte() == 0, "last block read");
        }
        Assert(reader.BlocksDecrypted == 2, $"expected 2 decrypted blocks, got {reader.BlocksDecrypted}");
    });
    await Test("session key cache skips redundant PBKDF2 and rejects length tampering", () =>
    {
        var data = RandomNumberGenerator.GetBytes(chunk + 19);
        var path = Encrypt(data);
        var file = MediaSource.FromPath(path);
        var originalDerive = PasswordKeyDerivation.Pbkdf2Sha256;
        int derivations = 0;
        PasswordKeyDerivation.Pbkdf2Sha256 = (p, s, k, iter) => { Interlocked.Increment(ref derivations); originalDerive(p, s, k, iter); };
        try
        {
            using var keyCache = new MediaKeyCache(maxEntries: 8);
            Assert(CipherCheck.Inspect(file, password, out var fp, false, keyCache) is null && fp is { Length: 64 }, "inspect failed");
            Assert(derivations == 1 && keyCache.Count == 1, "expected 1 PBKDF2 on inspect");
            using (var stream = new EncryptedMediaStream(path, password, keyCache))
            {
                var got = new byte[data.Length]; stream.ReadExactly(got);
                Assert(got.SequenceEqual(data), "cached key decrypt mismatch");
            }
            Assert(derivations == 1, $"expected 0 extra PBKDF2 on cached open, got {derivations}");
            var truncated = File.ReadAllBytes(path)[..^1];
            Throws<InvalidDataException>(() => { using var bad = new EncryptedMediaStream(new MemoryStream(truncated), password, keyCache: keyCache); });
            keyCache.Dispose();
            Assert(keyCache.Count == 0, "disposed cache not cleared");
        }
        finally { PasswordKeyDerivation.Pbkdf2Sha256 = originalDerive; }
    });
    await TestAsync("parallel batch encryption handles duplicate names safely", async () =>
    {
        var folder = Path.Combine(root, "parallel-batch");
        var data = RandomNumberGenerator.GetBytes(chunk + 33);
        var sources = Enumerable.Range(0, 5).Select(i => new MediaSource($"p-{i}", "same.mp4", data.Length, () => new MemoryStream(data))).ToArray();
        var results = await BatchEncryptor.RunAsync(sources, folder, password.AsMemory(), options: new(chunk, 100000), maxWorkers: 3);
        Assert(results.Count == 5 && results.All(r => r.Error is null && r.OutputPath is not null), "parallel batch failed");
        Assert(results.Select(r => r.OutputPath!).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 5, "duplicate output paths");
        foreach (var r in results)
        {
            using var s = new EncryptedMediaStream(r.OutputPath!, password);
            var got = new byte[data.Length]; s.ReadExactly(got);
            Assert(got.SequenceEqual(data), "parallel encrypted data mismatch");
        }
    });
    await Test("compact binary preview cache shrinks payload and ignores legacy entries", () =>
    {
        var folder = Path.Combine(root, "previews-compact");
        var id = new string('B', 64);
        var pixels = new byte[256 * 144 * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 40; pixels[i + 1] = 80; pixels[i + 2] = 120; pixels[i + 3] = 255; }
        using var cache = new PreviewCache(folder, password);
        cache.Write(id, new(256, 144, 9000, "video", pixels));
        var fileSize = new FileInfo(Path.Combine(folder, id + ".vthumb")).Length;
        Assert(fileSize < pixels.Length / 4, $"expected compact thumbnail, got {fileSize} bytes");
        var restored = cache.Read(id)!;
        Assert(restored.Width == 256 && restored.Height == 144 && restored.DurationMs == 9000 && restored.Pixels.SequenceEqual(pixels), "compact preview mismatch");
        File.WriteAllText(Path.Combine(folder, id + ".vthumb"), "{\"legacy\":true}");
        Assert(cache.Read(id) is null, "legacy/invalid cache should return null");
    });
    if (args.Length > 0) await Test("reads independently generated VLTAV002 compatibility fixture", () =>
    {
        using var stream = new EncryptedMediaStream(args[0], "fixture-password-2026"); var data = new byte[stream.Length]; stream.ReadExactly(data);
        Assert(data.Length == 150000 && data.Select((b, i) => b == (byte)((i * 17 + 31) & 255)).All(x => x), "format v2 incompatibility");
    });
    Console.WriteLine($"RESULT: {passed} passed, {failed} failed"); return failed == 0 ? 0 : 1;
}
finally { Directory.Delete(root, true); }

string Encrypt(byte[] data)
{
    var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".dx"); using var stream = new MemoryStream(data);
    MediaEncryptor.EncryptStream(stream, data.Length, path, password, new(chunk, 100000)); return path;
}
async Task Test(string name, Action body) => await TestAsync(name, () => { body(); return Task.CompletedTask; });
async Task TestAsync(string name, Func<Task> body)
{ try { await body(); passed++; Console.WriteLine("PASS " + name); } catch (Exception e) { failed++; Console.WriteLine("FAIL " + name + ": " + e); } }
static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
static void Throws<T>(Action body) where T : Exception { try { body(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
sealed class ForwardOnly(byte[] data) : MemoryStream(data) { public override bool CanSeek => false; }
sealed class InlineProgress(Action<BatchProgress> callback) : IProgress<BatchProgress> { public void Report(BatchProgress p) => callback(p); }
sealed class CheckedOutput(Action onBlock) : MemoryStream
{
    public override void Write(byte[] buffer, int offset, int count)
    {
        if (Position > 0) onBlock();
        base.Write(buffer, offset, count);
    }
}

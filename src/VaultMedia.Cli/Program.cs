using System.Diagnostics;
using System.Security.Cryptography;
using VaultMedia.Core;

if (args.Length == 0 || args[0] is "help" or "--help")
{
    Console.WriteLine("VaultMedia\n  encrypt <input> <output.vmedia>\n  verify <input.vmedia>\n  benchmark [size-MiB=256] [chunk-KiB=1024]\nPasswords are prompted and never accepted as command-line arguments.");
    return 0;
}
try
{
    switch (args[0])
    {
        case "encrypt" when args.Length == 3:
        {
            var password = ReadPassword();
            var confirm = ReadPassword("Confirm password: ");
            try
            {
                if (!password.AsSpan().SequenceEqual(confirm)) throw new ArgumentException("Passwords do not match.");
                var watch = Stopwatch.StartNew();
                MediaEncryptor.EncryptFile(args[1], args[2], password);
                Console.WriteLine($"Created {args[2]} in {watch.Elapsed.TotalSeconds:F2}s. Original retained.");
            }
            finally { Array.Clear(password); Array.Clear(confirm); }
            break;
        }
        case "verify" when args.Length == 2:
        {
            var password = ReadPassword();
            try
            {
                using var input = new EncryptedMediaStream(args[1], password);
                var hash = SHA256.HashData(input);
                Console.WriteLine($"Authenticated {input.Length:N0} bytes; SHA256 {Convert.ToHexString(hash)}. No plaintext file created.");
            }
            finally { Array.Clear(password); }
            break;
        }
        case "benchmark":
            Benchmark.Run(args.Length > 1 ? int.Parse(args[1]) : 256, args.Length > 2 ? int.Parse(args[2]) : 1024);
            break;
        default: throw new ArgumentException("Invalid command. Use --help.");
    }
    return 0;
}
catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }

static char[] ReadPassword(string prompt = "Password: ")
{
    Console.Write(prompt);
    if (Console.IsInputRedirected) return (Console.ReadLine() ?? "").ToCharArray();
    var chars = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return chars.ToArray(); }
        if (key.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); }
        else if (!char.IsControl(key.KeyChar)) chars.Add(key.KeyChar);
    }
}

static class Benchmark
{
    public static void Run(int sizeMiB, int chunkKiB)
    {
        if (sizeMiB < 16 || sizeMiB > 4096) throw new ArgumentOutOfRangeException(nameof(sizeMiB));
        var directory = Path.Combine(Path.GetTempPath(), "vaultmedia-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var inputPath = Path.Combine(directory, "synthetic.bin");
        var outputPath = Path.Combine(directory, "synthetic.vmedia");
        var buffer = new byte[1024 * 1024];
        RandomNumberGenerator.Fill(buffer);
        try
        {
            using (var output = File.Create(inputPath))
                for (var i = 0; i < sizeMiB; i++) output.Write(buffer);
            const string password = "benchmark-only-not-a-user-secret";
            // Warm up JIT, providers and the bounded plaintext buffer pool.
            var warm = Path.Combine(directory, "warm.vmedia");
            MediaEncryptor.EncryptFile(inputPath, warm, password, new(chunkKiB * 1024));
            using (var s = new EncryptedMediaStream(warm, password)) while (s.Read(buffer) > 0) { }
            File.Delete(warm);
            var timer = Stopwatch.StartNew();
            MediaEncryptor.EncryptFile(inputPath, outputPath, password, new(chunkKiB * 1024));
            var encryptionSeconds = timer.Elapsed.TotalSeconds;
            timer.Restart();
            using var reader = new EncryptedMediaStream(outputPath, password);
            var unlockMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            while (reader.Read(buffer) > 0) { }
            var sequentialSeconds = timer.Elapsed.TotalSeconds;
            var sequentialAllocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            var random = new Random(42);
            const int seeks = 200;
            var times = new double[seeks];
            var blocksBefore = reader.BlocksDecrypted;
            var bytesBefore = reader.CiphertextBytesRead;
            for (var i = 0; i < seeks; i++)
            {
                var position = random.NextInt64(0, reader.Length - 4096);
                timer.Restart();
                reader.Seek(position, SeekOrigin.Begin);
                reader.ReadExactly(buffer.AsSpan(0, 4096));
                times[i] = timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(times);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                aesGcmSupported = AesGcm.IsSupported,
                sizeMiB, chunkKiB,
                encryptionMiBPerSecondIncludingPasswordAndFlush = sizeMiB / encryptionSeconds,
                unlockMilliseconds = unlockMs,
                sequentialDecryptMiBPerSecond = sizeMiB / sequentialSeconds,
                sequentialManagedAllocatedBytes = sequentialAllocated,
                readerBufferCapacityBytes = reader.BufferCapacityBytes,
                randomSeekCount = seeks,
                randomSeekP50Milliseconds = times[seeks / 2],
                randomSeekP95Milliseconds = times[(int)(seeks * .95)],
                randomSeekBlocksDecrypted = reader.BlocksDecrypted - blocksBefore,
                randomSeekCiphertextBytesRead = reader.CiphertextBytesRead - bytesBefore,
                caveat = "Synthetic local-file benchmark; OS cache may be warm; not a playback FPS or Android result."
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            // This directory is generated here, within the system temp directory.
            Directory.Delete(directory, recursive: true);
        }
    }
}

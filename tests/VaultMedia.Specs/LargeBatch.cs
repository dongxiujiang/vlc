using VaultMedia.Core;
using VaultMedia.Library;

internal static class LargeBatch
{
    public static async Task Run(string root, bool parallel)
    {
        const long boundary = 1L << 31;
        const string password = "large-regression-password";
        var sources = Enumerable.Range(0, 30).Select(index =>
        {
            long length = boundary - 1 + index;
            var name = $"sample-{index}.mp4";
            return new MediaSource(name, name, length, () => new SampleStream(length, index)) { IsEncrypted = false };
        }).ToArray();
        if (parallel)
        {
            int verifiedCount = 0;
            await FileBatchScheduler.RunAsync(sources, 8, _ => long.MaxValue, i => Task.Run(() =>
            {
                var source = sources[i];
                string path = Path.Combine(root, BatchEncryptor.EncryptedName(source.DisplayName));
                using (var input = source.Open()) MediaEncryptor.EncryptStream(input, source.Size, path, password);
                Verify(i, path);
                Interlocked.Increment(ref verifiedCount);
                return true;
            }), default);
            if (verifiedCount != sources.Length) throw new Exception("Incomplete parallel batch");
            return;
        }
        var results = await BatchEncryptor.RunAsync(sources, root, password.AsMemory());
        if (results.Count != sources.Length) throw new Exception("Incomplete batch");
        for (int i = 0; i < results.Count; i++)
            Verify(i, results[i].OutputPath ?? throw new IOException(results[i].Error));

        void Verify(int i, string path)
        {
            var source = sources[i];
            var saved = MediaSource.FromPath(path);
            if (saved.Size != MediaEncryptor.GetEncryptedLength(source.Size)) throw new Exception("Encoded length");
            using (var decoded = new EncryptedMediaStream(path, password))
            {
                if (decoded.Length != source.Size || decoded.CiphertextBytesRead != 0) throw new Exception("Header-only open");
                int tail = (int)(source.Size - (boundary - 32));
                byte[] expected = new byte[tail], actual = new byte[tail];
                using var input = source.Open();
                input.Position = decoded.Position = boundary - 32;
                input.ReadExactly(expected);
                decoded.ReadExactly(actual);
                if (!actual.SequenceEqual(expected) || decoded.ReadByte() != -1) throw new Exception("Seek across 2 GiB");
            }
            bool verified = false;
            BatchEncryptor.VerifyAndDeleteOriginal(source, saved, password, _ => verified = true, default);
            if (!verified) throw new Exception("Full round trip");
            File.Delete(path);
            Console.WriteLine($"PASS {i+1}/30 verified {source.Size} bytes");
        }
    }

    // Generate distinct reproducible inputs without reserving another 60 GiB for plaintext.
    private sealed class SampleStream(long length, int seed) : Stream
    {
        private readonly byte[] block = new byte[1 << 20];
        private long previous = -1;
        public override int Read(Span<byte> target)
        {
            long index = Position / block.Length;
            if (index != previous)
            {
                if (previous == -1) new Random(seed).NextBytes(block);
                BitConverter.TryWriteBytes(block.AsSpan(), index);
                previous = index;
            }
            int offset = (int)(Position % block.Length);
            int count = (int)Math.Min(Math.Min(target.Length, length - Position), block.Length - offset);
            block.AsSpan(offset, count).CopyTo(target);
            Position += count;
            return count;
        }
        public override int Read(byte[] b, int o, int n) => Read(b.AsSpan(o, n));
        public override long Position { get; set; }
        public override long Length => length;
        public override bool CanSeek => true;
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }
}

using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using System.Security.Cryptography;
using System.Text;

namespace VaultMedia.AndroidClient;

// The ID is the hash of the immutable encryption header, independent of the SAF URI.
internal sealed class OriginalNames(string directory)
{
    private const string Alias = "vaultmedia.original-names.v1";
    private readonly object _gate = new();

    private static IKey OpenKey(bool create)
    {
        using var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        if (store.GetKey(Alias, null) is { } existing) return existing;
        if (!create) throw new IOException("本机原名密钥不可用。");
        using var generator = KeyGenerator.GetInstance("AES", "AndroidKeyStore")!;
        using var builder = new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        builder.SetBlockModes("GCM")!.SetEncryptionPaddings("NoPadding");
        using var spec = builder.Build()!;
        generator.Init(spec);
        return generator.GenerateKey()!;
    }

    public string? Read(string id)
    {
        var path = Path.Combine(directory, id);
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length <= 28) throw new InvalidDataException("本机原名记录损坏。");
        using var key = OpenKey(false);
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
        using var iv = new GCMParameterSpec(128, bytes[..12]);
        cipher.Init(Javax.Crypto.CipherMode.DecryptMode, key, iv);
        cipher.UpdateAAD(Convert.FromHexString(id));
        var plain = cipher.DoFinal(bytes, 12, bytes.Length - 12)!;
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public string Remember(string id, string name) => Write(id, name, replace: false);

    public string Write(string id, string name, bool replace)
    {
        lock (_gate)
        {
            if (!replace && Read(id) is string known) return known;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, id);
            var temp = path + ".tmp";
            using var key = OpenKey(true);
            using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
            cipher.Init(Javax.Crypto.CipherMode.EncryptMode, key);
            cipher.UpdateAAD(Convert.FromHexString(id));
            var plain = Encoding.UTF8.GetBytes(name);
            try
            {
                using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    output.Write(cipher.GetIV()!);
                    output.Write(cipher.DoFinal(plain)!);
                    output.Flush(true);
                }
                File.Move(temp, path, replace);
                return Read(id) ?? throw new IOException("无法确认原名已保存。");
            }
            finally { CryptographicOperations.ZeroMemory(plain); File.Delete(temp); }
        }
    }
}

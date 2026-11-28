using Javax.Crypto;
using Javax.Crypto.Spec;
using System.Security.Cryptography;

namespace VaultMedia.AndroidClient;

internal static class AndroidPasswordKey
{
    public static void Derive(ReadOnlySpan<char> password, ReadOnlySpan<byte> salt, Span<byte> key, int iterations)
    {
        var chars = password.ToArray();
        try
        {
            using var spec = new PBEKeySpec(chars, salt.ToArray(), iterations, key.Length * 8);
            try
            {
                using var factory = SecretKeyFactory.GetInstance("PBKDF2WithHmacSHA256")!;
                using var secret = factory.GenerateSecret(spec)!;
                var bytes = secret.GetEncoded() ?? throw new CryptographicException("无法生成文件密钥。");
                try { bytes.AsSpan().CopyTo(key); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            finally { spec.ClearPassword(); }
        }
        finally { Array.Clear(chars); }
    }
}

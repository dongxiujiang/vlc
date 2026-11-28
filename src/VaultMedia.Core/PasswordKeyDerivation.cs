using System.Security.Cryptography;

namespace VaultMedia.Core;

public delegate void DerivePasswordKey(ReadOnlySpan<char> password, ReadOnlySpan<byte> salt, Span<byte> key, int iterations);

public static class PasswordKeyDerivation
{
    public static DerivePasswordKey Pbkdf2Sha256 { get; set; } =
        (password, salt, key, iterations) => Rfc2898DeriveBytes.Pbkdf2(password, salt, key, iterations, HashAlgorithmName.SHA256);
}

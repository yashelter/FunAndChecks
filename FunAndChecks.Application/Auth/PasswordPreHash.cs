using System.Security.Cryptography;
using System.Text;

namespace FunAndChecks.Application.Auth;

/// <summary>
/// Клиентский PBKDF2-SHA256 pre-hash (версия 1): браузер вычисляет производный ключ до отправки пароля на сервер,
/// чтобы исходный пароль (который пользователь мог использовать на других сайтах) не покидал клиент.
/// </summary>
public static class PasswordPreHash
{
    public const int LegacyVersion = 0;
    public const int CurrentVersion = 1;
    public const string AlgorithmName = "PBKDF2-HMAC-SHA256";
    public const string DomainPrefix = "FunAndChecks:v1:";
    public const int Iterations = 100_000;
    public const int SaltBytes = 16;
    public const int KeyBytes = 32;

    private static readonly byte[] DomainPrefixBytes = Encoding.UTF8.GetBytes(DomainPrefix);

    public static string GenerateSalt() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(SaltBytes));

    public static string DeriveVerifier(string rawPassword, string saltBase64)
    {
        ArgumentException.ThrowIfNullOrEmpty(rawPassword);
        if (!TryDecodeExact(saltBase64, SaltBytes, out var saltBytes))
            throw new ArgumentException($"Salt must be {SaltBytes} bytes in Base64.", nameof(saltBase64));

        var fullSalt = new byte[DomainPrefixBytes.Length + saltBytes.Length];
        Buffer.BlockCopy(DomainPrefixBytes, 0, fullSalt, 0, DomainPrefixBytes.Length);
        Buffer.BlockCopy(saltBytes, 0, fullSalt, DomainPrefixBytes.Length, saltBytes.Length);

        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(rawPassword),
            fullSalt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);

        return Convert.ToBase64String(derived);
    }

    public static string DeriveFakeSalt(string email, byte[] hmacKey)
    {
        var normalized = (email ?? string.Empty).Trim().ToUpperInvariant();
        var digest = HMACSHA256.HashData(hmacKey, Encoding.UTF8.GetBytes("fc-fake-salt:" + normalized));
        return Convert.ToBase64String(digest.AsSpan(0, SaltBytes));
    }

    public static bool IsValidSalt(string? value) => TryDecodeExact(value, SaltBytes, out _);

    public static bool IsValidVerifier(string? value) => TryDecodeExact(value, KeyBytes, out _);

    private static bool TryDecodeExact(string? value, int expectedLength, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        var buffer = new byte[expectedLength + 4];
        if (!Convert.TryFromBase64String(trimmed, buffer, out var written) || written != expectedLength)
            return false;

        bytes = buffer[..written];
        return true;
    }
}

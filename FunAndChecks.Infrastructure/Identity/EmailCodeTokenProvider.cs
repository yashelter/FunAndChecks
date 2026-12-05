using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace FunAndChecks.Infrastructure.Identity;

/// <summary>Срок жизни одноразовых кодов из писем и лимит попыток ввода. Срок должен совпадать с текстом шаблонов писем.</summary>
public class EmailCodeTokenProviderOptions
{
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(10);
    public int MaxFailedAttempts { get; set; } = 3;
}

/// <summary>
/// Провайдер «Email»: GUID-коды подтверждения почты, смены адреса и сброса пароля со сроком жизни
/// из <see cref="EmailCodeTokenProviderOptions"/> (по умолчанию 10 минут — как обещает письмо).
/// Заменяет встроенный TOTP-провайдер, чьё окно ±2 шага по 30 секунд даёт лишь ~90 секунд.
/// В кэше хранится хэш (SecurityStamp + код) и счётчик неверных попыток: ротация штампа при смене
/// пароля мгновенно гасит выданный код, повторная генерация перезаписывает предыдущий, а после
/// <see cref="EmailCodeTokenProviderOptions.MaxFailedAttempts"/> (по умолчанию 3) ошибок код аннулируется.
/// Состояние локально для инстанса — при масштабировании API на несколько реплик
/// понадобится распределённый кэш.
/// </summary>
public sealed class EmailCodeTokenProvider(
    IMemoryCache cache,
    IOptions<EmailCodeTokenProviderOptions> options) : IUserTwoFactorTokenProvider<ApplicationUser>
{
    private sealed class StoredCode(byte[] hashBytes, DateTime expiresAtUtc)
    {
        public byte[] HashBytes { get; } = hashBytes;
        public DateTime ExpiresAtUtc { get; } = expiresAtUtc;
        public int FailedAttempts { get; set; }
        public bool Invalidated { get; set; }
    }

    public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<ApplicationUser> manager, ApplicationUser user) =>
        Task.FromResult(user.EmailConfirmed);

    public async Task<string> GenerateAsync(string purpose, UserManager<ApplicationUser> manager, ApplicationUser user)
    {
        var code = Guid.NewGuid().ToString("D");
        var lifetime = options.Value.Lifetime;
        var entry = new StoredCode(HashBytes(await manager.GetSecurityStampAsync(user), code), DateTime.UtcNow + lifetime);
        cache.Set(Key(user.Id, purpose), entry, lifetime);
        return code;
    }

    public Task<bool> ValidateAsync(string purpose, string token, UserManager<ApplicationUser> manager, ApplicationUser user)
    {
        var key = Key(user.Id, purpose);
        if (!cache.TryGetValue(key, out StoredCode? stored) || stored is null)
            return Task.FromResult(false);

        return ValidateCoreAsync();

        async Task<bool> ValidateCoreAsync()
        {
            var actual = HashBytes(await manager.GetSecurityStampAsync(user), NormalizeCode(token));
            var maxAttempts = Math.Max(1, options.Value.MaxFailedAttempts);

            lock (stored)
            {
                if (stored.Invalidated || stored.ExpiresAtUtc <= DateTime.UtcNow)
                    return false;

                if (CryptographicOperations.FixedTimeEquals(actual, stored.HashBytes))
                    return true;

                stored.FailedAttempts++;
                if (stored.FailedAttempts >= maxAttempts)
                {
                    stored.Invalidated = true;
                    if (cache.TryGetValue(key, out StoredCode? current) && ReferenceEquals(current, stored))
                        cache.Remove(key);
                }

                return false;
            }
        }
    }

    private static string Key(Guid userId, string purpose) => $"email-code:{userId}:{purpose}";

    private static string NormalizeCode(string? token)
    {
        var trimmed = token?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return string.Empty;
        return Guid.TryParse(trimmed, out var parsed) ? parsed.ToString("D") : trimmed;
    }

    private static byte[] HashBytes(string securityStamp, string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{securityStamp}:{code}"));
}

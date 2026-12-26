using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FunAndChecks.Infrastructure.Identity;

public class RefreshTokenService(ApplicationDbContext db, IOptions<JwtOptions> options, IMemoryCache cache) : IRefreshTokenService
{
    private const int SECRET_LENGTH = 64;
    private static readonly TimeSpan RecoveryWindow = TimeSpan.FromMinutes(1);

    private sealed class Recovery(string token)
    {
        private string? _token = token;
        public string? Take() => Interlocked.Exchange(ref _token, null);
    }

    private readonly TimeSpan _lifetime = TimeSpan.FromDays(options.Value.RefreshTokenDays);

    public async Task<string> IssueAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var raw = GenerateRaw();
        var now = DateTime.UtcNow;

        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            SessionId = Guid.NewGuid(),
            TokenHash = Hash(raw),
            UserId = userId,
            CreatedAt = now,
            ExpiresAt = now + _lifetime,
        });
        await db.SaveChangesAsync(cancellationToken);

        return raw;
    }

    public async Task<RefreshRotation?> RotateAsync(string rawToken, string? retrySecret = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return null;

        var hash = Hash(rawToken);
        var now = DateTime.UtcNow;

        // RepeatableRead: если два запроса параллельно прочитали один токен,
        // PostgreSQL не даст обоим сделать UPDATE — второй получит ошибку сериализации.
        await using var tx = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead, cancellationToken);

        var token = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);

        if (token is null)
        {
            await tx.RollbackAsync(cancellationToken);
            return null;
        }

        string? retryKey = retrySecret is { Length: SECRET_LENGTH } && retrySecret.All(char.IsAsciiHexDigit)
            ? $"refresh:{token.Id}:{Hash(retrySecret)}" : null;
        if (!token.IsActive(now))
        {
            // Legacy revoked tokens have no lineage, so retain the previous account-wide fallback.
            if (token.RevokedAt is not null)
            {
                if (retryKey is not null && cache.TryGetValue(retryKey, out Recovery? recovery)
                    && recovery?.Take() is string issued)
                {
                    cache.Remove(retryKey);
                    string issuedHash = Hash(issued);
                    if (await db.RefreshTokens.AnyAsync(t => t.TokenHash == issuedHash && t.UserId == token.UserId &&
                        t.SessionId == token.SessionId && t.RevokedAt == null && t.ExpiresAt > now, cancellationToken))
                    {
                        await tx.CommitAsync(cancellationToken);
                        return new RefreshRotation(token.UserId, issued);
                    }
                }
                await RevokeCoreAsync(token.UserId, token.SessionId, now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            else
            {
                await tx.RollbackAsync(cancellationToken);
            }
            return null;
        }

        // Ротация: гасим текущий, выпускаем новый.
        token.RevokedAt = now;
        token.SessionId ??= token.Id;

        var raw = GenerateRaw();
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            SessionId = token.SessionId,
            TokenHash = Hash(raw),
            UserId = token.UserId,
            CreatedAt = now,
            ExpiresAt = now + _lifetime,
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (ApplicationDbContext.IsSerializationFailure(ex))
        {
            // Параллельный запрос (обычно соседняя вкладка) уже ротировал этот токен.
            // Это не кража — просто проигравший гонку: отказываем без RevokeAll, а не 500.
            await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            return null;
        }

        if (retryKey is not null)
        {
            cache.Set(retryKey, new Recovery(raw), RecoveryWindow);
        }
        return new RefreshRotation(token.UserId, raw);
    }

    public async Task RevokeAsync(string rawToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return;

        var hash = Hash(rawToken);
        var token = await db.RefreshTokens
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.RevokedAt == null, cancellationToken);
        if (token is null)
            return;

        token.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RevokeAllAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await RevokeCoreAsync(userId, null, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RevokeCoreAsync(Guid userId, Guid? sessionId, DateTime now, CancellationToken cancellationToken)
    {
        List<RefreshToken> active = await db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .Where(t => sessionId == null || t.SessionId == sessionId)
            .ToListAsync(cancellationToken);

        foreach (RefreshToken token in active)
        {
            token.RevokedAt = now;
        }
    }

    private static string GenerateRaw() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
}

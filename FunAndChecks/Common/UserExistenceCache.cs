using FunAndChecks.Application.Common.Interfaces;
using Microsoft.Extensions.Caching.Memory;

namespace FunAndChecks.Common;

/// <summary>
/// Кэширует положительный результат проверки существования пользователя на 2 минуты,
/// чтобы не выполнять SQL-запрос при каждом авторизованном HTTP-запросе.
/// </summary>
public sealed class UserExistenceCache(IMemoryCache cache) : IUserExistenceCache
{
    private static readonly TimeSpan EntryTtl = TimeSpan.FromMinutes(2);

    public async Task<bool> ExistsAsync(
        Guid userId,
        Func<CancellationToken, Task<bool>> probe,
        CancellationToken ct = default)
    {
        var key = CacheKey(userId);
        if (cache.TryGetValue(key, out bool exists) && exists)
            return true;

        var result = await probe(ct);
        if (result)
            cache.Set(key, true, EntryTtl);

        return result;
    }

    public void Invalidate(Guid userId) => cache.Remove(CacheKey(userId));

    private static string CacheKey(Guid userId) => $"user-exists:{userId:N}";
}

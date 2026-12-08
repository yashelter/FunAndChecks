namespace FunAndChecks.Application.Common.Interfaces;

/// <summary>
/// Кратковременный кэш проверки существования учётной записи пользователя для JWT-аутентификации.
/// </summary>
public interface IUserExistenceCache
{
    Task<bool> ExistsAsync(Guid userId, Func<CancellationToken, Task<bool>> probe, CancellationToken ct = default);

    void Invalidate(Guid userId);
}

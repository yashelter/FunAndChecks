namespace FunAndChecks.Application.Common.Interfaces;

public record AccountResult(bool Succeeded, IReadOnlyCollection<string> Errors)
{
    public static AccountResult Success() => new(true, []);
    public static AccountResult Failure(IEnumerable<string> errors) => new(false, errors.ToArray());
}

public enum LoginStatus
{
    Success,
    InvalidCredentials,
    EmailNotConfirmed,
    LockedOut,
}

public record LoginResult(LoginStatus Status, Guid? UserId);

public record AccountInfo(Guid Id, bool EmailConfirmed);

/// <summary>
/// Работа с учётными записями (email, пароль, роли, коды подтверждения).
/// Реализуется поверх ASP.NET Identity в Infrastructure.
/// Логином служит email.
/// </summary>
public interface IIdentityService
{
    /// <summary>
    /// Создаёт учётную запись с заранее известным Id (общим с доменным профилем).
    /// </summary>
    Task<AccountResult> CreateAccountAsync(
        Guid id,
        string email,
        string password,
        IEnumerable<string> roles,
        bool emailConfirmed,
        CancellationToken cancellationToken = default);

    /// <summary>Создаёт учётную запись с клиентским pre-hash (версия 1) и солью клиента.</summary>
    Task<AccountResult> CreateAccountAsync(
        Guid id,
        string email,
        string password,
        string clientSalt,
        IEnumerable<string> roles,
        bool emailConfirmed,
        CancellationToken cancellationToken = default) =>
        CreateAccountAsync(id, email, password, roles, emailConfirmed, cancellationToken);

    /// <summary>Удаляет учётную запись (компенсация при неудачной регистрации, удаление админа).</summary>
    Task DeleteAccountAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Находит учётную запись по email; null — если нет.</summary>
    Task<AccountInfo?> FindByEmailAsync(string email);

    /// <summary>Возвращает версию схемы пароля и соль для входа (для несуществующих — имитацию v1 без раскрытия наличия).</summary>
    Task<FunAndChecks.Application.Auth.LoginSchemeResponse> GetLoginSchemeAsync(string email, CancellationToken cancellationToken = default) =>
        Task.FromResult(new FunAndChecks.Application.Auth.LoginSchemeResponse(
            FunAndChecks.Application.Auth.PasswordPreHash.LegacyVersion,
            FunAndChecks.Application.Auth.PasswordPreHash.GenerateSalt()));

    /// <summary>Возвращает схему пароля и соль для авторизованного пользователя.</summary>
    Task<FunAndChecks.Application.Auth.LoginSchemeResponse?> GetAccountPasswordSchemeAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<FunAndChecks.Application.Auth.LoginSchemeResponse?>(new FunAndChecks.Application.Auth.LoginSchemeResponse(
            FunAndChecks.Application.Auth.PasswordPreHash.LegacyVersion,
            FunAndChecks.Application.Auth.PasswordPreHash.GenerateSalt()));

    /// <summary>
    /// Проверяет пару email/пароль с учётом lockout-а (защита от перебора)
    /// и обязательного подтверждения почты.
    /// </summary>
    Task<LoginResult> ValidateCredentialsAsync(string email, string password);

    /// <summary>Проверяет учётные данные и при необходимости мигрирует legacy-пароль (v0) в клиентский pre-hash (v1).</summary>
    Task<LoginResult> ValidateCredentialsAsync(
        string email,
        string password,
        string? migratedPassword,
        string? migratedSalt) =>
        ValidateCredentialsAsync(email, password);

    Task<string?> GetEmailAsync(Guid userId);

    Task<string?> GetPreferredCultureAsync(Guid userId);

    Task SetPreferredCultureAsync(Guid userId, string culture);

    /// <summary>Email-адреса по набору Id (для списков). Отсутствующие — без записи в словаре.</summary>
    Task<IReadOnlyDictionary<Guid, string?>> GetEmailsAsync(IEnumerable<Guid> userIds);

    /// <summary>Код подтверждения почты; null — если пользователя нет или почта уже подтверждена.</summary>
    Task<string?> GenerateEmailConfirmationCodeAsync(string email);

    /// <summary>Подтверждает почту по коду.</summary>
    Task<bool> ConfirmEmailAsync(string email, string code);

    /// <summary>Код сброса пароля; null — если пользователя с такой почтой нет.</summary>
    Task<string?> GeneratePasswordResetCodeAsync(string email);

    /// <summary>
    /// Сбрасывает пароль по коду. Успешный сброс дополнительно подтверждает почту
    /// (владение ящиком доказано).
    /// </summary>
    Task<AccountResult> ResetPasswordAsync(string email, string code, string newPassword);

    /// <summary>Сбрасывает пароль по коду с сохранением клиентского pre-hash (v1).</summary>
    Task<AccountResult> ResetPasswordAsync(string email, string code, string newPassword, string? clientSalt) =>
        ResetPasswordAsync(email, code, newPassword);

    /// <summary>Проверяет пароль пользователя (без блокировки за неудачи — запрос уже под лимитом).</summary>
    Task<bool> CheckPasswordAsync(Guid userId, string password);

    /// <summary>Код смены почты, привязанный к новому адресу; null — если пользователя нет.</summary>
    Task<string?> GenerateEmailChangeCodeAsync(Guid userId, string newEmail);

    /// <summary>
    /// Меняет почту (и логин) по коду, отправленному на новый адрес. Возвращает прежний адрес;
    /// null — код неверный или истёк. Занятый адрес — <c>ConflictException</c> «account.email_taken».
    /// </summary>
    Task<string?> ChangeEmailAsync(Guid userId, string newEmail, string code);

    /// <summary>
    /// Редактирование учётки админом: смена email, пароля, разбан и подтверждение.
    /// </summary>
    Task UpdateAccountAdminAsync(Guid userId, string email, string? newPassword);

    /// <summary>Редактирование учётки админом с обновлением клиентской соли (если передан новый v1-пароль).</summary>
    Task UpdateAccountAdminAsync(Guid userId, string email, string? newPassword, string? clientSalt) =>
        UpdateAccountAdminAsync(userId, email, newPassword);

    /// <summary>Страничный поиск всех учётных записей без роли и профиля администратора; только для супер-админа.</summary>
    Task<FunAndChecks.Application.Students.UserAccountPageDto> GetNonAdminAccountsAsync(
        Guid actingAdminId, string? query, int page, int pageSize,
        FunAndChecks.Application.Students.UserAccountStatus? status = null, CancellationToken cancellationToken = default);

    /// <summary>Атомарно удаляет учётную запись, не принадлежащую администратору; только для супер-админа.</summary>
    Task DeleteNonAdminAccountAsync(Guid actingAdminId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Current database roles, independent of potentially stale token claims.</summary>
    Task<IReadOnlyCollection<string>> GetCurrentRolesAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Выдаёт или снимает роль; отзывает refresh-токены, чтобы роль из старого JWT не пережила access-токен.
    /// </summary>
    Task SetRoleAsync(Guid userId, string role, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Accounts currently holding the role in the database.</summary>
    Task<IReadOnlyCollection<Guid>> GetUserIdsInRoleAsync(string role, CancellationToken cancellationToken = default);

    /// <summary>Confirmed active student or administrator; never exposes account email.</summary>
    Task<FunAndChecks.Application.Profiles.ProfileAccountInfo?> GetProfileAccountAsync(Guid userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, FunAndChecks.Application.Profiles.ProfileAccountInfo>> GetProfileAccountsAsync(
        IEnumerable<Guid> userIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FunAndChecks.Application.Profiles.AchievementRecipientAccountDto>> SearchAudienceAsync(
        string term, IReadOnlyCollection<Guid> audience, int limit, CancellationToken cancellationToken = default);

    /// <summary>Global eligible directory for achievement granting, without academic access restrictions.</summary>
    Task<FunAndChecks.Application.Profiles.AchievementRecipientAccountPageDto> SearchAchievementRecipientsAsync(
        string? query, int page, int pageSize, CancellationToken cancellationToken = default);
}

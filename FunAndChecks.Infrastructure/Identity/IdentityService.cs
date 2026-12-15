using FunAndChecks.Application.Common.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using FunAndChecks.Infrastructure.Persistence;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Auth;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Students;
using FunAndChecks.Domain.Constants;
using FunAndChecks.Application.Profiles;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;

namespace FunAndChecks.Infrastructure.Identity;

public class IdentityService(
    UserManager<ApplicationUser> userManager,
    IRefreshTokenService refreshTokenService,
    ApplicationDbContext dbContext,
    IOptions<JwtOptions>? jwtOptions = null) : IIdentityService
{
    private static readonly byte[] EphemeralFallbackKey = RandomNumberGenerator.GetBytes(32);
    // Назначения токенов (провайдер «Email» — EmailCodeTokenProvider — выдаёт одноразовые
    // GUID-коды со сроком жизни 10 минут и лимитом в 3 неверные попытки).
    private const string EmailConfirmationPurpose = "EmailConfirmation";
    private const string PasswordResetPurpose = "ResetPassword";
    // Код смены почты действует только для того адреса, на который его отправили.
    private static string EmailChangePurpose(string newEmail) => "ChangeEmail:" + newEmail.Trim().ToUpperInvariant();

    public Task<AccountResult> CreateAccountAsync(
        Guid id,
        string email,
        string password,
        IEnumerable<string> roles,
        bool emailConfirmed,
        CancellationToken cancellationToken = default) =>
        CreateAccountCoreAsync(id, email, password, clientSalt: null, roles, emailConfirmed, cancellationToken);

    public Task<AccountResult> CreateAccountAsync(
        Guid id,
        string email,
        string password,
        string clientSalt,
        IEnumerable<string> roles,
        bool emailConfirmed,
        CancellationToken cancellationToken = default) =>
        CreateAccountCoreAsync(id, email, password, clientSalt, roles, emailConfirmed, cancellationToken);

    private async Task<AccountResult> CreateAccountCoreAsync(
        Guid id,
        string email,
        string password,
        string? clientSalt,
        IEnumerable<string> roles,
        bool emailConfirmed,
        CancellationToken cancellationToken)
    {
        var user = new ApplicationUser
        {
            Id = id,
            UserName = email,
            Email = email,
            EmailConfirmed = emailConfirmed,
            PasswordVersion = clientSalt is null ? PasswordPreHash.LegacyVersion : PasswordPreHash.CurrentVersion,
            ClientSalt = clientSalt,
        };

        var createResult = await userManager.CreateAsync(user, password);
        if (!createResult.Succeeded)
            return AccountResult.Failure(createResult.Errors.Select(e => e.Description));

        var rolesResult = await userManager.AddToRolesAsync(user, roles);
        if (!rolesResult.Succeeded)
        {
            await userManager.DeleteAsync(user);
            return AccountResult.Failure(rolesResult.Errors.Select(e => e.Description));
        }

        return AccountResult.Success();
    }

    public async Task DeleteAccountAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(id.ToString());
        if (user != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSucceeded(await userManager.DeleteAsync(user), "Account");
        }
    }

    public async Task<UserAccountPageDto> GetNonAdminAccountsAsync(Guid actingAdminId, string? query,
        int page, int pageSize, UserAccountStatus? status = null, CancellationToken cancellationToken = default)
    {
        await EnsureStudentAccountsPermissionAsync(actingAdminId, cancellationToken);
        if (page < 1 || pageSize is < 1 or > 100 || page > int.MaxValue / pageSize)
            throw new FluentValidation.ValidationException("Page must be positive and page size must be between 1 and 100.");

        var accounts = dbContext.Users.AsNoTracking()
            .Where(u => !dbContext.Admins.Any(a => a.Id == u.Id))
            .Where(u => !dbContext.UserRoles.Any(ur => ur.UserId == u.Id && dbContext.Roles.Any(r =>
                r.Id == ur.RoleId && (r.Name == Roles.Admin || r.Name == Roles.SuperAdmin))))
            .Select(u => new
            {
                u.Id,
                FirstName = dbContext.Students.Where(s => s.Id == u.Id).Select(s => s.FirstName).FirstOrDefault(),
                LastName = dbContext.Students.Where(s => s.Id == u.Id).Select(s => s.LastName).FirstOrDefault(),
                u.Email,
                GroupName = dbContext.Students.Where(s => s.Id == u.Id).Select(s => s.Group == null ? null : s.Group.Name).FirstOrDefault(),
                u.EmailConfirmed,
                IsActive = dbContext.Students.Any(s => s.Id == u.Id && s.IsActive),
                HasStudentProfile = dbContext.Students.Any(s => s.Id == u.Id)
            });
        var term = query?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(term))
            accounts = accounts.Where(a => (a.Email != null && a.Email.ToLower().Contains(term)) ||
                ((a.LastName ?? "") + " " + (a.FirstName ?? "")).ToLower().Contains(term) ||
                ((a.FirstName ?? "") + " " + (a.LastName ?? "")).ToLower().Contains(term));

        accounts = status switch
        {
            null => accounts,
            UserAccountStatus.Active => accounts.Where(a => a.EmailConfirmed && a.HasStudentProfile && a.IsActive),
            UserAccountStatus.PendingEmail => accounts.Where(a => !a.EmailConfirmed),
            UserAccountStatus.NoProfile => accounts.Where(a => a.EmailConfirmed && !a.HasStudentProfile),
            UserAccountStatus.Inactive => accounts.Where(a => a.EmailConfirmed && a.HasStudentProfile && !a.IsActive),
            _ => throw new FluentValidation.ValidationException("Unknown account status.")
        };

        var total = await accounts.CountAsync(cancellationToken);
        var items = await accounts.OrderBy(a => a.LastName).ThenBy(a => a.FirstName).ThenBy(a => a.Email).ThenBy(a => a.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(a => new UserAccountDto(a.Id, a.FirstName, a.LastName, a.Email, a.GroupName,
                a.EmailConfirmed, a.IsActive, a.HasStudentProfile)).ToListAsync(cancellationToken);
        return new UserAccountPageDto(items, total, page, pageSize);
    }

    public Task DeleteNonAdminAccountAsync(Guid actingAdminId, Guid userId, CancellationToken cancellationToken = default) =>
        dbContext.ExecuteSerializableAsync(async ct =>
        {
            await EnsureStudentAccountsPermissionAsync(actingAdminId, ct);
            var isProtected = await dbContext.Admins.AnyAsync(a => a.Id == userId, ct) ||
                await dbContext.UserRoles.AnyAsync(ur => ur.UserId == userId && dbContext.Roles.Any(r =>
                    r.Id == ur.RoleId && (r.Name == Roles.Admin || r.Name == Roles.SuperAdmin)), ct);
            if (isProtected)
                throw new ForbiddenException("Administrator accounts cannot be deleted here.", "account.admin_protected");

            var account = await userManager.FindByIdAsync(userId.ToString())
                ?? throw new NotFoundException("User account not found.", "account.not_found");
            var deleted = await userManager.DeleteAsync(account);
            EnsureSucceeded(deleted, "Account");
        }, cancellationToken);

    private Task EnsureStudentAccountsPermissionAsync(Guid actingAdminId, CancellationToken cancellationToken) =>
        AdminPermissionService.EnsureAsync(dbContext, this, actingAdminId, AdminPermissions.STUDENT_ACCOUNTS, cancellationToken);

    public async Task<AccountInfo?> FindByEmailAsync(string email)
    {
        var user = await userManager.FindByEmailAsync(email);
        return user is null ? null : new AccountInfo(user.Id, user.EmailConfirmed);
    }

    public async Task<LoginSchemeResponse> GetLoginSchemeAsync(string email, CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user is null)
            return new LoginSchemeResponse(PasswordPreHash.CurrentVersion, PasswordPreHash.DeriveFakeSalt(email, FakeSaltKey()));

        if (user.PasswordVersion == PasswordPreHash.CurrentVersion && PasswordPreHash.IsValidSalt(user.ClientSalt))
            return new LoginSchemeResponse(PasswordPreHash.CurrentVersion, user.ClientSalt!);

        return new LoginSchemeResponse(PasswordPreHash.LegacyVersion, PasswordPreHash.GenerateSalt());
    }

    public async Task<LoginSchemeResponse?> GetAccountPasswordSchemeAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null)
            return null;

        if (user.PasswordVersion == PasswordPreHash.CurrentVersion && PasswordPreHash.IsValidSalt(user.ClientSalt))
            return new LoginSchemeResponse(PasswordPreHash.CurrentVersion, user.ClientSalt!);

        return new LoginSchemeResponse(PasswordPreHash.LegacyVersion, PasswordPreHash.GenerateSalt());
    }

    public Task<LoginResult> ValidateCredentialsAsync(string email, string password) =>
        ValidateCredentialsAsync(email, password, migratedPassword: null, migratedSalt: null);

    public async Task<LoginResult> ValidateCredentialsAsync(string email, string password, string? migratedPassword, string? migratedSalt)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user == null)
            return new LoginResult(LoginStatus.InvalidCredentials, null);

        if (await userManager.IsLockedOutAsync(user))
            return new LoginResult(LoginStatus.LockedOut, null);

        if (!await userManager.CheckPasswordAsync(user, password))
        {
            // Счётчик неудач + автоблокировка средствами Identity (защита от перебора).
            await userManager.AccessFailedAsync(user);
            return await userManager.IsLockedOutAsync(user)
                ? new LoginResult(LoginStatus.LockedOut, null)
                : new LoginResult(LoginStatus.InvalidCredentials, null);
        }

        if (!await userManager.IsEmailConfirmedAsync(user))
            return new LoginResult(LoginStatus.EmailNotConfirmed, null);

        // Тихая ленивая миграция legacy-аккаунта (v0 -> v1): один раз после успешной проверки исходного пароля.
        if (user.PasswordVersion == PasswordPreHash.LegacyVersion
            && PasswordPreHash.IsValidVerifier(migratedPassword)
            && PasswordPreHash.IsValidSalt(migratedSalt))
        {
            await dbContext.ExecuteSerializableAsync(async _ =>
            {
                var tracked = await userManager.FindByIdAsync(user.Id.ToString());
                if (tracked is not { PasswordVersion: PasswordPreHash.LegacyVersion })
                    return;

                tracked.PasswordHash = userManager.PasswordHasher.HashPassword(tracked, migratedPassword!);
                tracked.PasswordVersion = PasswordPreHash.CurrentVersion;
                tracked.ClientSalt = migratedSalt;
                EnsureSucceeded(await userManager.UpdateAsync(tracked), "Password");
            });
        }

        await userManager.ResetAccessFailedCountAsync(user);
        return new LoginResult(LoginStatus.Success, user.Id);
    }

    private byte[] FakeSaltKey()
    {
        var configured = jwtOptions?.Value.Key;
        return string.IsNullOrEmpty(configured) ? EphemeralFallbackKey : Encoding.UTF8.GetBytes(configured);
    }

    public async Task<string?> GetEmailAsync(Guid userId)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        return user?.Email;
    }

    public async Task<string?> GetPreferredCultureAsync(Guid userId)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        return user?.PreferredCulture;
    }

    public async Task SetPreferredCultureAsync(Guid userId, string culture)
    {
        var user = await userManager.FindByIdAsync(userId.ToString())
                   ?? throw new FunAndChecks.Application.Common.Exceptions.NotFoundException("User account not found.", "account.not_found");
        user.PreferredCulture = culture;
        var result = await userManager.UpdateAsync(user);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
    }

    public async Task<IReadOnlyDictionary<Guid, string?>> GetEmailsAsync(IEnumerable<Guid> userIds)
    {
        var ids = userIds.ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string?>();

        return await userManager.Users
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Email);
    }

    public async Task<string?> GenerateEmailConfirmationCodeAsync(string email)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user == null || user.EmailConfirmed)
            return null;

        return await userManager.GenerateUserTokenAsync(
            user, TokenOptions.DefaultEmailProvider, EmailConfirmationPurpose);
    }

    public async Task<bool> ConfirmEmailAsync(string email, string code)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user == null)
            return false;

        if (user.EmailConfirmed)
            return true;

        var valid = await userManager.VerifyUserTokenAsync(
            user, TokenOptions.DefaultEmailProvider, EmailConfirmationPurpose, code);
        if (!valid)
            return false;

        user.EmailConfirmed = true;
        var result = await userManager.UpdateAsync(user);
        return result.Succeeded;
    }

    public async Task<string?> GeneratePasswordResetCodeAsync(string email)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user == null)
            return null;

        return await userManager.GenerateUserTokenAsync(
            user, TokenOptions.DefaultEmailProvider, PasswordResetPurpose);
    }

    public Task<AccountResult> ResetPasswordAsync(string email, string code, string newPassword) =>
        ResetPasswordAsync(email, code, newPassword, clientSalt: null);

    public async Task<AccountResult> ResetPasswordAsync(string email, string code, string newPassword, string? clientSalt)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user == null)
            return AccountResult.Failure(["Invalid or expired reset code."]);

        var valid = await userManager.VerifyUserTokenAsync(
            user, TokenOptions.DefaultEmailProvider, PasswordResetPurpose, code);
        if (!valid)
            return AccountResult.Failure(["Invalid or expired reset code."]);

        AccountResult outcome = AccountResult.Success();
        await dbContext.ExecuteSerializableAsync(async _ =>
        {
            var resetResult = await userManager.ResetPasswordAsync(user, code, newPassword);
            if (!resetResult.Succeeded)
            {
                outcome = AccountResult.Failure(resetResult.Errors.Select(e => e.Description));
                return;
            }

            user.EmailConfirmed = true;
            user.PasswordVersion = clientSalt is null ? PasswordPreHash.LegacyVersion : PasswordPreHash.CurrentVersion;
            user.ClientSalt = clientSalt;
            var updateResult = await userManager.UpdateAsync(user);
            if (!updateResult.Succeeded)
                throw new InvalidOperationException(string.Join("; ", updateResult.Errors.Select(e => e.Description)));

            var unlockResult = await userManager.ResetAccessFailedCountAsync(user);
            if (!unlockResult.Succeeded)
                throw new InvalidOperationException(string.Join("; ", unlockResult.Errors.Select(e => e.Description)));
        });

        return outcome;
    }

    public async Task<bool> CheckPasswordAsync(Guid userId, string password)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        return user is not null && await userManager.CheckPasswordAsync(user, password);
    }

    public async Task<string?> GenerateEmailChangeCodeAsync(Guid userId, string newEmail)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        return user is null ? null
            : await userManager.GenerateUserTokenAsync(user, TokenOptions.DefaultEmailProvider, EmailChangePurpose(newEmail));
    }

    public async Task<string?> ChangeEmailAsync(Guid userId, string newEmail, string code)
    {
        string? oldEmail = null;
        await dbContext.ExecuteSerializableAsync(async _ =>
        {
            oldEmail = null;
            var user = await userManager.FindByIdAsync(userId.ToString());
            if (user is null || !await userManager.VerifyUserTokenAsync(
                    user, TokenOptions.DefaultEmailProvider, EmailChangePurpose(newEmail), code))
                return;

            var existing = await userManager.FindByEmailAsync(newEmail);
            if (existing is not null && existing.Id != userId)
                throw new ConflictException($"Email '{newEmail}' is already taken.", "account.email_taken");

            var previous = user.Email;
            user.Email = newEmail.Trim();
            user.UserName = newEmail.Trim();
            // Владение новым ящиком доказано кодом из письма.
            user.EmailConfirmed = true;
            EnsureSucceeded(await userManager.UpdateAsync(user), "NewEmail");
            // Новый штамп гасит все выданные ранее коды (в том числе этот).
            EnsureSucceeded(await userManager.UpdateSecurityStampAsync(user), "NewEmail");
            oldEmail = previous ?? "";
        });
        return oldEmail;
    }

    public Task UpdateAccountAdminAsync(Guid userId, string email, string? newPassword) =>
        UpdateAccountAdminAsync(userId, email, newPassword, clientSalt: null);

    public async Task UpdateAccountAdminAsync(Guid userId, string email, string? newPassword, string? clientSalt)
    {
        await dbContext.ExecuteSerializableAsync(async _ =>
        {
            var user = await userManager.FindByIdAsync(userId.ToString());
            if (user == null)
                throw new FunAndChecks.Application.Common.Exceptions.NotFoundException($"User {userId} not found.");

            if (!string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase))
            {
                var existing = await userManager.FindByEmailAsync(email);
                if (existing != null && existing.Id != userId)
                    throw new FunAndChecks.Application.Common.Exceptions.ConflictException(
                        $"Email '{email}' is already taken.", "account.email_taken");
                user.Email = email;
                user.UserName = email;
            }

            user.EmailConfirmed = true;
            if (!string.IsNullOrEmpty(newPassword))
            {
                user.PasswordVersion = clientSalt is null ? PasswordPreHash.LegacyVersion : PasswordPreHash.CurrentVersion;
                user.ClientSalt = clientSalt;
            }
            var updateResult = await userManager.UpdateAsync(user);
            EnsureSucceeded(updateResult, "Account");

            if (!string.IsNullOrEmpty(newPassword))
            {
                var resetToken = await userManager.GeneratePasswordResetTokenAsync(user);
                var passwordResult = await userManager.ResetPasswordAsync(user, resetToken, newPassword);
                EnsureSucceeded(passwordResult, "Password");
            }

            EnsureSucceeded(await userManager.SetLockoutEndDateAsync(user, null), "Account");
            EnsureSucceeded(await userManager.ResetAccessFailedCountAsync(user), "Account");
            await refreshTokenService.RevokeAllAsync(userId);
        });
    }

    private static void EnsureSucceeded(IdentityResult result, string property)
    {
        if (result.Succeeded)
            return;

        throw new FluentValidation.ValidationException(result.Errors.Select(e =>
            new FluentValidation.Results.ValidationFailure(property, e.Description)).ToList());
    }

    public async Task<IReadOnlyCollection<string>> GetCurrentRolesAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await (from membership in dbContext.UserRoles.AsNoTracking()
            join role in dbContext.Roles.AsNoTracking() on membership.RoleId equals role.Id
            where membership.UserId == userId && role.Name != null
            select role.Name!).ToListAsync(cancellationToken);

    public async Task SetRoleAsync(Guid userId, string role, bool enabled, CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(userId.ToString())
                   ?? throw new FunAndChecks.Application.Common.Exceptions.NotFoundException($"User {userId} not found.");

        if (await userManager.IsInRoleAsync(user, role) == enabled)
            return;

        var result = enabled
            ? await userManager.AddToRoleAsync(user, role)
            : await userManager.RemoveFromRoleAsync(user, role);
        EnsureSucceeded(result, "Role");
        await refreshTokenService.RevokeAllAsync(userId);
    }

    public async Task<IReadOnlyCollection<Guid>> GetUserIdsInRoleAsync(string role, CancellationToken cancellationToken = default) =>
        await (from membership in dbContext.UserRoles.AsNoTracking()
            join r in dbContext.Roles.AsNoTracking() on membership.RoleId equals r.Id
            where r.Name == role
            select membership.UserId).Distinct().ToListAsync(cancellationToken);

    public Task<ProfileAccountInfo?> GetProfileAccountAsync(Guid userId, CancellationToken cancellationToken = default) =>
        EligibleProfiles().Where(p => p.UserId == userId)
            .Select(p => new ProfileAccountInfo(p.UserId, p.FirstName, p.LastName, p.GroupName, p.IsAdmin))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, ProfileAccountInfo>> GetProfileAccountsAsync(IEnumerable<Guid> userIds,
        CancellationToken cancellationToken = default)
    {
        var ids = userIds.Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, ProfileAccountInfo>();
        return await EligibleProfiles().Where(p => ids.Contains(p.UserId))
            .Select(p => new ProfileAccountInfo(p.UserId, p.FirstName, p.LastName, p.GroupName, p.IsAdmin))
            .ToDictionaryAsync(p => p.UserId, cancellationToken);
    }

    public async Task<AchievementRecipientAccountPageDto> SearchAchievementRecipientsAsync(string? query, int page,
        int pageSize, CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize is < 1 or > 100 || page > int.MaxValue / pageSize)
            throw new FluentValidation.ValidationException("Page must be positive and page size must be between 1 and 100.");
        IQueryable<ProfileDirectoryRow> profiles = MatchingProfiles(query);
        var count = await profiles.CountAsync(cancellationToken);
        var items = await profiles.OrderBy(p => p.LastName).ThenBy(p => p.FirstName).ThenBy(p => p.UserId)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(p => new AchievementRecipientAccountDto(p.UserId, p.LastName + " " + p.FirstName, p.GroupName, p.IsAdmin))
            .ToListAsync(cancellationToken);
        return new(items, count, page, pageSize);
    }

    public async Task<IReadOnlyList<AchievementRecipientAccountDto>> SearchAudienceAsync(
        string term, IReadOnlyCollection<Guid> audience, int limit, CancellationToken cancellationToken = default)
    {
        return await MatchingProfiles(term).Where(p => audience.Contains(p.UserId))
            .OrderBy(p => p.LastName).ThenBy(p => p.FirstName).ThenBy(p => p.UserId)
            .Take(limit)
            .Select(p => new AchievementRecipientAccountDto(p.UserId, p.LastName + " " + p.FirstName, p.GroupName, p.IsAdmin))
            .ToListAsync(cancellationToken);
    }

    private IQueryable<ProfileDirectoryRow> MatchingProfiles(string? query)
    {
        IQueryable<ProfileDirectoryRow> profiles = EligibleProfiles();
        string? term = query?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(term))
        {
            profiles = profiles.Where(p => (p.LastName + " " + p.FirstName).ToLower().Contains(term) ||
                (p.FirstName + " " + p.LastName).ToLower().Contains(term) ||
                (p.GroupName != null && p.GroupName.ToLower().Contains(term)));
        }
        return profiles;
    }

    private IQueryable<ProfileDirectoryRow> EligibleProfiles() => dbContext.Users.AsNoTracking()
        .Where(u => u.EmailConfirmed && (dbContext.Admins.Any(a => a.Id == u.Id) ||
            dbContext.Students.Any(s => s.Id == u.Id && s.IsActive)))
        .Select(u => new ProfileDirectoryRow
        {
            UserId = u.Id,
            FirstName = dbContext.Admins.Where(a => a.Id == u.Id).Select(a => a.FirstName).FirstOrDefault() ??
                dbContext.Students.Where(s => s.Id == u.Id).Select(s => s.FirstName).FirstOrDefault()!,
            LastName = dbContext.Admins.Where(a => a.Id == u.Id).Select(a => a.LastName).FirstOrDefault() ??
                dbContext.Students.Where(s => s.Id == u.Id).Select(s => s.LastName).FirstOrDefault()!,
            GroupName = dbContext.Admins.Any(a => a.Id == u.Id) ? null :
                dbContext.Students.Where(s => s.Id == u.Id).Select(s => s.Group == null ? null : s.Group.Name).FirstOrDefault(),
            IsAdmin = dbContext.Admins.Any(a => a.Id == u.Id) || dbContext.UserRoles.Any(ur => ur.UserId == u.Id &&
                dbContext.Roles.Any(r => r.Id == ur.RoleId && (r.Name == Roles.Admin || r.Name == Roles.SuperAdmin)))
        });

    private sealed class ProfileDirectoryRow
    {
        public Guid UserId { get; init; }
        public string FirstName { get; init; } = "";
        public string LastName { get; init; } = "";
        public string? GroupName { get; init; }
        public bool IsAdmin { get; init; }
    }
}

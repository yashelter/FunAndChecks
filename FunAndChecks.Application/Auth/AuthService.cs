using FunAndChecks.Application.Queues;
using FluentValidation;
using FunAndChecks.Application.Common;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Domain.Constants;
using FunAndChecks.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace FunAndChecks.Application.Auth;

public class AuthService(
    IApplicationDbContext db,
    IIdentityService identityService,
    ITokenService tokenService,
    IRefreshTokenService refreshTokenService,
    IEmailSender emailSender,
    IEmailTemplateRenderer emailTemplates,
    IEmailThrottle emailThrottle,
    IResultsCacheService resultsCacheService,
    IValidator<RegisterStudentRequest> registerValidator,
    IValidator<ResetPasswordRequest> resetPasswordValidator,
    ILogger<AuthService> logger,
    IQueueAutoFillService? queueAutoFill = null,
    IValidator<DerivePasswordVerifierRequest>? deriveVerifierValidator = null,
    IValidator<LoginRequest>? loginValidator = null,
    IValidator<LoginSchemeRequest>? loginSchemeValidator = null,
    IValidator<ConfirmEmailRequest>? confirmEmailValidator = null,
    IUserExistenceCache? userExistenceCache = null)
    : IAuthService
{
    public async Task<Guid> RegisterStudentAsync(RegisterStudentRequest request, CancellationToken cancellationToken = default)
    {
        await registerValidator.ValidateAndThrowAsync(request, cancellationToken);
        EnsureEmailNotThrottled(request.Email);

        var groupExists = await db.Groups.AnyAsync(g => g.Id == request.GroupId, cancellationToken);
        if (!groupExists)
            throw new NotFoundException($"Group with ID {request.GroupId} not found.");

        // Повторная регистрация на тот же email: подтверждённый занят, неподтверждённый — затираем.
        var existing = await identityService.FindByEmailAsync(request.Email);
        if (existing is not null)
        {
            if (existing.EmailConfirmed)
            {
                var template = emailTemplates.Render(EmailTemplateKind.ExistingAccount,
                    await GetRecipientCultureAsync(existing.Id));
                await emailSender.SendAsync(
                    request.Email,
                    template.Subject,
                    template.HtmlBody,
                    cancellationToken);
                return Guid.Empty;
            }

            await DeleteAccountAndProfileAsync(existing.Id, cancellationToken);
        }

        var studentId = Guid.NewGuid();
        var accountResult = request.ClientSalt is { } clientSalt
            ? await identityService.CreateAccountAsync(
                studentId,
                request.Email,
                request.Password,
                clientSalt,
                [Roles.Student],
                emailConfirmed: false,
                cancellationToken)
            : await identityService.CreateAccountAsync(
                studentId,
                request.Email,
                request.Password,
                [Roles.Student],
                emailConfirmed: false,
                cancellationToken);

        if (!accountResult.Succeeded)
        {
            var failures = accountResult.Errors.Select(e => new FluentValidation.Results.ValidationFailure("Password", e));
            throw new ValidationException(failures);
        }

        try
        {
            await identityService.SetPreferredCultureAsync(studentId, CurrentSupportedCulture());
            db.Students.Add(new Student
            {
                Id = studentId,
                FirstName = request.FirstName,
                LastName = request.LastName,
                GroupId = request.GroupId,
                IsActive = false,
                CreatedAt = DateTime.UtcNow,
                PrivacyPolicyAcceptedAt = request.AcceptedPrivacyPolicy ? DateTime.UtcNow : null,
                TermsAcceptedAt = request.AcceptedTerms ? DateTime.UtcNow : null,
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Компенсация: профиль не создался — учётную запись не оставляем.
            await identityService.DeleteAccountAsync(studentId, CancellationToken.None);
            userExistenceCache?.Invalidate(studentId);
            throw;
        }

        try
        {
            await SendConfirmationCodeAsync(request.Email, cancellationToken);
        }
        catch (EmailDeliveryException)
        {
            // Письмо на этот адрес не доставить никогда — аккаунт-сироту не оставляем.
            await DeleteAccountAndProfileAsync(studentId, CancellationToken.None);
            throw;
        }

        return studentId;
    }

    public async Task ConfirmEmailAsync(ConfirmEmailRequest request, CancellationToken cancellationToken = default)
    {
        await (confirmEmailValidator ?? new ConfirmEmailRequestValidator()).ValidateAndThrowAsync(request, cancellationToken);
        if (!await identityService.ConfirmEmailAsync(request.Email, request.Code))
            throw new ForbiddenException("Invalid or expired confirmation code.", "auth.invalid_confirmation_code");

        // Активируем профиль студента — теперь он виден в рейтинге и не подлежит очистке.
        var account = await identityService.FindByEmailAsync(request.Email);
        if (account is not null)
            await ActivateStudentAsync(account.Id, cancellationToken);
    }

    /// <summary>
    /// Первая активация студента после подтверждения почты (кодом или сбросом пароля): профиль попадает
    /// в таблицы результатов, а сам студент — в уже созданные авто-очереди своей группы.
    /// </summary>
    private async Task ActivateStudentAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var student = await db.Students.FindAsync([accountId], cancellationToken);
        if (student is not { IsActive: false })
            return;

        student.IsActive = true;
        await db.SaveChangesAsync(cancellationToken);
        try
        {
            var subjectIds = await db.GroupSubjects
                .Where(gs => gs.GroupId == student.GroupId)
                .Select(gs => gs.SubjectId)
                .ToListAsync(cancellationToken);

            foreach (var subjectId in subjectIds)
            {
                resultsCacheService.Invalidate(subjectId);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to invalidate cache");
        }

        // Подтвердился после создания авто-очереди своей группы — встаёт в неё сам.
        if (queueAutoFill is not null)
            await queueAutoFill.EnrollAsync(student.Id, cancellationToken);
    }

    public async Task ResendConfirmationAsync(ResendConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        // Apply the same observable throttling behavior even when the account does not exist.
        EnsureEmailNotThrottled(request.Email);
        var code = await identityService.GenerateEmailConfirmationCodeAsync(request.Email);

        // Намеренно не сообщаем, существует ли такая почта.
        if (code == null)
            return;

        var account = await identityService.FindByEmailAsync(request.Email);
        var template = emailTemplates.Render(EmailTemplateKind.Confirmation,
            account is null ? CurrentSupportedCulture() : await GetRecipientCultureAsync(account.Id), code, request.Email);
        await emailSender.SendAsync(request.Email, template.Subject, template.HtmlBody, cancellationToken);
    }

    public async Task<LoginSchemeResponse> GetLoginSchemeAsync(LoginSchemeRequest request, CancellationToken cancellationToken = default)
    {
        await (loginSchemeValidator ?? new LoginSchemeRequestValidator()).ValidateAndThrowAsync(request, cancellationToken);
        return await identityService.GetLoginSchemeAsync(request.Email.Trim(), cancellationToken);
    }

    public DerivePasswordVerifierResponse DeriveVerifier(DerivePasswordVerifierRequest request)
    {
        (deriveVerifierValidator ?? new DerivePasswordVerifierRequestValidator()).ValidateAndThrow(request);
        var salt = string.IsNullOrWhiteSpace(request.Salt) ? PasswordPreHash.GenerateSalt() : request.Salt.Trim();
        var verifier = PasswordPreHash.DeriveVerifier(request.Password, salt);
        return new DerivePasswordVerifierResponse(
            verifier,
            salt,
            PasswordPreHash.AlgorithmName,
            PasswordPreHash.DomainPrefix,
            PasswordPreHash.Iterations,
            PasswordPreHash.KeyBytes);
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        await (loginValidator ?? new LoginRequestValidator()).ValidateAndThrowAsync(request, cancellationToken);
        var result = request.MigratedPassword is not null && request.MigratedSalt is not null
            ? await identityService.ValidateCredentialsAsync(request.Email, request.Password, request.MigratedPassword, request.MigratedSalt)
            : await identityService.ValidateCredentialsAsync(request.Email, request.Password);

        return result.Status switch
        {
            LoginStatus.Success => await IssueTokensAsync(result.UserId!.Value, cancellationToken),
            LoginStatus.EmailNotConfirmed => throw new ForbiddenException("Email is not confirmed. Check your inbox for the confirmation code.", "auth.email_not_confirmed"),
            LoginStatus.LockedOut => throw new ForbiddenException("Account is temporarily locked due to too many failed attempts. Try again later.", "auth.account_locked"),
            _ => throw new ForbiddenException("Invalid credentials.", "auth.invalid_credentials"),
        };
    }

    public async Task<AuthResponse> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken = default)
    {
        var rotation = await refreshTokenService.RotateAsync(request.RefreshToken, request.RetrySecret, cancellationToken)
                       ?? throw new ForbiddenException("Invalid or expired refresh token.");

        // Новый access выпускается с актуальными ролями; если права сняты/аккаунт удалён —
        // refresh уже был бы отозван (каскад/RevokeAll), и RotateAsync вернул бы null.
        var accessToken = await tokenService.CreateTokenAsync(rotation.UserId);
        return new AuthResponse(accessToken, rotation.NewRefreshToken);
    }

    public Task LogoutAsync(RefreshRequest request, CancellationToken cancellationToken = default) =>
        refreshTokenService.RevokeAsync(request.RefreshToken, cancellationToken);

    public async Task<PrivacyPolicyStatusDto> GetPrivacyPolicyStatusAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var student = await db.Students.FindAsync([userId], cancellationToken);
        if (student is null)
        {
            // Админа (преподавателя) создаёт суперадмин, отдельного согласия он не даёт —
            // основание обработки другое. Считаем согласие данным.
            if (await db.Admins.AnyAsync(a => a.Id == userId, cancellationToken))
                return new PrivacyPolicyStatusDto(Accepted: true, AcceptedAt: null, TermsAccepted: true, TermsAcceptedAt: null);

            throw new NotFoundException($"User with ID {userId} not found.");
        }

        return new PrivacyPolicyStatusDto(
            Accepted: student.PrivacyPolicyAcceptedAt.HasValue,
            AcceptedAt: student.PrivacyPolicyAcceptedAt,
            TermsAccepted: student.TermsAcceptedAt.HasValue,
            TermsAcceptedAt: student.TermsAcceptedAt);
    }

    public async Task AcceptLegalAsync(Guid userId, AcceptLegalRequest request, CancellationToken cancellationToken = default)
    {
        var student = await db.Students.FindAsync([userId], cancellationToken);
        if (student is null)
        {
            // Админу согласие не требуется — принимать нечего.
            if (await db.Admins.AnyAsync(a => a.Id == userId, cancellationToken))
                return;

            throw new NotFoundException($"User with ID {userId} not found.");
        }

        bool save = false;
        if (request.AcceptedPrivacyPolicy && !student.PrivacyPolicyAcceptedAt.HasValue)
        {
            student.PrivacyPolicyAcceptedAt = DateTime.UtcNow;
            save = true;
        }
        if (request.AcceptedTerms && !student.TermsAcceptedAt.HasValue)
        {
            student.TermsAcceptedAt = DateTime.UtcNow;
            save = true;
        }
        if (save)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<AuthResponse> IssueTokensAsync(Guid userId, CancellationToken cancellationToken)
    {
        var accessToken = await tokenService.CreateTokenAsync(userId);
        var refreshToken = await refreshTokenService.IssueAsync(userId, cancellationToken);
        return new AuthResponse(accessToken, refreshToken);
    }

    public async Task ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken cancellationToken = default)
    {
        // Throttle before lookup so 202/429 cannot be used to enumerate accounts.
        EnsureEmailNotThrottled(request.Email);
        var code = await identityService.GeneratePasswordResetCodeAsync(request.Email);

        // Намеренно не сообщаем, существует ли такая почта.
        if (code == null)
        {
            logger.LogInformation("Password reset requested for unknown email.");
            return;
        }

        var account = await identityService.FindByEmailAsync(request.Email);
        var template = emailTemplates.Render(EmailTemplateKind.PasswordReset,
            account is null ? CurrentSupportedCulture() : await GetRecipientCultureAsync(account.Id), code, request.Email);
        await emailSender.SendAsync(request.Email, template.Subject, template.HtmlBody, cancellationToken);
    }

    public async Task ResetPasswordAsync(ResetPasswordRequest request, CancellationToken cancellationToken = default)
    {
        await resetPasswordValidator.ValidateAndThrowAsync(request, cancellationToken);

        await db.ExecuteSerializableAsync(async ct =>
        {
            // Сброс по коду из письма подтверждает почту. Запоминаем, была ли она подтверждена до него:
            // только тогда студента нужно активировать (деактивированного преподавателем сброс не возвращает).
            var before = await identityService.FindByEmailAsync(request.Email);
            var result = request.ClientSalt is { } clientSalt
                ? await identityService.ResetPasswordAsync(request.Email, request.Code, request.NewPassword, clientSalt)
                : await identityService.ResetPasswordAsync(request.Email, request.Code, request.NewPassword);
            if (!result.Succeeded)
                throw new ForbiddenException("Invalid or expired reset code, or the password does not meet requirements.", "auth.invalid_reset_code");

            // Смена пароля обесценивает все ранее выданные refresh-токены (защита при компрометации).
            var account = await identityService.FindByEmailAsync(request.Email);
            if (account is not null)
            {
                await refreshTokenService.RevokeAllAsync(account.Id, ct);
                if (before is { EmailConfirmed: false })
                    await ActivateStudentAsync(account.Id, ct);
            }
        }, cancellationToken);
    }

    private async Task SendConfirmationCodeAsync(string email, CancellationToken cancellationToken)
    {
        var code = await identityService.GenerateEmailConfirmationCodeAsync(email);
        if (code == null)
            return; // почты нет или она уже подтверждена

        var account = await identityService.FindByEmailAsync(email);
        var template = emailTemplates.Render(EmailTemplateKind.Confirmation,
            account is null ? CurrentSupportedCulture() : await GetRecipientCultureAsync(account.Id), code, email);
        await emailSender.SendAsync(email, template.Subject, template.HtmlBody, cancellationToken);
    }

    private void EnsureEmailNotThrottled(string email)
    {
        if (!emailThrottle.TryAcquire(email, out var retryAfter))
            throw new RateLimitException(
                $"Email can be sent once per minute. Retry in {Math.Ceiling(retryAfter.TotalSeconds)} seconds.",
                "email.rate_limited",
                new Dictionary<string, object?> { ["retryAfterSeconds"] = Math.Ceiling(retryAfter.TotalSeconds) });
    }

    private async Task DeleteAccountAndProfileAsync(Guid id, CancellationToken cancellationToken)
    {
        var student = await db.Students.FindAsync([id], cancellationToken);
        if (student is not null)
        {
            db.Students.Remove(student);
            await db.SaveChangesAsync(cancellationToken);
        }

        await identityService.DeleteAccountAsync(id, cancellationToken);
        userExistenceCache?.Invalidate(id);
    }

    private async Task<string> GetRecipientCultureAsync(Guid userId)
    {
        var preferred = await identityService.GetPreferredCultureAsync(userId);
        return SupportedCultures.TryNormalize(preferred) ?? CurrentSupportedCulture();
    }

    private static string CurrentSupportedCulture() => SupportedCultures.Normalize(CultureInfo.CurrentUICulture.Name);
}

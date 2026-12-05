using FluentValidation;

namespace FunAndChecks.Application.Auth;

public class RegisterStudentRequestValidator : AbstractValidator<RegisterStudentRequest>
{
    public RegisterStudentRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(6).MaximumLength(128);
        RuleFor(x => x.GroupId).GreaterThan(0);
        // Пользовательское соглашение (licence/agreement.md) принимается всегда; одна галочка ставит обе отметки.
        RuleFor(x => x.AcceptedPrivacyPolicy).Equal(true).WithMessage("Необходимо принять пользовательское соглашение");
        RuleFor(x => x.AcceptedTerms).Equal(true).WithMessage("Необходимо принять пользовательское соглашение");
        When(x => x.ClientSalt is not null, () =>
        {
            RuleFor(x => x.ClientSalt).Must(PasswordPreHash.IsValidSalt)
                .WithMessage("ClientSalt must be 16 bytes encoded as Base64.");
            RuleFor(x => x.Password).Must(PasswordPreHash.IsValidVerifier)
                .WithMessage("Password verifier must be 32 bytes encoded as Base64.");
        });
    }
}

public class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Code).NotEmpty().MaximumLength(64);
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(6).MaximumLength(128);
        When(x => x.ClientSalt is not null, () =>
        {
            RuleFor(x => x.ClientSalt).Must(PasswordPreHash.IsValidSalt)
                .WithMessage("ClientSalt must be 16 bytes encoded as Base64.");
            RuleFor(x => x.NewPassword).Must(PasswordPreHash.IsValidVerifier)
                .WithMessage("NewPassword verifier must be 32 bytes encoded as Base64.");
        });
    }
}

public class ConfirmEmailRequestValidator : AbstractValidator<ConfirmEmailRequest>
{
    public ConfirmEmailRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.Code).NotEmpty().MaximumLength(64);
    }
}

public class DerivePasswordVerifierRequestValidator : AbstractValidator<DerivePasswordVerifierRequest>
{
    public DerivePasswordVerifierRequestValidator()
    {
        RuleFor(x => x.Password).NotEmpty().MinimumLength(6).MaximumLength(128);
        RuleFor(x => x.Salt)
            .Must(PasswordPreHash.IsValidSalt)
            .When(x => !string.IsNullOrWhiteSpace(x.Salt))
            .WithMessage("Salt must be 16 bytes encoded as Base64.");
    }
}

public class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        When(x => !string.IsNullOrWhiteSpace(x.MigratedPassword) || !string.IsNullOrWhiteSpace(x.MigratedSalt), () =>
        {
            RuleFor(x => x.MigratedPassword).Must(PasswordPreHash.IsValidVerifier)
                .WithMessage("MigratedPassword must be 32 bytes encoded as Base64.");
            RuleFor(x => x.MigratedSalt).Must(PasswordPreHash.IsValidSalt)
                .WithMessage("MigratedSalt must be 16 bytes encoded as Base64.");
        });
    }
}

public class LoginSchemeRequestValidator : AbstractValidator<LoginSchemeRequest>
{
    public LoginSchemeRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
    }
}

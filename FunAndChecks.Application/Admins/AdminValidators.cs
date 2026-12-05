using FluentValidation;
using FunAndChecks.Application.Auth;
using FunAndChecks.Application.Common.Validation;

namespace FunAndChecks.Application.Admins;

public class CreateAdminRequestValidator : AbstractValidator<CreateAdminRequest>
{
    public CreateAdminRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(6).MaximumLength(128);
        RuleFor(x => x.Color).HexColor();
        RuleFor(x => x.Letter).MaximumLength(8);
        When(x => x.ClientSalt is not null, () =>
        {
            RuleFor(x => x.ClientSalt).Must(PasswordPreHash.IsValidSalt)
                .WithMessage("ClientSalt must be 16 bytes encoded as Base64.");
            RuleFor(x => x.Password).Must(PasswordPreHash.IsValidVerifier)
                .WithMessage("Password verifier must be 32 bytes encoded as Base64.");
        });
    }
}

public class UpdateAdminRequestValidator : AbstractValidator<UpdateAdminRequest>
{
    public UpdateAdminRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.LastName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Color).HexColor();
        RuleFor(x => x.Letter).MaximumLength(8);
        RuleFor(x => x.Email!).NotEmpty().EmailAddress().MaximumLength(256).When(x => x.Email is not null);
        RuleFor(x => x.NewPassword!).MinimumLength(6).MaximumLength(128).When(x => !string.IsNullOrEmpty(x.NewPassword));
        When(x => x.ClientSalt is not null, () =>
        {
            RuleFor(x => x.ClientSalt).Must(PasswordPreHash.IsValidSalt)
                .WithMessage("ClientSalt must be 16 bytes encoded as Base64.");
            RuleFor(x => x.NewPassword).Must(PasswordPreHash.IsValidVerifier)
                .WithMessage("NewPassword verifier must be 32 bytes encoded as Base64.");
        });
    }
}

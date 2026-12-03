using FluentValidation;
using FunAndChecks.Application.Auth;
using FunAndChecks.Application.Students;

namespace FunAndChecks.Application.Students.Validators;

public class UpdateStudentAccountRequestValidator : AbstractValidator<UpdateStudentAccountRequest>
{
    public UpdateStudentAccountRequestValidator()
    {
        RuleFor(x => x.FirstName).NotEmpty();
        RuleFor(x => x.LastName).NotEmpty();
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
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

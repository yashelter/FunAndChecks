using FluentValidation;

namespace FunAndChecks.Application.Admins;

public sealed class SetReviewerIconValidator : AbstractValidator<SetReviewerIconRequest>
{
    public SetReviewerIconValidator()
    {
        RuleFor(request => request.MediaSessionId).NotEmpty();
        RuleFor(request => request.Media).NotNull();
    }
}

using FluentValidation;

namespace FunAndChecks.Application.Slots;

public class SaveSlotPoolRequestValidator : AbstractValidator<SaveSlotPoolRequest>
{
    public SaveSlotPoolRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Description).MaximumLength(1000).When(x => x.Description is not null);
        RuleFor(x => x.SubjectId).GreaterThan(0);
        RuleFor(x => x.MinPoints).GreaterThanOrEqualTo(0).When(x => x.MinPoints.HasValue);
        RuleFor(x => x.CooldownMinutes).InclusiveBetween(0, 60 * 24 * 365).When(x => x.CooldownMinutes.HasValue);
        RuleFor(x => x.MaxAttempts).InclusiveBetween(1, 100).When(x => x.MaxAttempts.HasValue);
        RuleFor(x => x.ChangeFreezeMinutes).InclusiveBetween(0, 60 * 24 * 30);
        RuleFor(x => x.RegistrationClosesAtUtc)
            .GreaterThan(x => x.RegistrationOpensAtUtc)
            .When(x => x.RegistrationOpensAtUtc.HasValue && x.RegistrationClosesAtUtc.HasValue)
            .WithMessage("Registration close time must be after open time.");
    }
}

public class CreateSlotSessionRequestValidator : AbstractValidator<CreateSlotSessionRequest>
{
    public CreateSlotSessionRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Location).MaximumLength(200).When(x => x.Location is not null);
        RuleFor(x => x.EndsAtUtc).GreaterThan(x => x.StartsAtUtc);
        RuleFor(x => x.SlotDurationMinutes).InclusiveBetween(5, 240);
        RuleFor(x => x.BreakMinutes).InclusiveBetween(0, 120);
        RuleFor(x => x.DefaultCapacity).InclusiveBetween(1, 50);
    }
}

public class UpdateSlotSessionRequestValidator : AbstractValidator<UpdateSlotSessionRequest>
{
    public UpdateSlotSessionRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Location).MaximumLength(200).When(x => x.Location is not null);
    }
}

public class ExtendSlotSessionRequestValidator : AbstractValidator<ExtendSlotSessionRequest>
{
    public ExtendSlotSessionRequestValidator()
    {
        RuleFor(x => x.AdditionalSlotsCount).InclusiveBetween(1, 60);
        RuleFor(x => x.SlotDurationMinutes).InclusiveBetween(5, 240).When(x => x.SlotDurationMinutes.HasValue);
        RuleFor(x => x.BreakMinutes).InclusiveBetween(0, 120).When(x => x.BreakMinutes.HasValue);
        RuleFor(x => x.Capacity).InclusiveBetween(1, 50).When(x => x.Capacity.HasValue);
    }
}

public class UpdateTimeSlotRequestValidator : AbstractValidator<UpdateTimeSlotRequest>
{
    public UpdateTimeSlotRequestValidator()
    {
        RuleFor(x => x.Capacity).InclusiveBetween(1, 50);
        RuleFor(x => x.Label).MaximumLength(100).When(x => x.Label is not null);
    }
}

public class UpdateSlotPoolMemberRequestValidator : AbstractValidator<UpdateSlotPoolMemberRequest>
{
    public UpdateSlotPoolMemberRequestValidator()
    {
        RuleFor(x => x.Note).MaximumLength(300).When(x => x.Note is not null);
    }
}

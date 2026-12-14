using FluentValidation;
using FunAndChecks.Domain.Enums;

namespace FunAndChecks.Application.Submissions;

public class CreateSubmissionRequestValidator : AbstractValidator<CreateSubmissionRequest>
{
    public CreateSubmissionRequestValidator()
    {
        RuleFor(x => x.StudentId).NotEmpty();
        RuleFor(x => x.TaskId).GreaterThan(0);
        RuleFor(x => x.Status)
            .IsInEnum()
            .NotEqual(SubmissionStatus.NotSubmitted)
            .WithMessage("Submission must be either Accepted or Rejected.");
    }
}

public class BatchSubmissionRequestValidator : AbstractValidator<BatchSubmissionRequest>
{
    public const int MaxBatchSize = 500;

    public BatchSubmissionRequestValidator()
    {
        RuleFor(x => x.SubjectId).GreaterThan(0);
        RuleFor(x => x.Items).NotEmpty().Must(items => items.Count <= MaxBatchSize)
            .WithMessage($"Batch must contain between 1 and {MaxBatchSize} items.");
        RuleForEach(x => x.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.StudentId).NotEmpty();
            item.RuleFor(i => i.TaskId).GreaterThan(0);
            item.RuleFor(i => i.Status).IsInEnum().NotEqual(SubmissionStatus.NotSubmitted)
                .WithMessage("Submission must be either Accepted or Rejected.");
        });
    }
}

public class BatchUndoSubmissionRequestValidator : AbstractValidator<BatchUndoSubmissionRequest>
{
    public BatchUndoSubmissionRequestValidator()
    {
        RuleFor(x => x.SubjectId).GreaterThan(0);
        RuleFor(x => x.Items).NotEmpty().Must(items => items.Count <= BatchSubmissionRequestValidator.MaxBatchSize)
            .WithMessage($"Batch must contain between 1 and {BatchSubmissionRequestValidator.MaxBatchSize} items.");
        RuleForEach(x => x.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.StudentId).NotEmpty();
            item.RuleFor(i => i.TaskId).GreaterThan(0);
        });
    }
}

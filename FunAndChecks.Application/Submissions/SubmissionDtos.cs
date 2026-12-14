using FunAndChecks.Application.Students;
using FunAndChecks.Domain.Enums;

namespace FunAndChecks.Application.Submissions;

public record CreateSubmissionRequest(Guid StudentId, int TaskId, SubmissionStatus Status, string? Comment);

/// <summary>Одна попытка сдачи в истории.</summary>
public record SubmissionLogDto(SubmissionStatus Status, string? Comment, DateTime SubmittedAt, AdminDto Admin);

/// <summary>Событие для подписчиков SignalR об изменении результата.</summary>
public record ResultUpdateDto(Guid StudentId, int TaskId, string NewStatus);

/// <summary>Результат отмены отметки: какой статус стал текущим.</summary>
public record UndoSubmissionResultDto(SubmissionStatus Status);

public record StudentTaskKey(Guid StudentId, int TaskId);

public record BatchSubmissionItem(Guid StudentId, int TaskId, SubmissionStatus Status, string? Comment = null);

public record BatchSubmissionRequest(int SubjectId, IReadOnlyList<BatchSubmissionItem> Items);

public record BatchSubmissionAppliedItem(Guid StudentId, int TaskId, SubmissionStatus Status);

public record BatchSubmissionResultDto(int AppliedCount, int SkippedCount, IReadOnlyList<BatchSubmissionAppliedItem> Applied);

public record BatchUndoSubmissionRequest(int SubjectId, IReadOnlyList<StudentTaskKey> Items);

public record BatchUndoItemResult(Guid StudentId, int TaskId, SubmissionStatus NewStatus);

public record BatchUndoSubmissionResultDto(int UndoneCount, int SkippedCount, IReadOnlyList<BatchUndoItemResult> Undone);

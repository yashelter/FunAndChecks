namespace Frontend.Shared.Models;

public record CreateSubmissionRequest(Guid StudentId, int TaskId, SubmissionStatus Status, string? Comment);

public record SubmissionLogDto(SubmissionStatus Status, string? Comment, DateTime SubmittedAt, AdminDto Admin);

/// <summary>Событие SignalR об изменении статуса задачи студента.</summary>
public record ResultUpdateDto(Guid StudentId, int TaskId, string NewStatus);

/// <summary>Ответ на отмену отметки.</summary>
public record UndoSubmissionResultDto(SubmissionStatus Status);

public record StudentTaskKey(Guid StudentId, int TaskId);

public record BatchSubmissionItem(Guid StudentId, int TaskId, SubmissionStatus Status, string? Comment = null);

public record BatchSubmissionRequest(int SubjectId, List<BatchSubmissionItem> Items);

public record BatchSubmissionAppliedItem(Guid StudentId, int TaskId, SubmissionStatus Status);

public record BatchSubmissionResultDto(int AppliedCount, int SkippedCount, List<BatchSubmissionAppliedItem> Applied);

public record BatchUndoSubmissionRequest(int SubjectId, List<StudentTaskKey> Items);

public record BatchUndoItemResult(Guid StudentId, int TaskId, SubmissionStatus NewStatus);

public record BatchUndoSubmissionResultDto(int UndoneCount, int SkippedCount, List<BatchUndoItemResult> Undone);

namespace Frontend.Shared.Models;

public record GradeComponentDto(int Id, int SubjectId, string Name, int MinPoints, int MaxPoints);

public record CreateGradeComponentRequest(string Name, int MinPoints, int MaxPoints);

public record UpdateGradeComponentRequest(string Name, int MinPoints, int MaxPoints);

public record SetGradeRequest(int Points, string? Comment, bool IsAbsent = false);

public record StudentGradeDto(
    int ComponentId,
    string ComponentName,
    Guid StudentId,
    int Points,
    int MinPoints,
    int MaxPoints,
    string? Comment,
    DateTime UpdatedAt,
    bool IsAbsent = false);

/// <summary>Событие SignalR об изменении балла за колонку.</summary>
/// <summary>Изменение оценки; <c>Removed</c> = true — оценку удалили (Points тогда 0).</summary>
public record GradeUpdateDto(Guid StudentId, int ComponentId, int Points, bool Removed = false, bool IsAbsent = false);

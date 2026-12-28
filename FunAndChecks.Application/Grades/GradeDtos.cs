namespace FunAndChecks.Application.Grades;

/// <summary>Оценочная колонка предмета («Билет», «Курсовая» и т.п.).</summary>
public record GradeComponentDto(int Id, int SubjectId, string Name, int MinPoints, int MaxPoints);

public record CreateGradeComponentRequest(string Name, int MinPoints, int MaxPoints);

public record UpdateGradeComponentRequest(string Name, int MinPoints, int MaxPoints);

/// <summary>Выставление (или обновление) баллов студенту за колонку.</summary>
public record SetGradeRequest(int Points, string? Comment, bool IsAbsent = false);

/// <summary>Оценка студента за колонку.</summary>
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

/// <summary>Событие для подписчиков SignalR об изменении оценки.</summary>
/// <summary>Изменение оценки; <c>Removed</c> = true — оценку удалили (Points тогда 0).</summary>
public record GradeUpdateDto(Guid StudentId, int ComponentId, int Points, bool Removed = false, bool IsAbsent = false);

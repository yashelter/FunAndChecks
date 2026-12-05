namespace Frontend.Shared.Models;

using Frontend.Shared.Profiles;

public record TaskHeaderDto(int TaskId, string TaskName, int MaxPoints);

public record GradeColumnDto(int ComponentId, string Name, int MaxPoints);

public record ResultCellDto(string DisplayValue, string? AdminColor, SubmissionStatus Status, Guid? ReviewerId = null);

public sealed record ReviewerIconDto(Guid ReviewerId, Guid IconId);

public record StudentResultRowDto(
    Guid StudentId,
    string FullName,
    string GroupName,
    int TotalPoints,
    Dictionary<int, ResultCellDto> Results,
    Dictionary<int, int> Grades,
    string? StudentColor,
    string LastName = "",
    string FirstName = "",
    ActiveAchievementDto? ActiveAchievement = null,
    // Место по Σ в полном снимке предмета; фильтры и сортировка таблицы его не меняют.
    int Rank = 0);

public record SubjectResultsDto(
    int SubjectId,
    string SubjectName,
    List<TaskHeaderDto> TaskHeaders,
    List<GradeColumnDto> GradeColumns,
    List<StudentResultRowDto> UserResults);

public record StudentTaskResultDto(
    int TaskId,
    string TaskName,
    SubmissionStatus CurrentStatus,
    int MaxPoints,
    List<SubmissionLogDto>? SubmissionHistory);

public record StudentGradeResultDto(int ComponentId, string Name, int Points, int MaxPoints, string? Comment);

public record StudentSubjectResultsDto(
    int SubjectId,
    string SubjectName,
    int TotalPointsEarned,
    int MaxPointsPossible,
    List<StudentTaskResultDto> TaskResults,
    List<StudentGradeResultDto> Grades);

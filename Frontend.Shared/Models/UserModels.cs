namespace Frontend.Shared.Models;

public record StudentDto(Guid Id, string FirstName, string LastName, string? Color);

public record StudentDetailsDto(
    Guid Id,
    string FirstName,
    string LastName,
    string? Email,
    string? Color,
    int? GroupId,
    string? GroupName = null)
{
    public string FullName => $"{FirstName} {LastName}";
}

public record AdminDto(Guid Id, string FirstName, string LastName, string? Color, string? Letter)
{
    public string FullName => $"{FirstName} {LastName}";
}

/// <summary>Статистика проверяющего: все отмеченные попытки и разные студенты, завершённые им в очереди.</summary>
public record ReviewerStatsDto(Guid AdminId, string FullName, string? Color, string? Letter, int Accepted, int Rejected, int StudentsFinished)
{
    public int Attempts => Accepted + Rejected;
    /// <summary>Доля принятых, %; без попыток — null.</summary>
    public double? AcceptedShare => Attempts == 0 ? null : 100.0 * Accepted / Attempts;
}

/// <summary>Расширенная сводка активности администратора за выбранный период и предмет.</summary>
public record AdminActivityStatsDto(
    Guid AdminId,
    string FullName,
    string? Color,
    string? Letter,
    int TasksAccepted,
    int TasksRejected,
    int QueueStudentsFinished,
    int GradesUpdated,
    int AttendanceSessionsCreated,
    int AttendanceMarksSet,
    int VariantsAssigned,
    int AchievementsGranted,
    DateTime? LastActivityAt)
{
    public int TotalActions =>
        TasksAccepted + TasksRejected + QueueStudentsFinished + GradesUpdated +
        AttendanceSessionsCreated + AttendanceMarksSet + VariantsAssigned + AchievementsGranted;
}

public record MeDto(
    Guid Id,
    string FirstName,
    string LastName,
    string? Email,
    string? GroupName,
    string? Color,
    bool IsAdmin,
    string PreferredCulture)
{
    public string FullName => $"{FirstName} {LastName}";
}

public record SetPreferredCultureRequest(string Culture);

public record SetStudentColorRequest(string? Color);

/// <summary>A global student color change; null clears a previously assigned color.</summary>
public record StudentColorUpdateDto(Guid StudentId, string? Color);

public record UpdateStudentAccountRequest(
    string FirstName,
    string LastName,
    int? GroupId,
    string Email,
    string? NewPassword,
    string? ClientSalt = null);

public record UserAccountDto(Guid Id, string? FirstName, string? LastName, string? Email, string? GroupName,
    bool EmailConfirmed, bool IsActive, bool HasStudentProfile);

public record UserAccountPageDto(List<UserAccountDto> Items, int TotalCount, int Page, int PageSize);

/// <summary>Студент сам меняет фамилию и имя.</summary>
public record ChangeNameRequest(string FirstName, string LastName);

/// <summary>Смена почты, шаг 1: код уходит на новый адрес после проверки пароля.</summary>
public record RequestEmailChangeRequest(string NewEmail, string CurrentPassword);

/// <summary>Смена почты, шаг 2: код из письма.</summary>
public record ConfirmEmailChangeRequest(string NewEmail, string Code);

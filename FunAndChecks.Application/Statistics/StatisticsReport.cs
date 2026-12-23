namespace FunAndChecks.Application.Statistics;

public sealed record StatisticsFilter(int? SubjectId, List<int>? GroupIds, DateOnly? From, DateOnly? To);
public sealed record StatisticsReport(List<ReviewerReport> Reviewers, List<TaskReport> Tasks, int Students, int Visitors, int DistinctWorks = 0);
public sealed record CheckCounts(int Checks, int Accepted);
public sealed record StudentChecks(Guid Id, string Name, int Days, int Checks, int Tasks);
public sealed record ReviewerReport(Guid Id, string Name, string? Color, int Accepted, int Rejected,
    int Queue, int Slots, int Visitors, int Grades, int Sessions, int Marks, int Variants, int? Awards,
    DateTime? LastUtc, List<StudentChecks> Students, Dictionary<DateOnly, CheckCounts> Days,
    List<int> Hours, Dictionary<string, int> Groups, int Characters, int CommentedReturns,
    int FirstChecks, int FirstAccepted, int Rescues, int RepeatRecord, int Weekend, int Streak, string? LatestTime = null);
public sealed record TaskReport(int Id, string Name, int Checks, int Accepted, int Maximum, int ReturnStreak,
    Dictionary<int, int> Funnel, Dictionary<string, CheckCounts> Groups, Dictionary<Guid, CheckCounts> Reviewers);

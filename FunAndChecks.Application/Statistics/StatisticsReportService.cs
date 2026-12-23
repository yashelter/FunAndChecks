using FunAndChecks.Application.Admins;
using FluentValidation;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Tasks;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace FunAndChecks.Application.Statistics;

public sealed class StatisticsReportService(IApplicationDbContext db, IAdminAccessService access)
{
    private const int HOURS = 24;
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    private sealed record Client(Guid Id, string Name, string Group);
    private sealed record Person(Guid Id, string Name, string? Color);
    private sealed record Attempt(Guid Admin, Guid Student, int TaskId, DateTime At, bool Accepted, int Length);
    private sealed record Check(Attempt Item, DateOnly Day, int Hour, int Number, int Returns, bool Rescue);
    private sealed record Visit(Guid Admin, Guid Student, DateTime At, bool Slot);
    private sealed class Activity
    {
        public Guid Admin { get; init; }
        public DateTime At { get; init; }
    }
    private sealed record Summary(int Count, DateTime? Last);

    public async Task<StatisticsReport> GetAsync(Guid viewer, StatisticsFilter filter, CancellationToken ct)
    {
        if (filter.From > filter.To || filter.To == DateOnly.MaxValue)
        {
            throw new ValidationException("Invalid statistics period.");
        }
        DateTime from = filter.From is DateOnly start ? Midnight(start) : DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        DateTime until = filter.To is DateOnly end ? Midnight(end.AddDays(1)) : DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        AdminAccessDto rights = await access.GetAccessAsync(viewer, ct);
        List<int> groups = filter.GroupIds ?? [];
        if (filter.SubjectId is int subject)
        {
            await access.EnsureSubjectAllowedAsync(viewer, subject, ct);
        }
        await access.EnsureGroupsAllowedAsync(viewer, groups, ct);
        int[] subjects = (rights.AllowedSubjectIds ?? []).Except(rights.HiddenSubjectIds)
            .Where(id => filter.SubjectId == null || id == filter.SubjectId).ToArray();
        int[] excluded = rights.HiddenGroupIds.Union(rights.RestrictedGroupIds).ToArray();
        bool allGroups = groups.Count == 0;
        IQueryable<Student> students = db.Students.Where(s =>
            (s.GroupId == null || !excluded.Contains(s.GroupId.Value)) &&
            (allGroups || (s.GroupId != null && groups.Contains(s.GroupId.Value))));
        IQueryable<Guid> ids = students.Select(s => s.Id);
        Dictionary<Guid, Client> people = await students.Select(s => new Client(s.Id, s.LastName + " " + s.FirstName,
            s.Group == null ? "—" : s.Group.Name)).ToDictionaryAsync(s => s.Id, ct);
        List<Person> admins = await db.Admins.Select(a => new Person(a.Id, a.LastName + " " + a.FirstName, a.Color)).ToListAsync(ct);
        Dictionary<int, string> names = await db.Tasks.Where(t => subjects.Contains(t.SubjectId))
            .Select(t => new { t.Id, Name = filter.SubjectId == null ? t.Subject.Name + " · " + t.Name : t.Name })
            .ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        IQueryable<Attempt> history = db.Submissions.Where(s => subjects.Contains(s.Task.SubjectId) && ids.Contains(s.StudentId)
                && s.SubmittedAt < until && s.Status != SubmissionStatus.NotSubmitted)
            .OrderBy(s => s.SubmittedAt).ThenBy(s => s.Id)
            .Select(s => new Attempt(s.AdminId, s.StudentId, s.TaskId, s.SubmittedAt,
                s.Status == SubmissionStatus.Accepted, s.Comment == null ? 0 : s.Comment.Trim().Length));
        IReadOnlyList<Check> checks = await RankAsync(history, from, ct);
        List<Visit> visits = await db.QueueEntries.Where(e => e.Status == QueueEntryStatus.Finished && e.FinishedByAdminId != null
                && subjects.Contains(e.QueueEvent.SubjectId) && ids.Contains(e.StudentId) && e.JoinedAt >= from && e.JoinedAt < until)
            .Select(e => new Visit(e.FinishedByAdminId!.Value, e.StudentId, e.JoinedAt, false)).ToListAsync(ct);
        visits.AddRange(await db.SlotBookings.Where(b => b.Status == SlotBookingStatus.Finished && b.FinishedByAdminId != null
                && subjects.Contains(b.SlotPool.SubjectId) && ids.Contains(b.StudentId)
                && (b.FinishedAtUtc ?? b.BookedAtUtc) >= from && (b.FinishedAtUtc ?? b.BookedAtUtc) < until)
            .Select(b => new Visit(b.FinishedByAdminId!.Value, b.StudentId, b.FinishedAtUtc ?? b.BookedAtUtc, true)).ToListAsync(ct));

        async Task<Dictionary<Guid, Summary>> TotalsAsync(IQueryable<Activity> query, CancellationToken token)
        {
            return await query.Where(x => x.At >= from && x.At < until).GroupBy(x => x.Admin)
                .Select(g => new { Id = g.Key, Count = g.Count(), Last = g.Max(x => x.At) })
                .ToDictionaryAsync(x => x.Id, x => new Summary(x.Count, x.Last), token);
        }

        Dictionary<Guid, Summary> grades = await TotalsAsync(db.StudentGrades
            .Where(g => subjects.Contains(g.GradeComponent.SubjectId) && ids.Contains(g.StudentId))
            .Select(g => new Activity { Admin = g.AdminId, At = g.UpdatedAt }), ct);
        Dictionary<Guid, Summary> sessions = await TotalsAsync(db.AttendanceSessions
            .Where(s => s.CreatedByAdminId != null && subjects.Contains(s.SubjectId) &&
                ((allGroups && excluded.Length == 0) || s.Groups.Any(g => !excluded.Contains(g.Id) && (allGroups || groups.Contains(g.Id)))))
            .Select(s => new Activity { Admin = s.CreatedByAdminId!.Value, At = s.CreatedAt }), ct);
        Dictionary<Guid, Summary> marks = await TotalsAsync(db.AttendanceRecords
            .Where(r => r.MarkedByAdminId != null && r.UpdatedAt != null && subjects.Contains(r.Session.SubjectId) && ids.Contains(r.StudentId))
            .Select(r => new Activity { Admin = r.MarkedByAdminId!.Value, At = r.UpdatedAt!.Value }), ct);
        Dictionary<Guid, Summary> variants = await TotalsAsync(db.VariantAssignments
            .Where(v => v.AssignedByAdminId != null && subjects.Contains(v.VariantSet.SubjectId) && ids.Contains(v.StudentId))
            .Select(v => new Activity { Admin = v.AssignedByAdminId!.Value, At = v.AssignedAt }), ct);
        Dictionary<Guid, Summary> awards = filter.SubjectId != null ? [] : await TotalsAsync(db.AchievementAwards
            .Where(a => a.IssuedByUserId != null && ((allGroups && excluded.Length == 0) || ids.Contains(a.UserId)))
            .Select(a => new Activity { Admin = a.IssuedByUserId!.Value, At = a.GrantedAtUtc }), ct);

        ILookup<Guid, Check> byAdmin = checks.ToLookup(c => c.Item.Admin);
        ILookup<Guid, Visit> byVisitor = visits.ToLookup(v => v.Admin);
        ILookup<int, Check> byTask = checks.ToLookup(c => c.Item.TaskId);
        string Group(Check c) => people.GetValueOrDefault(c.Item.Student)?.Group ?? "—";
        List<TaskReport> tasks = [];
        foreach ((int id, string name) in TaskOrder.Apply(names, x => x.Value, x => x.Key))
        {
            List<Check> rows = byTask[id].ToList();
            tasks.Add(new(id, name, rows.Count, rows.Count(c => c.Item.Accepted),
                rows.Select(c => c.Number).DefaultIfEmpty().Max(), rows.Select(c => c.Returns).DefaultIfEmpty().Max(),
                rows.Where(c => c.Item.Accepted).CountBy(c => c.Number).ToDictionary(),
                Counts(rows, Group), Counts(rows, c => c.Item.Admin)));
        }
        List<ReviewerReport> reviewers = [];
        foreach (Person admin in admins)
        {
            Guid id = admin.Id;
            List<Check> rows = byAdmin[id].ToList();
            List<Visit> seen = byVisitor[id].ToList();
            Dictionary<DateOnly, CheckCounts> days = Counts(rows, c => c.Day);
            List<StudentChecks> clients = rows.GroupBy(c => c.Item.Student).Select(g =>
                new StudentChecks(g.Key, people.GetValueOrDefault(g.Key)?.Name ?? "—", g.Select(c => c.Day).Distinct().Count(),
                    g.Count(), g.Select(c => c.Item.TaskId).Distinct().Count())).ToList();
            DateTime? last = new DateTime?[] { rows.LastOrDefault()?.Item.At, seen.Max(v => (DateTime?)v.At),
                grades.GetValueOrDefault(id)?.Last, sessions.GetValueOrDefault(id)?.Last, marks.GetValueOrDefault(id)?.Last,
                variants.GetValueOrDefault(id)?.Last, awards.GetValueOrDefault(id)?.Last }.Max();
            int[] hours = new int[HOURS];
            foreach (Check check in rows)
            {
                hours[check.Hour]++;
            }
            reviewers.Add(new(id, admin.Name, admin.Color, rows.Count(c => c.Item.Accepted), rows.Count(c => !c.Item.Accepted),
                seen.Count(v => !v.Slot), seen.Count(v => v.Slot), seen.Select(v => v.Student).Distinct().Count(),
                grades.GetValueOrDefault(id)?.Count ?? 0, sessions.GetValueOrDefault(id)?.Count ?? 0,
                marks.GetValueOrDefault(id)?.Count ?? 0, variants.GetValueOrDefault(id)?.Count ?? 0,
                filter.SubjectId == null ? awards.GetValueOrDefault(id)?.Count ?? 0 : null, last, clients, days, hours.ToList(),
                rows.CountBy(Group).ToDictionary(), rows.Sum(c => c.Item.Length), rows.Count(c => !c.Item.Accepted && c.Item.Length > 0),
                rows.Count(c => c.Number == 1), rows.Count(c => c.Number == 1 && c.Item.Accepted), rows.Count(c => c.Rescue),
                rows.CountBy(c => (c.Item.Student, c.Item.TaskId)).Select(x => x.Value).DefaultIfEmpty().Max(),
                rows.Count(c => c.Day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday), Longest(days.Keys),
                rows.Select(c => (TimeSpan?)TimeZoneInfo.ConvertTimeFromUtc(c.Item.At, Zone).TimeOfDay).Max()?.ToString(@"hh\:mm")));
        }
        return new(reviewers.OrderByDescending(r => r.Accepted + r.Rejected).ThenBy(r => r.Name).ToList(), tasks,
            checks.Select(c => c.Item.Student).Distinct().Count(), visits.Select(v => v.Student).Distinct().Count(),
            checks.Select(c => (c.Item.Student, c.Item.TaskId)).Distinct().Count());
    }

    private static DateTime Midnight(DateOnly day) => TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), Zone);

    private static Dictionary<TKey, CheckCounts> Counts<TKey>(List<Check> rows, Func<Check, TKey> key) where TKey : notnull =>
        rows.GroupBy(key).ToDictionary(g => g.Key, g => new CheckCounts(g.Count(), g.Count(c => c.Item.Accepted)));

    private static int Longest(IEnumerable<DateOnly> days)
    {
        int longest = 0, current = 0, previous = -1;
        foreach (int day in days.Select(d => d.DayNumber).Order())
        {
            current = day == previous + 1 ? current + 1 : 1;
            longest = Math.Max(longest, current);
            previous = day;
        }
        return longest;
    }

    private static async Task<IReadOnlyList<Check>> RankAsync(IQueryable<Attempt> history, DateTime from, CancellationToken ct)
    {
        Dictionary<(Guid, int), Check> previous = [];
        List<Check> result = [];
        await foreach (Attempt item in history.AsAsyncEnumerable().WithCancellation(ct))
        {
            (Guid, int) key = (item.Student, item.TaskId);
            Check? last = previous.GetValueOrDefault(key);
            DateTime time = TimeZoneInfo.ConvertTimeFromUtc(item.At, Zone);
            Check check = new(item, DateOnly.FromDateTime(time), time.Hour, (last?.Number ?? 0) + 1,
                item.Accepted ? 0 : (last?.Returns ?? 0) + 1,
                item.Accepted && last is { Item.Accepted: false } && last.Item.Admin != item.Admin);
            previous[key] = check;
            if (item.At >= from)
            {
                result.Add(check);
            }
        }
        return result;
    }
}

using FluentAssertions;
using NSubstitute;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Statistics;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Infrastructure.Persistence;
using FunAndChecks.Tests.Common;
using Xunit;

namespace FunAndChecks.Tests.Application;

/// <summary>
/// Статистика проверяющих: все попытки (а не только последние) и разные студенты, завершённые в очереди.
/// </summary>
public class ReviewerStatisticsServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();

    private sealed record Fixture(Guid Anna, Guid Boris, Guid Idle, int Math, int Physics, Guid Student1, Guid Student2,
        int MathTask, int PhysicsTask, int MathQueue, int MathQueue2, int PhysicsQueue);

    private async Task<Fixture> SeedAsync()
    {
        await using var ctx = _db.NewContext();
        var anna = ctx.Admin("А");
        anna.LastName = "Аннова";
        var boris = ctx.Admin("Б");
        boris.LastName = "Борисов";
        var idle = ctx.Admin("В");
        idle.LastName = "Вялый";
        var group = ctx.Group();
        var math = ctx.Subject("Математика");
        var physics = ctx.Subject("Физика");
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, math);
        ctx.LinkGroupSubject(group, physics);
        var s1 = ctx.Student(group, "Первый");
        var s2 = ctx.Student(group, "Второй");
        var mathTask = ctx.Task(math);
        var physicsTask = ctx.Task(physics);
        var mathQueue = new QueueEvent { Name = "М1", SubjectId = math.Id, EventDateTime = DateTime.UtcNow };
        var mathQueue2 = new QueueEvent { Name = "М2", SubjectId = math.Id, EventDateTime = DateTime.UtcNow };
        var physicsQueue = new QueueEvent { Name = "Ф1", SubjectId = physics.Id, EventDateTime = DateTime.UtcNow };
        ctx.QueueEvents.AddRange(mathQueue, mathQueue2, physicsQueue);
        await ctx.SaveChangesAsync();
        return new(anna.Id, boris.Id, idle.Id, math.Id, physics.Id, s1.Id, s2.Id, mathTask.Id, physicsTask.Id,
            mathQueue.Id, mathQueue2.Id, physicsQueue.Id);
    }

    private static void Attempt(ApplicationDbContext ctx, Guid admin, Guid student, int task, SubmissionStatus status, int minutesAgo) =>
        ctx.Submissions.Add(new Submission { AdminId = admin, StudentId = student, TaskId = task, Status = status, SubmittedAt = DateTime.UtcNow.AddMinutes(-minutesAgo) });

    private static void Finished(ApplicationDbContext ctx, int queue, Guid student, Guid? by, int round = 1,
        QueueEntryStatus status = QueueEntryStatus.Finished) =>
        ctx.QueueEntries.Add(new QueueEntry { QueueEventId = queue, StudentId = student, Status = status, Round = round, JoinedAt = DateTime.UtcNow, FinishedByAdminId = by });

    [Fact]
    public async Task ReportAsync_PreservesEarlierAttemptsAcrossReviewersAndFiltersHiddenSubjects()
    {
        Fixture f = await SeedAsync();
        await using ApplicationDbContext ctx = _db.NewContext();
        IAdminAccessService access = Substitute.For<IAdminAccessService>();
        access.GetAccessAsync(f.Anna, Arg.Any<CancellationToken>()).Returns(new AdminAccessDto([], [], [f.Physics], [], [f.Math, f.Physics]));
        DateTime midnight = new(2026, 11, 30, 21, 0, 0, DateTimeKind.Utc);
        ctx.Submissions.AddRange(
            new Submission { AdminId = f.Anna, StudentId = f.Student1, TaskId = f.MathTask, Status = SubmissionStatus.Rejected, SubmittedAt = midnight.AddMinutes(-1) },
            new Submission { AdminId = f.Boris, StudentId = f.Student1, TaskId = f.MathTask, Status = SubmissionStatus.Accepted, SubmittedAt = midnight },
            new Submission { AdminId = f.Boris, StudentId = f.Student1, TaskId = f.PhysicsTask, Status = SubmissionStatus.Accepted, SubmittedAt = midnight });
        await ctx.SaveChangesAsync();
        StatisticsReportService service = new(ctx, access);
        DateOnly day = new(2026, 12, 1);
        StatisticsReport report = await service.GetAsync(f.Anna, new(null, [], day, day), CancellationToken.None);
        report.Tasks.Should().ContainSingle().Which.Funnel[2].Should().Be(1);
        ReviewerReport reviewer = report.Reviewers.Single(r => r.Id == f.Boris);
        reviewer.Rescues.Should().Be(1);
        reviewer.Hours[0].Should().Be(1);
        reviewer.FirstAccepted.Should().Be(0);
        report.Reviewers.Single(r => r.Id == f.Anna).Rejected.Should().Be(0);
        StatisticsReport empty = await service.GetAsync(f.Anna, new(null, [-1], null, null), CancellationToken.None);
        empty.Students.Should().Be(0);
    }

    [Fact]
    public async Task ReportAsync_SeparatesBatchChecksVisitsAndUniqueStudents()
    {
        Fixture f = await SeedAsync();
        await using ApplicationDbContext ctx = _db.NewContext();
        IAdminAccessService access = Substitute.For<IAdminAccessService>();
        access.GetAccessAsync(f.Anna, Arg.Any<CancellationToken>()).Returns(new AdminAccessDto([], [], [], [], [f.Math, f.Physics]));
        DateTime time = new(2026, 12, 20, 7, 30, 0, DateTimeKind.Utc);
        foreach (int task in new[] { f.MathTask, f.PhysicsTask })
        {
            ctx.Submissions.Add(new Submission { AdminId = f.Anna, StudentId = f.Student1, TaskId = task,
                Status = SubmissionStatus.Accepted, SubmittedAt = time });
        }
        Finished(ctx, f.MathQueue, f.Student1, f.Anna);
        Finished(ctx, f.MathQueue2, f.Student1, f.Anna);
        await ctx.SaveChangesAsync();
        StatisticsReportService service = new(ctx, access);
        StatisticsReport report = await service.GetAsync(f.Anna, new(null, [], null, null), CancellationToken.None);
        ReviewerReport reviewer = report.Reviewers.Single(r => r.Id == f.Anna);
        reviewer.Students.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Checks = 2, Tasks = 2, Days = 1 });
        reviewer.Queue.Should().Be(2);
        reviewer.Visitors.Should().Be(1);
        reviewer.LatestTime.Should().Be("10:30");
        report.DistinctWorks.Should().Be(2);
    }

    [Fact]
    public async Task CountsEveryAttempt_NotOnlyTheLatestPerTask()
    {
        var f = await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            // Одна задача: две непринятые попытки, потом принятая — у Анны 1 принято и 2 не принято.
            Attempt(ctx, f.Anna, f.Student1, f.MathTask, SubmissionStatus.Rejected, 30);
            Attempt(ctx, f.Anna, f.Student1, f.MathTask, SubmissionStatus.Rejected, 20);
            Attempt(ctx, f.Anna, f.Student1, f.MathTask, SubmissionStatus.Accepted, 10);
            Attempt(ctx, f.Boris, f.Student2, f.MathTask, SubmissionStatus.Accepted, 5);
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var stats = await new ReviewerStatisticsService(read).GetAsync(null);

        stats.Single(s => s.AdminId == f.Anna).Should().Match<ReviewerStatsDto>(s => s.Accepted == 1 && s.Rejected == 2);
        stats.Single(s => s.AdminId == f.Boris).Should().Match<ReviewerStatsDto>(s => s.Accepted == 1 && s.Rejected == 0);
        stats[0].AdminId.Should().Be(f.Anna, "the busiest reviewer comes first");
    }

    [Fact]
    public async Task ReviewersWithoutActivity_AreListedWithZeros()
    {
        var f = await SeedAsync();
        await using var read = _db.NewContext();

        var idle = (await new ReviewerStatisticsService(read).GetAsync(null)).Single(s => s.AdminId == f.Idle);

        idle.Should().Be(new ReviewerStatsDto(f.Idle, idle.FullName, idle.Color, idle.Letter, 0, 0, 0));
        idle.FullName.Should().StartWith("Вялый");
    }

    [Fact]
    public async Task StudentsFinished_CountsDistinctStudents_AcrossQueuesAndRounds()
    {
        var f = await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            // Первый студент завершён Анной дважды (два круга одной сдачи и ещё одна сдача) — это один человек.
            Finished(ctx, f.MathQueue, f.Student1, f.Anna, round: 1);
            Finished(ctx, f.MathQueue, f.Student1, f.Anna, round: 2);
            Finished(ctx, f.MathQueue2, f.Student1, f.Anna);
            Finished(ctx, f.MathQueue2, f.Student2, f.Anna);
            // Без отметки «кто завершил» (до обновления) и не завершённые — не считаются.
            Finished(ctx, f.PhysicsQueue, f.Student2, null);
            Finished(ctx, f.PhysicsQueue, f.Student1, f.Boris, status: QueueEntryStatus.Skipped);
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var stats = await new ReviewerStatisticsService(read).GetAsync(null);

        stats.Single(s => s.AdminId == f.Anna).StudentsFinished.Should().Be(2);
        stats.Single(s => s.AdminId == f.Boris).StudentsFinished.Should().Be(0);
    }

    [Fact]
    public async Task SubjectFilter_KeepsOnlyThatSubjectsAttemptsAndQueues()
    {
        var f = await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            Attempt(ctx, f.Anna, f.Student1, f.MathTask, SubmissionStatus.Accepted, 10);
            Attempt(ctx, f.Anna, f.Student1, f.PhysicsTask, SubmissionStatus.Rejected, 10);
            Finished(ctx, f.MathQueue, f.Student1, f.Anna);
            Finished(ctx, f.PhysicsQueue, f.Student2, f.Anna);
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var sut = new ReviewerStatisticsService(read);

        (await sut.GetAsync(f.Physics)).Single(s => s.AdminId == f.Anna)
            .Should().Match<ReviewerStatsDto>(s => s.Accepted == 0 && s.Rejected == 1 && s.StudentsFinished == 1);
        (await sut.GetAsync(null)).Single(s => s.AdminId == f.Anna)
            .Should().Match<ReviewerStatsDto>(s => s.Accepted == 1 && s.Rejected == 1 && s.StudentsFinished == 2);
    }

    [Fact]
    public async Task UnknownSubject_Throws()
    {
        await using var read = _db.NewContext();
        var act = () => new ReviewerStatisticsService(read).GetAsync(404);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Code.Should().Be("subject.not_found");
    }

    [Fact]
    public async Task GetActivity_CountsAllActivityTypes_AndFiltersBySubjectAndPeriod()
    {
        var now = DateTime.UtcNow;
        var f = await SeedAsync();
        await using (var ctx = _db.NewContext())
        {
            var student = ctx.Students.First(s => s.Id == f.Student1);
            var comp = new GradeComponent { SubjectId = f.Math, Name = "Exam", MaxPoints = 100 };
            ctx.GradeComponents.Add(comp);
            await ctx.SaveChangesAsync();

            ctx.StudentGrades.Add(new StudentGrade
            {
                StudentId = student.Id,
                GradeComponentId = comp.Id,
                AdminId = f.Anna,
                Points = 90,
                UpdatedAt = now.AddDays(-2)
            });

            var session = new AttendanceSession
            {
                SubjectId = f.Math,
                Name = "S1",
                CreatedByAdminId = f.Anna,
                CreatedAt = now.AddDays(-1)
            };
            ctx.AttendanceSessions.Add(session);
            await ctx.SaveChangesAsync();

            ctx.AttendanceRecords.Add(new AttendanceRecord
            {
                SessionId = session.Id,
                StudentId = student.Id,
                GroupName = "G1",
                Status = AttendanceStatus.Present,
                MarkedByAdminId = f.Anna,
                UpdatedAt = now.AddHours(-12)
            });

            var vSet = new VariantSet { SubjectId = f.Math, Name = "Lab1" };
            ctx.VariantSets.Add(vSet);
            await ctx.SaveChangesAsync();
            var variant = new Variant { VariantSetId = vSet.Id, Number = 1 };
            ctx.Variants.Add(variant);
            await ctx.SaveChangesAsync();

            ctx.VariantAssignments.Add(new VariantAssignment
            {
                VariantSetId = vSet.Id,
                VariantId = variant.Id,
                StudentId = student.Id,
                AssignedByAdminId = f.Anna,
                AssignedAt = now.AddHours(-6)
            });

            var ach = new AchievementDefinition { Name = "A1", Description = "D1", CreatedByName = "Anna" };
            ctx.AchievementDefinitions.Add(ach);
            await ctx.SaveChangesAsync();
            ctx.AchievementAwards.Add(new AchievementAward
            {
                AchievementId = ach.Id,
                UserId = student.Id,
                IssuedByUserId = f.Anna,
                IssuedByName = "Anna",
                GrantedAtUtc = now.AddHours(-1)
            });
            await ctx.SaveChangesAsync();
        }

        await using var read = _db.NewContext();
        var sut = new ReviewerStatisticsService(read);

        var all = (await sut.GetActivityAsync(null, null, null)).Single(s => s.AdminId == f.Anna);
        all.GradesUpdated.Should().Be(1);
        all.AttendanceSessionsCreated.Should().Be(1);
        all.AttendanceMarksSet.Should().Be(1);
        all.VariantsAssigned.Should().Be(1);
        all.AchievementsGranted.Should().Be(1);
        all.LastActivityAt.Should().NotBeNull();

        var mathOnly = (await sut.GetActivityAsync(f.Math, null, null)).Single(s => s.AdminId == f.Anna);
        mathOnly.GradesUpdated.Should().Be(1);
        mathOnly.AchievementsGranted.Should().Be(0);

        var recentOnly = (await sut.GetActivityAsync(null, now.AddHours(-10), null)).Single(s => s.AdminId == f.Anna);
        recentOnly.GradesUpdated.Should().Be(0);
        recentOnly.VariantsAssigned.Should().Be(1);
        recentOnly.AchievementsGranted.Should().Be(1);
    }

    [Fact]
    public async Task GetActivity_UnknownSubject_Throws()
    {
        await using var read = _db.NewContext();
        var act = () => new ReviewerStatisticsService(read).GetActivityAsync(404, null, null);
        (await act.Should().ThrowAsync<NotFoundException>()).Which.Code.Should().Be("subject.not_found");
    }

    public void Dispose() => _db.Dispose();
}

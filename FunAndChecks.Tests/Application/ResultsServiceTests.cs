using FluentAssertions;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Results;
using FunAndChecks.Application.Students;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Infrastructure.Caching;
using FunAndChecks.Tests.Common;
using Xunit;

namespace FunAndChecks.Tests.Application;

public class ResultsServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly ResultsCacheService _cache = new();

    [Fact]
    public async Task GetSubjectResults_TotalExcludesGrades_ButGradesShownSeparately()
    {
        int subjectId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var task = ctx.Task(subject, maxPoints: 10);
        var component = ctx.Component(subject, maxPoints: 100);
        await ctx.SaveChangesAsync();
        subjectId = subject.Id;

        ctx.Submissions.Add(new Submission
        {
            StudentId = student.Id, TaskId = task.Id, AdminId = admin.Id,
            Status = SubmissionStatus.Accepted, SubmittedAt = DateTime.UtcNow,
        });
        ctx.StudentGrades.Add(new StudentGrade
        {
            GradeComponentId = component.Id, StudentId = student.Id, AdminId = admin.Id,
            Points = 30, UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();

        var sut = new ResultsService(ctx, _cache);
        var results = await sut.GetSubjectResultsAsync(subjectId);

        results.GradeColumns.Should().ContainSingle();
        results.UserResults.Should().ContainSingle();
        // Оценки-категории НЕ входят в Σ — только баллы задач.
        results.UserResults[0].TotalPoints.Should().Be(10);
        results.UserResults[0].Grades[component.Id].Should().Be(30);
    }

    [Fact]
    public async Task Tasks_AreOrderedLexicographicallyByName_InTableAndStudentResults()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        // Создаём вперемешку: порядок создания не должен влиять на порядок в списках.
        foreach (var name in new[] { "1.2", "Лаба 10", "1.01", "лаба 2", "1.1" }) ctx.Task(subject, name: name);
        await ctx.SaveChangesAsync();
        string[] expected = ["1.01", "1.1", "1.2", "Лаба 10", "лаба 2"];

        var sut = new ResultsService(ctx, _cache);

        (await sut.GetSubjectResultsAsync(subject.Id)).TaskHeaders.Select(t => t.TaskName).Should().Equal(expected);
        (await sut.GetStudentResultsAsync(student.Id, subject.Id)).TaskResults.Select(t => t.TaskName).Should().Equal(expected);
    }

    [Fact]
    public async Task Tasks_InGroups_FollowUngroupedTasks_InTableAndStudentResults()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var labs = ctx.TaskGroup(subject, "Лабы");
        var modules = ctx.TaskGroup(subject, "Модули");
        (string, TaskGroup?)[] tasks = [("1.2", labs), ("Экзамен", null), ("М 2", modules), ("1.01", labs), ("М 1", modules)];
        foreach (var (name, taskGroup) in tasks)
            ctx.Task(subject, name: name, group: taskGroup);
        await ctx.SaveChangesAsync();
        string[] expected = ["Экзамен", "1.01", "1.2", "М 1", "М 2"];

        var sut = new ResultsService(ctx, _cache);

        (await sut.GetSubjectResultsAsync(subject.Id)).TaskHeaders.Select(t => t.TaskName).Should().Equal(expected);
        (await sut.GetStudentResultsAsync(student.Id, subject.Id)).TaskResults.Select(t => t.TaskName).Should().Equal(expected);
    }

    [Fact]
    public async Task GetSubjectResults_UsesCacheOnSecondCall()
    {
        int subjectId;
        await using var ctx = _db.NewContext();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        subjectId = subject.Id;

        var sut = new ResultsService(ctx, _cache);
        var first = await sut.GetSubjectResultsAsync(subjectId);
        var second = await sut.GetSubjectResultsAsync(subjectId);

        second.Should().BeSameAs(first);

        _cache.Invalidate(subjectId);
        var third = await sut.GetSubjectResultsAsync(subjectId);
        third.Should().NotBeSameAs(first);
    }

    [Fact]
    public async Task GetSubjectResults_UnknownSubject_Throws()
    {
        await using var ctx = _db.NewContext();
        var sut = new ResultsService(ctx, _cache);
        var act = () => sut.GetSubjectResultsAsync(404);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task GetStudentResults_MaxPointsFromTasksOnly_GradesSeparate()
    {
        Guid studentId; int subjectId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        var task = ctx.Task(subject, maxPoints: 10);
        ctx.Component(subject, maxPoints: 100);
        await ctx.SaveChangesAsync();
        studentId = student.Id; subjectId = subject.Id;

        var sut = new ResultsService(ctx, _cache);
        var result = await sut.GetStudentResultsAsync(studentId, subjectId);

        // Колонки-оценки идут отдельным списком, в максимум по задачам не входят.
        result.MaxPointsPossible.Should().Be(10);
    }

    [Fact]
    public async Task GetSubjectResults_SendsOnlySubmittedCells_TotalUnchanged()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin(letter: "K", color: "#abcdef");
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var accepted = ctx.Task(subject, maxPoints: 10, name: "A");
        var rejected = ctx.Task(subject, maxPoints: 10, name: "B");
        var untouched = ctx.Task(subject, maxPoints: 10, name: "C");
        await ctx.SaveChangesAsync();
        ctx.Submissions.AddRange(
            new Submission { StudentId = student.Id, TaskId = accepted.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = DateTime.UtcNow },
            new Submission { StudentId = student.Id, TaskId = rejected.Id, AdminId = admin.Id, Status = SubmissionStatus.Rejected, SubmittedAt = DateTime.UtcNow });
        await ctx.SaveChangesAsync();

        var row = (await new ResultsService(ctx, _cache).GetSubjectResultsAsync(subject.Id)).UserResults.Single();

        // Не сданная задача — без ячейки: на 100+ задачах пустые ячейки раздували каждый ответ.
        row.Results.Keys.Should().BeEquivalentTo([accepted.Id, rejected.Id]);
        row.Results[accepted.Id].Should().Be(new ResultCellDto("+", "#abcdef", SubmissionStatus.Accepted));
        row.Results[rejected.Id].Should().Be(new ResultCellDto("K", "#abcdef", SubmissionStatus.Rejected, admin.Id));
        row.Results.ContainsKey(untouched.Id).Should().BeFalse();
        row.TotalPoints.Should().Be(10);
    }

    [Fact]
    public async Task GetStudentColors_MatchesTableStudents_FromDatabaseAndFromCache()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var otherGroup = ctx.Group("M8O-999");
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var painted = ctx.Student(group, "Painted");
        painted.Color = "#ff0000";
        var plain = ctx.Student(group, "Plain");
        ctx.Student(otherGroup, "Outsider");
        await ctx.SaveChangesAsync();
        var sut = new ResultsService(ctx, _cache);
        StudentColorUpdateDto[] expected = [new(painted.Id, "#ff0000"), new(plain.Id, null)];

        // Без кэша — лёгкий запрос по базе.
        (await sut.GetStudentColorsAsync(subject.Id)).Should().BeEquivalentTo(expected);

        // С построенной таблицей — из кэша, те же студенты.
        await sut.GetSubjectResultsAsync(subject.Id);
        (await sut.GetStudentColorsAsync(subject.Id)).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task GetStudentColors_UnknownSubject_Throws()
    {
        await using var ctx = _db.NewContext();
        var act = () => new ResultsService(ctx, _cache).GetStudentColorsAsync(404);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task Rank_EqualPointsShareAPlace_NextPlaceSkipsTheTiedGroup()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        // Баллы 90, 80, 80, 60, 0: задачи по 10, у каждого своё число зачтённых.
        var tasks = Enumerable.Range(1, 9).Select(i => ctx.Task(subject, maxPoints: 10, name: $"T{i}")).ToList();
        var students = new[] { ("Alpha", 9), ("Delta", 8), ("Bravo", 8), ("Echo", 6), ("Zulu", 0) }
            .Select(s => (Student: ctx.Student(group, s.Item1), Accepted: s.Item2)).ToList();
        await ctx.SaveChangesAsync();
        var reachedAt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        foreach (var (student, accepted) in students)
            foreach (var task in tasks.Take(accepted))
                ctx.Submissions.Add(new Submission
                {
                    StudentId = student.Id, TaskId = task.Id, AdminId = admin.Id,
                    Status = SubmissionStatus.Accepted, SubmittedAt = reachedAt,
                });
        await ctx.SaveChangesAsync();

        var rows = (await new ResultsService(ctx, _cache).GetSubjectResultsAsync(subject.Id)).UserResults;

        rows.Select(r => r.TotalPoints).Should().Equal(90, 80, 80, 60, 0);
        rows.Select(r => r.Rank).Should().Equal(1, 2, 2, 4, 5);
        // При равных баллах и одном времени достижения порядок отображения — по ФИО.
        rows.Select(r => r.LastName).Should().Equal("Alpha", "Bravo", "Delta", "Echo", "Zulu");
    }

    [Fact]
    public async Task Rank_EqualPoints_OrdersByFirstReachedTime_WhileKeepingSharedPlace()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var t1 = ctx.Task(subject, maxPoints: 10, name: "T1");
        var t2 = ctx.Task(subject, maxPoints: 10, name: "T2");
        // Zulu достиг 20 баллов раньше всех, Alpha — последним (но по ФИО Alpha идёт первым).
        var alpha = ctx.Student(group, "Alpha");
        var middle = ctx.Student(group, "Middle");
        var zulu = ctx.Student(group, "Zulu");
        await ctx.SaveChangesAsync();
        var baseTime = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        ctx.Submissions.AddRange(
            // Zulu: T1 и T2 зачтены к 10:05
            new Submission { StudentId = zulu.Id, TaskId = t1.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = baseTime.AddMinutes(1) },
            new Submission { StudentId = zulu.Id, TaskId = t2.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = baseTime.AddMinutes(5) },
            // Middle: достиг 20 баллов в 10:10 (даже если первая задача была сдана раньше)
            new Submission { StudentId = middle.Id, TaskId = t1.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = baseTime },
            new Submission { StudentId = middle.Id, TaskId = t2.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = baseTime.AddMinutes(10) },
            // Alpha: достиг 20 баллов в 10:20
            new Submission { StudentId = alpha.Id, TaskId = t1.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = baseTime.AddMinutes(2) },
            new Submission { StudentId = alpha.Id, TaskId = t2.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = baseTime.AddMinutes(20) },
            // Поздний отказ по другой задаче не должен влиять — но здесь обе зачтены.
            new Submission { StudentId = zulu.Id, TaskId = t1.Id, AdminId = admin.Id, Status = SubmissionStatus.Accepted, SubmittedAt = baseTime.AddMinutes(1) }
        );
        await ctx.SaveChangesAsync();

        var rows = (await new ResultsService(ctx, _cache).GetSubjectResultsAsync(subject.Id)).UserResults;

        rows.Select(r => r.TotalPoints).Should().Equal(20, 20, 20);
        rows.Select(r => r.Rank).Should().Equal(1, 1, 1);
        rows.Select(r => r.LastName).Should().Equal("Zulu", "Middle", "Alpha");
    }

    [Fact]
    public async Task Rank_CountsOnlyActiveStudentsOfLinkedGroups_AndFollowsOtherStudentsPoints()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var linked = ctx.Group("Linked");
        var other = ctx.Group("Other");
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(linked, subject);
        var task = ctx.Task(subject, maxPoints: 10);
        var me = ctx.Student(linked, "Me");
        var rival = ctx.Student(linked, "Rival");
        var inactive = ctx.Student(linked, "Gone");
        inactive.IsActive = false;
        var outsider = ctx.Student(other, "Outsider");
        await ctx.SaveChangesAsync();
        foreach (var student in new[] { me, inactive, outsider })
            ctx.Submissions.Add(new Submission
            {
                StudentId = student.Id, TaskId = task.Id, AdminId = admin.Id,
                Status = SubmissionStatus.Accepted, SubmittedAt = DateTime.UtcNow,
            });
        await ctx.SaveChangesAsync();
        var sut = new ResultsService(ctx, _cache);

        var before = (await sut.GetSubjectResultsAsync(subject.Id)).UserResults;
        before.Should().HaveCount(2);
        before.Single(r => r.StudentId == me.Id).Rank.Should().Be(1);
        before.Single(r => r.StudentId == rival.Id).Rank.Should().Be(2);

        // Соперник догнал: после сброса кэша (как делает SubmissionService) место пересчитано в том же снимке.
        ctx.Submissions.Add(new Submission
        {
            StudentId = rival.Id, TaskId = task.Id, AdminId = admin.Id,
            Status = SubmissionStatus.Accepted, SubmittedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();
        _cache.Invalidate(subject.Id);

        var after = (await sut.GetSubjectResultsAsync(subject.Id)).UserResults;
        after.Select(r => r.Rank).Should().Equal(1, 1);
    }

    [Fact]
    public async Task AbsentGrade_AppearsInAbsentGrades_StudentResults_AndXlsxExport()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 5, minPoints: 2, name: "Экзамен");
        await ctx.SaveChangesAsync();

        ctx.StudentGrades.Add(new StudentGrade
        {
            GradeComponentId = component.Id,
            StudentId = student.Id,
            AdminId = admin.Id,
            Points = 0,
            IsAbsent = true,
            UpdatedAt = DateTime.UtcNow,
        });
        await ctx.SaveChangesAsync();

        var sut = new ResultsService(ctx, _cache);
        var table = await sut.GetSubjectResultsAsync(subject.Id);
        var row = table.UserResults.Should().ContainSingle().Subject;
        row.Grades.Should().NotContainKey(component.Id);
        row.AbsentGrades.Should().Contain(component.Id);

        var studentResults = await sut.GetStudentResultsAsync(student.Id, subject.Id);
        studentResults.Grades.Should().ContainSingle(g => g.ComponentId == component.Id && g.IsAbsent);

        var xlsxBytes = FunAndChecks.Export.ResultsXlsxExporter.Build(table);
        using var stream = new MemoryStream(xlsxBytes);
        using var wb = new ClosedXML.Excel.XLWorkbook(stream);
        wb.Worksheet(1).Cell(2, 5).GetString().Should().Be("ня");
    }

    public void Dispose() => _db.Dispose();
}

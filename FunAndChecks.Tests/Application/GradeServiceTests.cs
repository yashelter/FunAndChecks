using FluentAssertions;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Grades;
using FunAndChecks.Tests.Common;
using NSubstitute;
using Xunit;
using Microsoft.Extensions.Logging.Abstractions;

namespace FunAndChecks.Tests.Application;

public class GradeServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly IResultsCacheService _cache = Substitute.For<IResultsCacheService>();
    private readonly IResultsNotifier _notifier = Substitute.For<IResultsNotifier>();

    private GradeService CreateSut(Infrastructure.Persistence.ApplicationDbContext ctx) =>
        new(ctx,
            ctx.Access(),
            _cache,
            _notifier,
            new CreateGradeComponentRequestValidator(),
            new UpdateGradeComponentRequestValidator(),
            new SetGradeRequestValidator(), NullLogger<GradeService>.Instance);

    [Fact]
    public async Task CreateComponent_AddsColumn_AndInvalidatesCache()
    {
        Guid adminId; int subjectId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        adminId = admin.Id; subjectId = subject.Id;

        var sut = CreateSut(ctx);
        var result = await sut.CreateComponentAsync(adminId, subjectId, new CreateGradeComponentRequest("Exam", 0, 50));

        result.MaxPoints.Should().Be(50);
        (await sut.GetComponentsAsync(subjectId)).Should().ContainSingle();
        _cache.Received().Invalidate(subjectId);
    }

    [Fact]
    public async Task CreateComponent_WhenRestricted_Throws()
    {
        Guid adminId; int subjectId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        adminId = admin.Id; subjectId = subject.Id;

        await ctx.Access().SetSubjectRestrictedAsync(adminId, subjectId, true);

        var sut = CreateSut(ctx);
        var act = () => sut.CreateComponentAsync(adminId, subjectId, new CreateGradeComponentRequest("Exam", 0, 50));
        await act.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task SetGrade_IsUpsert_AndNotifies()
    {
        Guid adminId, studentId; int componentId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 100);
        await ctx.SaveChangesAsync();
        adminId = admin.Id; studentId = student.Id; componentId = component.Id;

        var sut = CreateSut(ctx);
        await sut.SetGradeAsync(adminId, componentId, studentId, new SetGradeRequest(40, "ok"));
        await sut.SetGradeAsync(adminId, componentId, studentId, new SetGradeRequest(80, "better"));

        var grades = await sut.GetStudentGradesAsync(adminId, studentId, subject.Id);
        grades.Should().ContainSingle();
        grades[0].Points.Should().Be(80);
        Func<Task> shrink = () => sut.UpdateComponentAsync(adminId, componentId, new UpdateGradeComponentRequest("Test", 0, 50));
        (await shrink.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("grade.range_conflict");
        component.MaxPoints.Should().Be(100);
        await _notifier.Received(2).GradeUpdatedAsync(subject.Id, Arg.Any<GradeUpdateDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetStudentGrades_WhenNotEnrolled_ThrowsConflict()
    {
        Guid adminId, studentId; int subjectId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group); // группа не привязана к предмету — студент не зачислен
        await ctx.SaveChangesAsync();
        adminId = admin.Id; studentId = student.Id; subjectId = subject.Id;

        var sut = CreateSut(ctx);
        var act = () => sut.GetStudentGradesAsync(adminId, studentId, subjectId);

        await act.Should().ThrowAsync<ConflictException>()
            .Where(ex => ex.Code == "student.not_enrolled");
    }

    [Fact]
    public async Task SetGrade_ExceedingMax_Throws()
    {
        Guid adminId, studentId; int componentId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 100);
        await ctx.SaveChangesAsync();
        adminId = admin.Id; studentId = student.Id; componentId = component.Id;

        var sut = CreateSut(ctx);
        var act = () => sut.SetGradeAsync(adminId, componentId, studentId, new SetGradeRequest(101, null));
        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task SetGrade_WhenStudentGroupIsNotLinked_RejectsWholeOperation()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 10);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var act = () => sut.SetGradeAsync(admin.Id, component.Id, student.Id, new SetGradeRequest(5, null));

        var error = await act.Should().ThrowAsync<ConflictException>();
        error.Which.Code.Should().Be("student.not_enrolled");
        ctx.StudentGrades.Should().BeEmpty();
        _cache.DidNotReceive().Invalidate(subject.Id);
    }

    [Fact]
    public async Task SetGrade_WhenNotificationFails_KeepsCommittedGrade()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 10);
        await ctx.SaveChangesAsync();
        _notifier.GradeUpdatedAsync(subject.Id, Arg.Any<GradeUpdateDto>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("SignalR unavailable")));

        var sut = CreateSut(ctx);
        await sut.SetGradeAsync(admin.Id, component.Id, student.Id, new SetGradeRequest(5, null));

        ctx.StudentGrades.Should().ContainSingle(g => g.Points == 5);
        _cache.Received().Invalidate(subject.Id);
    }

    [Fact]
    public async Task SetGrade_BelowMin_Throws()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 5, minPoints: 2);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var act = () => sut.SetGradeAsync(admin.Id, component.Id, student.Id, new SetGradeRequest(1, null));
        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task SetGrade_WithinRange_Succeeds()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 5, minPoints: 2);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        await sut.SetGradeAsync(admin.Id, component.Id, student.Id, new SetGradeRequest(4, "хорошо"));

        var grades = await sut.GetStudentGradesAsync(admin.Id, student.Id, subject.Id);
        grades.Should().ContainSingle();
        grades[0].Points.Should().Be(4);
        grades[0].MinPoints.Should().Be(2);
    }

    [Fact]
    public async Task UpdateComponent_ChangesRange_AndInvalidatesCache()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        var component = ctx.Component(subject, maxPoints: 100);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var updated = await sut.UpdateComponentAsync(admin.Id, component.Id, new UpdateGradeComponentRequest("Курсовая", 2, 5));

        updated.Name.Should().Be("Курсовая");
        updated.MinPoints.Should().Be(2);
        updated.MaxPoints.Should().Be(5);
        _cache.Received().Invalidate(subject.Id);
    }

    [Fact]
    public async Task SetGrade_Absent_SucceedsRegardlessOfRange_AndDoesNotBlockRangeUpdate()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var component = ctx.Component(subject, maxPoints: 5, minPoints: 2);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        await sut.SetGradeAsync(admin.Id, component.Id, student.Id, new SetGradeRequest(0, null, IsAbsent: true));

        var grades = await sut.GetStudentGradesAsync(admin.Id, student.Id, subject.Id);
        grades.Should().ContainSingle();
        grades[0].IsAbsent.Should().BeTrue();
        grades[0].Points.Should().Be(0);
        await _notifier.Received(1).GradeUpdatedAsync(
            subject.Id,
            Arg.Is<GradeUpdateDto>(u => u.StudentId == student.Id && u.ComponentId == component.Id && u.IsAbsent && !u.Removed),
            Arg.Any<CancellationToken>());

        // Сужение диапазона не конфликтует с выставленным «ня».
        var updated = await sut.UpdateComponentAsync(admin.Id, component.Id, new UpdateGradeComponentRequest("Exam", 3, 5));
        updated.MinPoints.Should().Be(3);

        // Перевыставление числовой оценки сбрасывает флаг «ня».
        await sut.SetGradeAsync(admin.Id, component.Id, student.Id, new SetGradeRequest(4, null));
        grades = await sut.GetStudentGradesAsync(admin.Id, student.Id, subject.Id);
        grades.Should().ContainSingle();
        grades[0].IsAbsent.Should().BeFalse();
        grades[0].Points.Should().Be(4);
    }

    public void Dispose() => _db.Dispose();
}

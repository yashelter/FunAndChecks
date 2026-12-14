using FluentAssertions;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Submissions;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Tests.Common;
using NSubstitute;
using Xunit;
using Microsoft.Extensions.Logging.Abstractions;

namespace FunAndChecks.Tests.Application;

public class SubmissionServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly IResultsCacheService _cache = Substitute.For<IResultsCacheService>();
    private readonly IResultsNotifier _notifier = Substitute.For<IResultsNotifier>();

    private SubmissionService CreateSut(Infrastructure.Persistence.ApplicationDbContext ctx) =>
        new(ctx, ctx.Access(), _cache, _notifier, new CreateSubmissionRequestValidator(), NullLogger<SubmissionService>.Instance);

    [Fact]
    public async Task Create_Valid_InvalidatesCacheAndNotifies()
    {
        Guid adminId, studentId; int taskId, subjectId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var task = ctx.Task(subject);
        await ctx.SaveChangesAsync();
        adminId = admin.Id; studentId = student.Id; taskId = task.Id; subjectId = subject.Id;

        var sut = CreateSut(ctx);
        await sut.CreateAsync(adminId, new CreateSubmissionRequest(studentId, taskId, SubmissionStatus.Accepted, null));

        ctx.Submissions.Should().ContainSingle();
        _cache.Received().Invalidate(subjectId);
        await _notifier.Received(1).ResultUpdatedAsync(subjectId, Arg.Any<ResultUpdateDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_WhenSubjectRestricted_Throws()
    {
        Guid adminId, studentId; int taskId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        var task = ctx.Task(subject);
        await ctx.SaveChangesAsync();
        adminId = admin.Id; studentId = student.Id; taskId = task.Id;

        await ctx.Access().SetSubjectRestrictedAsync(adminId, subject.Id, true);

        var sut = CreateSut(ctx);
        var act = () => sut.CreateAsync(adminId, new CreateSubmissionRequest(studentId, taskId, SubmissionStatus.Accepted, null));
        await act.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task Create_WhenStudentGroupRestricted_Throws()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var task = ctx.Task(subject);
        await ctx.SaveChangesAsync();
        await ctx.Access().SetGroupRestrictedAsync(admin.Id, group.Id, true);

        var act = () => CreateSut(ctx).CreateAsync(admin.Id,
            new CreateSubmissionRequest(student.Id, task.Id, SubmissionStatus.Accepted, null));

        await act.Should().ThrowAsync<ForbiddenException>();
        ctx.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task Create_WhenStudentGroupIsNotLinked_RejectsWholeOperation()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        var task = ctx.Task(subject);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var act = () => sut.CreateAsync(admin.Id,
            new CreateSubmissionRequest(student.Id, task.Id, SubmissionStatus.Accepted, null));

        var error = await act.Should().ThrowAsync<ConflictException>();
        error.Which.Code.Should().Be("student.not_enrolled");
        ctx.Submissions.Should().BeEmpty();
        _cache.DidNotReceive().Invalidate(subject.Id);
    }

    [Fact]
    public async Task Create_WhenNotificationFails_KeepsCommittedSubmission()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var task = ctx.Task(subject);
        await ctx.SaveChangesAsync();
        _notifier.ResultUpdatedAsync(subject.Id, Arg.Any<ResultUpdateDto>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("SignalR unavailable")));

        var sut = CreateSut(ctx);
        await sut.CreateAsync(admin.Id,
            new CreateSubmissionRequest(student.Id, task.Id, SubmissionStatus.Accepted, null));

        ctx.Submissions.Should().ContainSingle();
        _cache.Received().Invalidate(subject.Id);
    }

    [Fact]
    public async Task Create_UnknownTask_ThrowsNotFound()
    {
        Guid adminId;
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        await ctx.SaveChangesAsync();
        adminId = admin.Id;

        var sut = CreateSut(ctx);
        var act = () => sut.CreateAsync(adminId, new CreateSubmissionRequest(Guid.NewGuid(), 999, SubmissionStatus.Accepted, null));
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task CreateBatch_AppliesNewStatuses_SkipsAlreadyMatching_AndInvalidatesCacheOnce()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var s1 = ctx.Student(group, "Абрамов");
        var s2 = ctx.Student(group, "Борисов");
        var t1 = ctx.Task(subject, name: "ЛР-1");
        var t2 = ctx.Task(subject, name: "ЛР-2");
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        await sut.CreateAsync(admin.Id, new CreateSubmissionRequest(s1.Id, t1.Id, SubmissionStatus.Accepted, null));
        _cache.ClearReceivedCalls();
        _notifier.ClearReceivedCalls();

        var result = await sut.CreateBatchAsync(admin.Id, new BatchSubmissionRequest(subject.Id,
        [
            new BatchSubmissionItem(s1.Id, t1.Id, SubmissionStatus.Accepted), // already accepted -> skipped
            new BatchSubmissionItem(s1.Id, t2.Id, SubmissionStatus.Accepted),
            new BatchSubmissionItem(s2.Id, t1.Id, SubmissionStatus.Accepted),
            new BatchSubmissionItem(s2.Id, t2.Id, SubmissionStatus.Rejected),
        ]));

        result.AppliedCount.Should().Be(3);
        result.SkippedCount.Should().Be(1);
        result.Applied.Should().HaveCount(3);
        ctx.Submissions.Count().Should().Be(4);
        _cache.Received(1).Invalidate(subject.Id);
        await _notifier.Received(3).ResultUpdatedAsync(subject.Id, Arg.Any<ResultUpdateDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateBatch_WhenAnyGroupRestricted_ThrowsForbidden_AndCommitsNothing()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var gOpen = ctx.Group("Open");
        var gClosed = ctx.Group("Closed");
        var subject = ctx.Subject();
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(gOpen, subject);
        ctx.LinkGroupSubject(gClosed, subject);
        ctx.AdminGroupAccesses.Add(new Domain.Entities.AdminGroupAccess
        {
            AdminId = admin.Id,
            GroupId = gClosed.Id,
            IsRestricted = true
        });
        var sOpen = ctx.Student(gOpen);
        var sClosed = ctx.Student(gClosed);
        var task = ctx.Task(subject);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var act = () => sut.CreateBatchAsync(admin.Id, new BatchSubmissionRequest(subject.Id,
        [
            new BatchSubmissionItem(sOpen.Id, task.Id, SubmissionStatus.Accepted),
            new BatchSubmissionItem(sClosed.Id, task.Id, SubmissionStatus.Accepted),
        ]));

        await act.Should().ThrowAsync<ForbiddenException>();
        ctx.Submissions.Should().BeEmpty();
        _cache.DidNotReceive().Invalidate(subject.Id);
    }

    [Fact]
    public async Task CreateBatch_WhenTaskFromAnotherSubject_ThrowsNotFound()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var s1 = ctx.Subject("S1");
        var s2 = ctx.Subject("S2");
        ctx.GrantSubject(admin, s1);
        ctx.GrantSubject(admin, s2);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, s1);
        var student = ctx.Student(group);
        var foreignTask = ctx.Task(s2);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var act = () => sut.CreateBatchAsync(admin.Id, new BatchSubmissionRequest(s1.Id,
        [
            new BatchSubmissionItem(student.Id, foreignTask.Id, SubmissionStatus.Accepted),
        ]));

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task UndoBatch_RevertsOwnFreshMarks_AndSkipsOthersOrExpired()
    {
        await using var ctx = _db.NewContext();
        var admin1 = ctx.Admin("A");
        var admin2 = ctx.Admin("B");
        var group = ctx.Group();
        var subject = ctx.Subject();
        ctx.GrantSubject(admin1, subject);
        ctx.GrantSubject(admin2, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var tFresh = ctx.Task(subject, name: "T1");
        var tOtherAdmin = ctx.Task(subject, name: "T2");
        var tExpired = ctx.Task(subject, name: "T3");
        await ctx.SaveChangesAsync();

        // Previous rejected attempt + fresh accepted by admin1 -> undo should restore Rejected
        ctx.Submissions.Add(new Domain.Entities.Submission
        {
            StudentId = student.Id, TaskId = tFresh.Id, AdminId = admin2.Id,
            Status = SubmissionStatus.Rejected, SubmittedAt = DateTime.UtcNow.AddHours(-2)
        });
        ctx.Submissions.Add(new Domain.Entities.Submission
        {
            StudentId = student.Id, TaskId = tFresh.Id, AdminId = admin1.Id,
            Status = SubmissionStatus.Accepted, SubmittedAt = DateTime.UtcNow
        });
        // Fresh mark by admin2 -> admin1 cannot undo
        ctx.Submissions.Add(new Domain.Entities.Submission
        {
            StudentId = student.Id, TaskId = tOtherAdmin.Id, AdminId = admin2.Id,
            Status = SubmissionStatus.Accepted, SubmittedAt = DateTime.UtcNow
        });
        // Old mark by admin1 (>10 min) -> cannot undo
        ctx.Submissions.Add(new Domain.Entities.Submission
        {
            StudentId = student.Id, TaskId = tExpired.Id, AdminId = admin1.Id,
            Status = SubmissionStatus.Accepted, SubmittedAt = DateTime.UtcNow.AddMinutes(-20)
        });
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var result = await sut.UndoBatchAsync(admin1.Id, new BatchUndoSubmissionRequest(subject.Id,
        [
            new StudentTaskKey(student.Id, tFresh.Id),
            new StudentTaskKey(student.Id, tOtherAdmin.Id),
            new StudentTaskKey(student.Id, tExpired.Id),
        ]));

        result.UndoneCount.Should().Be(1);
        result.SkippedCount.Should().Be(2);
        result.Undone.Should().ContainSingle().Which.Should().Be(new BatchUndoItemResult(student.Id, tFresh.Id, SubmissionStatus.Rejected));
        _cache.Received(1).Invalidate(subject.Id);
    }

    public void Dispose() => _db.Dispose();
}

using FluentAssertions;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Queues;
using FunAndChecks.Tests.Common;
using NSubstitute;
using Xunit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace FunAndChecks.Tests.Application;

public class QueueServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly IQueueNotifier _notifier = Substitute.For<IQueueNotifier>();


    private QueueService CreateSut(Infrastructure.Persistence.ApplicationDbContext ctx) =>
        new(ctx,
            _notifier,
            ctx.Access(),
            new CreateQueueEventRequestValidator(),
            new UpdateQueueEventRequestValidator(), NullLogger<QueueService>.Instance);

    [Fact]
    public async Task CreateEvent_WithAutoFillGroup_AddsAllStudents_StoresGroups_AndKeepsSelfJoinFromRequest()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        ctx.Student(group, "A");
        ctx.Student(group, "B");
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Defense", DateTime.UtcNow.AddDays(1), subject.Id, AllowSelfJoin: false, AutoFillGroupIds: [group.Id]));
        var open = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Open", DateTime.UtcNow.AddDays(1), subject.Id, AllowSelfJoin: true, AutoFillGroupIds: [group.Id]));

        created.AllowSelfJoin.Should().BeFalse();
        open.AllowSelfJoin.Should().BeTrue();
        var details = await sut.GetDetailsAsync(created.Id);
        details.Participants.Should().HaveCount(2);
        (await ctx.QueueEvents.Where(e => e.Id == created.Id).SelectMany(e => e.AutoFillGroups).Select(g => g.Id).ToListAsync())
            .Should().Equal(group.Id);
        await _notifier.Received(2).QueueListChangedAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateEvent_AutoFillWithRestrictedGroup_ThrowsForbidden()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        await ctx.SaveChangesAsync();
        await ctx.Access().SetGroupRestrictedAsync(admin.Id, group.Id, true);

        var sut = CreateSut(ctx);
        var act = () => sut.CreateEventAsync(admin.Id,
            new CreateQueueEventRequest("Defense", DateTime.UtcNow.AddDays(1), subject.Id, AutoFillGroupIds: [group.Id]));

        var thrown = await act.Should().ThrowAsync<ForbiddenException>();
        thrown.Which.Code.Should().Be("access.group_restricted");
    }

    [Fact]
    public async Task Join_WhenSelfJoinDisabled_Throws()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Closed", DateTime.UtcNow.AddDays(1), subject.Id, AllowSelfJoin: false));

        var act = () => sut.JoinAsync(created.Id, student.Id);
        await act.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task GetActiveEvents_UsesTwentyFourHourGracePeriod()
    {
        await using var ctx = _db.NewContext();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        await ctx.SaveChangesAsync();
        ctx.QueueEvents.AddRange(
            new FunAndChecks.Domain.Entities.QueueEvent
            {
                Name = "Still active", SubjectId = subject.Id, EventDateTime = DateTime.UtcNow.AddHours(-23),
            },
            new FunAndChecks.Domain.Entities.QueueEvent
            {
                Name = "Expired", SubjectId = subject.Id, EventDateTime = DateTime.UtcNow.AddHours(-25),
            });
        await ctx.SaveChangesAsync();

        var events = await CreateSut(ctx).GetActiveEventsAsync();

        events.Select(queueEvent => queueEvent.Name).Should().ContainSingle().Which.Should().Be("Still active");
    }

    [Fact]
    public async Task Join_WhenAllowed_AddsParticipant()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Open", DateTime.UtcNow.AddDays(1), subject.Id));

        await sut.JoinAsync(created.Id, student.Id);

        var details = await sut.GetDetailsAsync(created.Id);
        details.Participants.Should().ContainSingle();
        details.AllowSelfJoin.Should().BeTrue();
    }

    [Fact]
    public async Task Join_Twice_ThrowsAlreadyJoinedConflict()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();
        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Open", DateTime.UtcNow.AddDays(1), subject.Id));
        await sut.JoinAsync(created.Id, student.Id);

        var act = () => sut.JoinAsync(created.Id, student.Id);

        var thrown = await act.Should().ThrowAsync<ConflictException>();
        thrown.Which.Code.Should().Be("queue.already_joined");
        ctx.ChangeTracker.Entries<FunAndChecks.Domain.Entities.QueueEntry>()
            .Should().OnlyContain(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Unchanged);
    }

    [Fact]
    public async Task Join_UnrelatedDatabaseFailure_IsNotMaskedAsDuplicateConflict()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();
        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Open", DateTime.UtcNow.AddDays(1), subject.Id));
        ctx.Tasks.Add(new FunAndChecks.Domain.Entities.CourseTask
        {
            Name = "Broken unrelated entity",
            Description = string.Empty,
            MaxPoints = 1,
            SubjectId = int.MaxValue,
        });

        var act = () => sut.JoinAsync(created.Id, student.Id);

        await act.Should().ThrowAsync<Microsoft.EntityFrameworkCore.DbUpdateException>();
    }

    [Fact]
    public async Task DeleteEvent_RemovesIt()
    {
        await using var ctx = _db.NewContext();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Temp", DateTime.UtcNow.AddDays(1), subject.Id));

        await sut.DeleteEventAsync(queueCreator.Id, created.Id);

        var act = () => sut.GetDetailsAsync(created.Id);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task DeleteEvent_WhenSubjectRestricted_ThrowsAndKeepsEvent()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(admin.Id,
            new CreateQueueEventRequest("Protected", DateTime.UtcNow.AddDays(1), subject.Id));
        await ctx.Access().SetSubjectRestrictedAsync(admin.Id, subject.Id, true);

        var act = () => sut.DeleteEventAsync(admin.Id, created.Id);

        await act.Should().ThrowAsync<ForbiddenException>();
        (await sut.GetDetailsAsync(created.Id)).EventId.Should().Be(created.Id);
    }

    [Fact]
    public async Task GetDetails_IgnoresOlderAttempts()
    {
        await using var ctx = _db.NewContext();
        var admin = ctx.Admin();
        var group = ctx.Group();
        var subject = ctx.Subject();
        var queueCreator = ctx.Admin("Creator");
        ctx.GrantSubject(queueCreator, subject);
        ctx.GrantSubject(admin, subject);
        await ctx.SaveChangesAsync();
        ctx.LinkGroupSubject(group, subject);
        var student = ctx.Student(group);
        var task = ctx.Task(subject, maxPoints: 10);
        await ctx.SaveChangesAsync();

        var sut = CreateSut(ctx);
        var created = await sut.CreateEventAsync(queueCreator.Id,
            new CreateQueueEventRequest("Event", DateTime.UtcNow.AddDays(1), subject.Id));

        await sut.JoinAsync(created.Id, student.Id);

        // Older Accepted submission
        ctx.Submissions.Add(new FunAndChecks.Domain.Entities.Submission
        {
            Status = FunAndChecks.Domain.Enums.SubmissionStatus.Accepted,
            SubmittedAt = DateTime.UtcNow.AddDays(-2),
            StudentId = student.Id,
            TaskId = task.Id,
            AdminId = admin.Id
        });

        // Newer Rejected submission
        ctx.Submissions.Add(new FunAndChecks.Domain.Entities.Submission
        {
            Status = FunAndChecks.Domain.Enums.SubmissionStatus.Rejected,
            SubmittedAt = DateTime.UtcNow.AddDays(-1),
            StudentId = student.Id,
            TaskId = task.Id,
            AdminId = admin.Id
        });

        await ctx.SaveChangesAsync();

        var details = await sut.GetDetailsAsync(created.Id);

        details.Participants.Should().ContainSingle();
        details.Participants[0].TotalPoints.Should().Be(0);
    }

    public void Dispose() => _db.Dispose();
}

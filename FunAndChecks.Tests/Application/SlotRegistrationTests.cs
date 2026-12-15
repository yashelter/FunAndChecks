using FluentAssertions;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Notifications;
using FunAndChecks.Application.Slots;
using FunAndChecks.Application.Statistics;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Infrastructure.Persistence;
using FunAndChecks.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace FunAndChecks.Tests.Application;

public class SlotRegistrationTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly ISlotNotifier _slotNotifier = Substitute.For<ISlotNotifier>();
    private readonly IUserNotifier _userNotifier = Substitute.For<IUserNotifier>();
    private readonly INotificationService _notifications = Substitute.For<INotificationService>();

    private SlotPoolService PoolService(ApplicationDbContext db) => new(
        db,
        db.Access(),
        new SaveSlotPoolRequestValidator(),
        new UpdateSlotPoolMemberRequestValidator(),
        _slotNotifier,
        _userNotifier,
        NullLogger<SlotPoolService>.Instance);

    private SlotSessionService SessionService(ApplicationDbContext db) => new(
        db,
        db.Access(),
        new CreateSlotSessionRequestValidator(),
        new UpdateSlotSessionRequestValidator(),
        new ExtendSlotSessionRequestValidator(),
        new UpdateTimeSlotRequestValidator(),
        _slotNotifier,
        _userNotifier,
        _notifications,
        NullLogger<SlotSessionService>.Instance);

    private StudentSlotService StudentService(ApplicationDbContext db) => new(
        db,
        SessionService(db),
        _slotNotifier,
        NullLogger<StudentSlotService>.Instance);

    private sealed record SeedData(
        Guid AdminId,
        int SubjectId,
        int GroupAId,
        int GroupBId,
        Guid Alice,
        Guid Bob,
        Guid Charlie,
        int Task1Id,
        int Task2Id);

    private async Task<SeedData> SeedAsync()
    {
        await using var db = _db.NewContext();
        var admin = db.Admin();
        var subject = db.Subject("Algorithms");
        db.GrantSubject(admin, subject);
        var groupA = db.Group("IVT-21");
        var groupB = db.Group("IVT-22");
        await db.SaveChangesAsync();

        db.LinkGroupSubject(groupA, subject);
        db.LinkGroupSubject(groupB, subject);
        var alice = db.Student(groupA, "Alice");
        var bob = db.Student(groupA, "Bob");
        var charlie = db.Student(groupB, "Charlie");
        var t1 = db.Task(subject, maxPoints: 30, name: "Lab-1");
        var t2 = db.Task(subject, maxPoints: 20, name: "Lab-2");
        await db.SaveChangesAsync();

        return new(admin.Id, subject.Id, groupA.Id, groupB.Id, alice.Id, bob.Id, charlie.Id, t1.Id, t2.Id);
    }

    private async Task AcceptTaskAsync(Guid adminId, Guid studentId, int taskId)
    {
        await using var db = _db.NewContext();
        db.Submissions.Add(new Submission
        {
            StudentId = studentId,
            TaskId = taskId,
            AdminId = adminId,
            Status = SubmissionStatus.Accepted,
            SubmittedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task MultiplePools_BulkAddByStudentsGroupsAndFilter_AndLiveEditingPreservesBookings()
    {
        var data = await SeedAsync();
        await AcceptTaskAsync(data.AdminId, data.Alice, data.Task1Id); // 30 pts

        await using var db = _db.NewContext();
        var pools = PoolService(db);
        var sessions = SessionService(db);
        var studentApi = StudentService(db);

        var p1 = await pools.CreatePoolAsync(data.AdminId, new SaveSlotPoolRequest(
            "Coursework", null, data.SubjectId, true, null, null, null, null, SlotRepeatPolicy.OnSkipOnly, null, 0, null));
        var p2 = await pools.CreatePoolAsync(data.AdminId, new SaveSlotPoolRequest(
            "Colloquium Retake", null, data.SubjectId, true, null, null, null, null, SlotRepeatPolicy.NoRepeat, null, 0, null));

        var list = await pools.ListPoolsAsync(data.AdminId);
        list.Should().HaveCount(2);

        // Add Alice by explicit student multi-select, then Group B by groupId, then filter >= 30 pts (dedupes Alice)
        var r1 = await pools.AddMembersAsync(data.AdminId, p1.Id, new BulkAddSlotPoolMembersRequest(StudentIds: [data.Alice]));
        r1.AddedCount.Should().Be(1);

        var r2 = await pools.AddMembersAsync(data.AdminId, p1.Id, new BulkAddSlotPoolMembersRequest(GroupIds: [data.GroupBId]));
        r2.AddedCount.Should().Be(1); // Charlie

        var r3 = await pools.AddMembersAsync(data.AdminId, p1.Id, new BulkAddSlotPoolMembersRequest(FilterMinPoints: 25));
        r3.AddedCount.Should().Be(0);
        r3.AlreadyInPoolCount.Should().Be(1);

        var start = DateTime.UtcNow.AddHours(2);
        var session = await sessions.CreateSessionAsync(data.AdminId, p1.Id,
            new CreateSlotSessionRequest("Day 1", "Room 304", start, start.AddHours(1), 20, 0, 2));
        session.Slots.Should().HaveCount(3);

        var booking = await studentApi.BookSlotAsync(data.Alice, session.Slots[0].Id);
        booking.Status.Should().Be(SlotBookingStatus.Booked);

        // Live edit pool rules: raise MinPoints above Alice's 30 — existing booking must stay intact
        var updated = await pools.UpdatePoolAsync(data.AdminId, p1.Id, new SaveSlotPoolRequest(
            "Coursework Updated", "Bring laptop", data.SubjectId, true, null, null, 50, null, SlotRepeatPolicy.NoRepeat, null, 0, [data.Task2Id]));
        updated.Name.Should().Be("Coursework Updated");
        updated.MinPoints.Should().Be(50);

        var reloaded = await sessions.GetSessionAsync(data.AdminId, session.Id);
        reloaded.Slots[0].Bookings.Should().ContainSingle(b => b.StudentId == data.Alice && b.Status == SlotBookingStatus.Booked);
    }

    [Fact]
    public async Task SlotCapacity_AllowsMultipleStudentsUpToCapacity_AndBlocksOverflow()
    {
        var data = await SeedAsync();
        await using var db = _db.NewContext();
        var pools = PoolService(db);
        var sessions = SessionService(db);
        var studentApi = StudentService(db);

        var pool = await pools.CreatePoolAsync(data.AdminId, new SaveSlotPoolRequest(
            "Exam", null, data.SubjectId, true, null, null, null, null, SlotRepeatPolicy.OnSkipOnly, null, 0, null));
        await pools.AddMembersAsync(data.AdminId, pool.Id, new BulkAddSlotPoolMembersRequest(GroupIds: [data.GroupAId, data.GroupBId]));

        var start = DateTime.UtcNow.AddHours(3);
        var session = await sessions.CreateSessionAsync(data.AdminId, pool.Id,
            new CreateSlotSessionRequest("Day 1", null, start, start.AddMinutes(30), 15, 0, DefaultCapacity: 2));

        var slotId = session.Slots[0].Id;
        StudentActiveBookingSummaryDto alice = await studentApi.BookSlotAsync(data.Alice, slotId);
        await studentApi.BookSlotAsync(data.Bob, slotId);

        var third = () => studentApi.BookSlotAsync(data.Charlie, slotId);
        (await third.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.slot_full");

        await sessions.UpdateBookingStatusAsync(data.AdminId, session.Id, alice.BookingId,
            new UpdateSlotBookingStatusRequest(SlotBookingStatus.Skipped));
        await studentApi.BookSlotAsync(data.Charlie, slotId);
        Func<Task> reopen = () => sessions.UpdateBookingStatusAsync(data.AdminId, session.Id, alice.BookingId,
            new UpdateSlotBookingStatusRequest(SlotBookingStatus.Booked));
        (await reopen.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.slot_full");

        // Cannot block a booked slot, can block an empty slot
        var blockBooked = () => sessions.UpdateTimeSlotAsync(data.AdminId, session.Id, slotId, new UpdateTimeSlotRequest(2, true, "Break"));
        (await blockBooked.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.slot_has_bookings");

        await sessions.UpdateTimeSlotAsync(data.AdminId, session.Id, session.Slots[1].Id, new UpdateTimeSlotRequest(2, true, "Break"));
        var bookBlocked = () => studentApi.BookSlotAsync(data.Charlie, session.Slots[1].Id);
        (await bookBlocked.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.slot_blocked");
    }

    [Fact]
    public async Task Eligibility_EnforcesPointsTasksAndCooldown_AndBypassOverrides()
    {
        var data = await SeedAsync();
        await using var db = _db.NewContext();
        var pools = PoolService(db);
        var sessions = SessionService(db);
        var studentApi = StudentService(db);

        // Require 30 points, Lab-1 accepted, and 7-day cooldown
        var pool = await pools.CreatePoolAsync(data.AdminId, new SaveSlotPoolRequest(
            "Gated Defense", null, data.SubjectId, true, null, null, 30, 7 * 24 * 60, SlotRepeatPolicy.OnSkipOnly, null, 0, [data.Task1Id]));
        await pools.AddMembersAsync(data.AdminId, pool.Id, new BulkAddSlotPoolMembersRequest(StudentIds: [data.Alice, data.Bob]));

        var start = DateTime.UtcNow.AddHours(4);
        var session = await sessions.CreateSessionAsync(data.AdminId, pool.Id,
            new CreateSlotSessionRequest("Day 1", null, start, start.AddHours(1), 30, 0, 1));

        // Alice blocked by cooldown first (checked before points/tasks)
        var tryCooldown = () => studentApi.BookSlotAsync(data.Alice, session.Slots[0].Id);
        (await tryCooldown.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.cooldown_active");

        // Move Alice's AddedAtUtc 8 days back -> now blocked by min points
        var aliceMember = await db.SlotPoolMembers.SingleAsync(m => m.SlotPoolId == pool.Id && m.StudentId == data.Alice);
        aliceMember.AddedAtUtc = DateTime.UtcNow.AddDays(-8);
        await db.SaveChangesAsync();

        var tryPoints = () => studentApi.BookSlotAsync(data.Alice, session.Slots[0].Id);
        (await tryPoints.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.min_points_not_met");

        // Give Alice Lab-1 (30 pts + required task) -> booking succeeds!
        await AcceptTaskAsync(data.AdminId, data.Alice, data.Task1Id);
        var booked = await studentApi.BookSlotAsync(data.Alice, session.Slots[0].Id);
        booked.Status.Should().Be(SlotBookingStatus.Booked);

        // Bob still fails cooldown, points, and tasks — teacher grants BypassConditions -> succeeds!
        await pools.UpdateMemberAsync(data.AdminId, pool.Id, data.Bob, new UpdateSlotPoolMemberRequest(true, null, "Early admission"));
        var bobBooked = await studentApi.BookSlotAsync(data.Bob, session.Slots[1].Id);
        bobBooked.Status.Should().Be(SlotBookingStatus.Booked);
    }

    [Fact]
    public async Task MultiSessionMove_AndRepeatPolicies_WorkAcrossPoolSessions()
    {
        var data = await SeedAsync();
        await using var db = _db.NewContext();
        var pools = PoolService(db);
        var sessions = SessionService(db);
        var studentApi = StudentService(db);

        var pool = await pools.CreatePoolAsync(data.AdminId, new SaveSlotPoolRequest(
            "Multi-Day", null, data.SubjectId, true, null, null, null, null, SlotRepeatPolicy.OnSkipOnly, null, 0, null));
        await pools.AddMembersAsync(data.AdminId, pool.Id, new BulkAddSlotPoolMembersRequest(StudentIds: [data.Alice, data.Bob]));

        var day1Start = DateTime.UtcNow.AddHours(2);
        var day2Start = DateTime.UtcNow.AddDays(1);
        var s1 = await sessions.CreateSessionAsync(data.AdminId, pool.Id,
            new CreateSlotSessionRequest("Day 1", null, day1Start, day1Start.AddHours(1), 30, 0, 1));
        var s2 = await sessions.CreateSessionAsync(data.AdminId, pool.Id,
            new CreateSlotSessionRequest("Day 2", null, day2Start, day2Start.AddHours(1), 30, 0, 1));

        // Alice books Day 1, then atomically moves to Day 2
        var b1 = await studentApi.BookSlotAsync(data.Alice, s1.Slots[0].Id);
        var moved = await studentApi.MoveBookingAsync(data.Alice, b1.BookingId, new MoveSlotBookingRequest(s2.Slots[0].Id));
        moved.SessionId.Should().Be(s2.Id);
        moved.TimeSlotId.Should().Be(s2.Slots[0].Id);

        // Teacher marks Alice Skipped on Day 2 -> OnSkipOnly allows Alice to rebook Day 1!
        await sessions.UpdateBookingStatusAsync(data.AdminId, s2.Id, moved.BookingId, new UpdateSlotBookingStatusRequest(SlotBookingStatus.Skipped));
        var rebooked = await studentApi.BookSlotAsync(data.Alice, s1.Slots[0].Id);
        rebooked.SessionId.Should().Be(s1.Id);

        // Teacher finishes Alice -> OnSkipOnly now blocks any further booking in the pool
        await sessions.UpdateBookingStatusAsync(data.AdminId, s1.Id, rebooked.BookingId, new UpdateSlotBookingStatusRequest(SlotBookingStatus.Finished));
        var afterFinish = () => studentApi.BookSlotAsync(data.Alice, s2.Slots[1].Id);
        (await afterFinish.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.repeat_not_allowed");
    }

    [Fact]
    public async Task VisibilityAndAutoEnd24Hours_HideMenuWhenEnded_AndBlockBookings()
    {
        var data = await SeedAsync();
        await using var db = _db.NewContext();
        var pools = PoolService(db);
        var sessions = SessionService(db);
        var studentApi = StudentService(db);

        // Before any pool: hidden from student menu
        (await studentApi.GetVisibilityAsync(data.Alice)).HasVisiblePools.Should().BeFalse();

        var pool = await pools.CreatePoolAsync(data.AdminId, new SaveSlotPoolRequest(
            "AutoEnd Pool", null, data.SubjectId, true, null, null, null, null, SlotRepeatPolicy.NoRepeat, null, 0, null));
        await pools.AddMembersAsync(data.AdminId, pool.Id, new BulkAddSlotPoolMembersRequest(StudentIds: [data.Alice]));

        // Pool without sessions yet -> still hidden
        (await studentApi.GetVisibilityAsync(data.Alice)).HasVisiblePools.Should().BeFalse();

        // Add active session -> visible!
        var start = DateTime.UtcNow.AddHours(1);
        var session = await sessions.CreateSessionAsync(data.AdminId, pool.Id,
            new CreateSlotSessionRequest("Today", null, start, start.AddHours(1), 30, 0, 1));
        var vis = await studentApi.GetVisibilityAsync(data.Alice);
        vis.HasVisiblePools.Should().BeTrue();
        vis.ActivePoolsCount.Should().Be(1);

        TimeSlot expired = await db.TimeSlots.SingleAsync(slot => slot.Id == session.Slots[0].Id);
        expired.StartsAtUtc = DateTime.UtcNow.AddMinutes(-30);
        expired.EndsAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Func<Task> bookExpired = () => studentApi.BookSlotAsync(data.Alice, expired.Id);
        (await bookExpired.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.slot_ended");
        StudentActiveBookingSummaryDto reservation = await studentApi.BookSlotAsync(data.Alice, session.Slots[1].Id);
        Func<Task> moveExpired = () => studentApi.MoveBookingAsync(data.Alice, reservation.BookingId, new MoveSlotBookingRequest(expired.Id));
        (await moveExpired.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.slot_ended");

        await pools.ArchivePoolAsync(data.AdminId, pool.Id, true);
        (await sessions.GetSessionAsync(data.AdminId, session.Id)).PoolArchived.Should().BeTrue();
        (await pools.GetPoolAsync(data.AdminId, pool.Id)).ArchivedAtUtc.Should().NotBeNull();
        Func<Task> cancel = () => studentApi.CancelBookingAsync(data.Alice, reservation.BookingId);
        Func<Task> call = () => sessions.CallNextAsync(data.AdminId, session.Id);
        Func<Task> remove = () => pools.DeletePoolAsync(data.AdminId, pool.Id);
        foreach (Func<Task> action in new[] { cancel, call, remove })
        {
            (await action.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.pool_archived");
        }
        await pools.ArchivePoolAsync(data.AdminId, pool.Id, false);
        Func<Task> extend = () => sessions.ExtendSessionAsync(data.AdminId, session.Id, new ExtendSlotSessionRequest(60));
        (await extend.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.session_too_long");
        db.ChangeTracker.Clear();
        await call();

        // Shift session start to 25 hours ago -> auto-ended (>24h), menu hidden, booking rejected!
        var entity = await db.SlotSessions.SingleAsync(s => s.Id == session.Id);
        entity.StartsAtUtc = DateTime.UtcNow.AddHours(-25);
        entity.EndsAtUtc = DateTime.UtcNow.AddHours(-24);
        await db.SaveChangesAsync();

        (await studentApi.GetVisibilityAsync(data.Alice)).HasVisiblePools.Should().BeFalse();
        var tryEnded = () => studentApi.BookSlotAsync(data.Alice, session.Slots[0].Id);
        (await tryEnded.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.session_ended");
        await sessions.UpdateBookingStatusAsync(data.AdminId, session.Id, reservation.BookingId,
            new UpdateSlotBookingStatusRequest(SlotBookingStatus.Finished));
        await pools.ArchivePoolAsync(data.AdminId, pool.Id, true);
    }

    [Fact]
    public async Task LiveQueue_CallNextFollowsSlotOrder_SendsPush_BlocksArchiveWhileChecking_AndCountsInReviewerStats()
    {
        var data = await SeedAsync();
        await using var db = _db.NewContext();
        var pools = PoolService(db);
        var sessions = SessionService(db);
        var studentApi = StudentService(db);

        var pool = await pools.CreatePoolAsync(data.AdminId, new SaveSlotPoolRequest(
            "Defense", null, data.SubjectId, true, null, null, null, null, SlotRepeatPolicy.NoRepeat, null, 0, null));
        await pools.AddMembersAsync(data.AdminId, pool.Id, new BulkAddSlotPoolMembersRequest(StudentIds: [data.Alice, data.Bob]));

        var start = DateTime.UtcNow.AddMinutes(30);
        var session = await sessions.CreateSessionAsync(data.AdminId, pool.Id,
            new CreateSlotSessionRequest("Main Day", "Room 101", start, start.AddHours(1), 30, 0, 1));

        // Bob (0 pts) books slot 1, Alice (50 pts) books slot 2 -> CallNext MUST pick Bob by slot order!
        await AcceptTaskAsync(data.AdminId, data.Alice, data.Task1Id);
        await AcceptTaskAsync(data.AdminId, data.Alice, data.Task2Id);
        await studentApi.BookSlotAsync(data.Alice, session.Slots[1].Id);
        await studentApi.BookSlotAsync(data.Bob, session.Slots[0].Id);

        var called = await sessions.CallNextAsync(data.AdminId, session.Id);
        called.StudentId.Should().Be(data.Bob);
        called.Status.Should().Be(SlotBookingStatus.Checking);

        // Verify NotificationType.SlotCalled (Web Push + bell) was triggered
        await _notifications.Received(1).NotifyAsync(
            Arg.Is<IEnumerable<Guid>>(ids => ids.SequenceEqual(new[] { data.Bob })),
            Arg.Is<NotificationRequest>(r => r.Type == NotificationType.SlotCalled && r.Link == $"slots/sessions/{session.Id}"),
            Arg.Any<CancellationToken>());

        // Archiving while Checking is blocked
        var archiveWhileChecking = () => sessions.ArchiveSessionAsync(data.AdminId, session.Id);
        (await archiveWhileChecking.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("slots.session_has_checking");

        // Finish Bob -> archiving succeeds & ReviewerStatisticsService credits admin!
        await sessions.UpdateBookingStatusAsync(data.AdminId, session.Id, called.Id, new UpdateSlotBookingStatusRequest(SlotBookingStatus.Finished));
        await sessions.ArchiveSessionAsync(data.AdminId, session.Id);

        var stats = await new ReviewerStatisticsService(db).GetAsync(data.SubjectId);
        stats.Single(s => s.AdminId == data.AdminId).StudentsFinished.Should().Be(1);
    }

    public void Dispose() => _db.Dispose();
}

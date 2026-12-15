using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Tasks;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Application.Slots;

public class StudentSlotService(
    IApplicationDbContext db,
    SlotSessionService sessionService,
    ISlotNotifier slotNotifier,
    ILogger<StudentSlotService> logger) : IStudentSlotService
{
    public async Task<StudentSlotsVisibilityDto> GetVisibilityAsync(Guid studentId, CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;

        var memberships = await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.StudentId == studentId && m.SlotPool.ArchivedAtUtc == null)
            .Select(m => new
            {
                m.SlotPoolId,
                Sessions = m.SlotPool.Sessions.Select(s => new { s.StartsAtUtc, s.ArchivedAtUtc }).ToList(),
            })
            .ToListAsync(ct);

        var activePoolIds = memberships
            .Where(m => m.Sessions.Any(s => !SlotVisibility.IsSessionEnded(s.StartsAtUtc, s.ArchivedAtUtc, utcNow)))
            .Select(m => m.SlotPoolId)
            .ToHashSet();

        var activeBookings = await db.SlotBookings.AsNoTracking()
            .Where(b => b.StudentId == studentId &&
                        (b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking))
            .Select(b => new
            {
                b.SlotPoolId,
                b.SlotPool.ArchivedAtUtc,
                SessionStartsAtUtc = b.TimeSlot.SlotSession.StartsAtUtc,
                SessionArchivedAtUtc = b.TimeSlot.SlotSession.ArchivedAtUtc,
            })
            .ToListAsync(ct);

        var liveBookings = activeBookings
            .Where(b => b.ArchivedAtUtc == null &&
                        !SlotVisibility.IsSessionEnded(b.SessionStartsAtUtc, b.SessionArchivedAtUtc, utcNow))
            .ToList();

        foreach (var lb in liveBookings)
            activePoolIds.Add(lb.SlotPoolId);

        return new StudentSlotsVisibilityDto(activePoolIds.Count > 0, activePoolIds.Count, liveBookings.Count);
    }

    public async Task<List<StudentSlotPoolDto>> GetMyPoolsAsync(Guid studentId, CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;

        var memberships = await db.SlotPoolMembers.AsNoTracking()
            .Include(m => m.SlotPool).ThenInclude(p => p.Subject)
            .Include(m => m.SlotPool).ThenInclude(p => p.RequiredTasks).ThenInclude(rt => rt.Task)
            .Where(m => m.StudentId == studentId && m.SlotPool.ArchivedAtUtc == null)
            .ToListAsync(ct);

        if (memberships.Count == 0)
            return [];

        var poolIds = memberships.Select(m => m.SlotPoolId).Distinct().ToList();

        var sessionsRaw = await db.SlotSessions.AsNoTracking()
            .Where(s => poolIds.Contains(s.SlotPoolId))
            .OrderBy(s => s.StartsAtUtc)
            .Select(s => new
            {
                s.Id,
                s.SlotPoolId,
                s.Name,
                s.Location,
                s.StartsAtUtc,
                s.EndsAtUtc,
                s.SlotDurationMinutes,
                s.BreakMinutes,
                s.DefaultCapacity,
                s.ArchivedAtUtc,
                TotalSlots = s.Slots.Count,
                TotalCapacity = s.Slots.Where(t => !t.IsBlocked).Sum(t => t.Capacity),
                ActiveBookingsCount = s.Slots.SelectMany(t => t.Bookings)
                    .Count(b => b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking),
                CheckingCount = s.Slots.SelectMany(t => t.Bookings)
                    .Count(b => b.Status == SlotBookingStatus.Checking),
                FinishedCount = s.Slots.SelectMany(t => t.Bookings)
                    .Count(b => b.Status == SlotBookingStatus.Finished),
            })
            .ToListAsync(ct);

        var sessionsByPool = sessionsRaw
            .Select(s => new SlotSessionSummaryDto(
                s.Id,
                s.SlotPoolId,
                s.Name,
                s.Location,
                s.StartsAtUtc,
                s.EndsAtUtc,
                SlotVisibility.AutoEndsAtUtc(s.StartsAtUtc),
                s.SlotDurationMinutes,
                s.BreakMinutes,
                s.DefaultCapacity,
                s.ArchivedAtUtc,
                SlotVisibility.IsSessionEnded(s.StartsAtUtc, s.ArchivedAtUtc, utcNow),
                s.TotalSlots,
                s.TotalCapacity,
                s.ActiveBookingsCount,
                s.CheckingCount,
                s.FinishedCount))
            .ToLookup(s => s.SlotPoolId);

        // Оставляем только пулы, в которых есть хотя бы одна незавершённая сессия.
        var activeMemberships = memberships
            .Where(m => sessionsByPool[m.SlotPoolId].Any(s => !s.IsEnded))
            .ToList();

        if (activeMemberships.Count == 0)
            return [];

        var activePoolIds = activeMemberships.Select(m => m.SlotPoolId).ToList();

        var bookings = await db.SlotBookings.AsNoTracking()
            .Where(b => b.StudentId == studentId && activePoolIds.Contains(b.SlotPoolId))
            .Select(b => new SlotEligibilityEvaluator.BookingSnapshot(
                b.Id,
                b.SlotPoolId,
                b.TimeSlotId,
                b.TimeSlot.SlotSessionId,
                b.TimeSlot.SlotSession.Name,
                b.TimeSlot.SlotSession.Location,
                b.TimeSlot.SlotSession.StartsAtUtc,
                b.TimeSlot.SlotSession.ArchivedAtUtc,
                b.TimeSlot.StartsAtUtc,
                b.TimeSlot.EndsAtUtc,
                b.StudentId,
                b.Status,
                b.Status == SlotBookingStatus.Checking && b.CurrentAdmin != null ? b.CurrentAdmin.FullName : null))
            .ToListAsync(ct);

        var bookingsByPool = bookings.ToLookup(b => b.SlotPoolId);

        var subjectIds = activeMemberships.Select(m => m.SlotPool.SubjectId).Distinct().ToList();
        Dictionary<(int SubjectId, Guid StudentId), SlotEligibilityEvaluator.StudentSubjectProgress> progressBySubject =
            await SlotEligibilityEvaluator.LoadProgressBySubjectAsync(db, subjectIds, [studentId], ct);

        return activeMemberships
            .Select(m =>
            {
                var pool = m.SlotPool;
                var requiredTasks = TaskOrder.Apply(pool.RequiredTasks.Select(rt => rt.Task))
                    .Select(t => new SlotRequiredTaskDto(t.Id, t.Name, t.MaxPoints))
                    .ToList();
                SlotEligibilityEvaluator.StudentSubjectProgress progress = progressBySubject.GetValueOrDefault((pool.SubjectId, studentId))
                    ?? new SlotEligibilityEvaluator.StudentSubjectProgress(0, []);
                var (eligibility, activeBooking, completed, skipped) = SlotEligibilityEvaluator.Evaluate(
                    pool,
                    requiredTasks,
                    m,
                    progress,
                    bookingsByPool[pool.Id].ToList(),
                    utcNow);

                var poolSessions = sessionsByPool[pool.Id].ToList();
                return new StudentSlotPoolDto(
                    pool.Id,
                    pool.Name,
                    pool.Description,
                    pool.SubjectId,
                    pool.Subject.Name,
                    pool.RepeatPolicy,
                    pool.MaxAttempts,
                    pool.ChangeFreezeMinutes,
                    eligibility,
                    activeBooking,
                    completed,
                    skipped,
                    poolSessions);
            })
            .OrderBy(p => p.Sessions.Where(s => !s.IsEnded).Min(s => s.StartsAtUtc))
            .ToList();
    }

    public async Task EnsureSessionVisibleToStudentAsync(Guid studentId, int sessionId, CancellationToken ct = default)
    {
        var sessionInfo = await db.SlotSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.SlotPoolId, s.SlotPool.ArchivedAtUtc })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

        var isMember = await db.SlotPoolMembers.AsNoTracking()
            .AnyAsync(m => m.SlotPoolId == sessionInfo.SlotPoolId && m.StudentId == studentId, ct);
        if (!isMember)
            throw new ForbiddenException("You are not admitted to this slot pool.", "slots.not_in_pool");
    }

    public async Task<SlotSessionDetailsDto> GetSessionAsync(Guid studentId, int sessionId, CancellationToken ct = default)
    {
        await EnsureSessionVisibleToStudentAsync(studentId, sessionId, ct);
        return await sessionService.BuildSessionDetailsAsync(sessionId, adminId: null, ct);
    }

    public async Task<StudentActiveBookingSummaryDto> BookSlotAsync(Guid studentId, int timeSlotId, CancellationToken ct = default)
    {
        StudentActiveBookingSummaryDto? result = null;
        int sessionId = 0;
        int poolId = 0;

        await db.ExecuteSerializableAsync(async innerCt =>
        {
            var utcNow = DateTime.UtcNow;

            var slot = await db.TimeSlots
                .Include(t => t.SlotSession).ThenInclude(s => s.SlotPool).ThenInclude(p => p.RequiredTasks).ThenInclude(rt => rt.Task)
                .Include(t => t.Bookings)
                .FirstOrDefaultAsync(t => t.Id == timeSlotId, innerCt)
                ?? throw new NotFoundException($"Time slot {timeSlotId} not found.", "slots.slot_not_found");

            var session = slot.SlotSession;
            var pool = session.SlotPool;
            sessionId = session.Id;
            poolId = pool.Id;

            if (pool.ArchivedAtUtc is not null)
                throw new ConflictException("This slot pool is archived.", "slots.pool_archived");

            if (SlotVisibility.IsSessionEnded(session.StartsAtUtc, session.ArchivedAtUtc, utcNow))
                throw new ConflictException("This session has already ended.", "slots.session_ended");

            SlotVisibility.EnsureNotExpired(slot.EndsAtUtc, utcNow);
            if (slot.IsBlocked)
                throw new ConflictException("This slot is blocked.", "slots.slot_blocked");

            var activeInSlot = slot.Bookings.Count(b => b.Status is SlotBookingStatus.Booked or SlotBookingStatus.Checking);
            if (activeInSlot >= slot.Capacity)
                throw new ConflictException("This slot is already full.", "slots.slot_full");

            var member = await db.SlotPoolMembers.AsNoTracking()
                .FirstOrDefaultAsync(m => m.SlotPoolId == pool.Id && m.StudentId == studentId, innerCt)
                ?? throw new ForbiddenException("You are not admitted to this slot pool.", "slots.not_in_pool");

            var bookings = await LoadStudentPoolBookingsAsync(pool.Id, studentId, innerCt);
            var progressMap = await SlotEligibilityEvaluator.LoadProgressAsync(db, pool.SubjectId, [studentId], innerCt);
            var progress = progressMap.GetValueOrDefault(studentId)
                ?? new SlotEligibilityEvaluator.StudentSubjectProgress(0, []);
            var requiredTasks = TaskOrder.Apply(pool.RequiredTasks.Select(rt => rt.Task))
                .Select(t => new SlotRequiredTaskDto(t.Id, t.Name, t.MaxPoints))
                .ToList();

            var (eligibility, activeBooking, _, _) = SlotEligibilityEvaluator.Evaluate(
                pool, requiredTasks, member, progress, bookings, utcNow);

            if (activeBooking is not null)
                throw new ConflictException("You already have an active booking in this pool. Move it instead.", "slots.already_booked");

            if (!eligibility.CanBook)
                throw new ConflictException(
                    "Registration conditions are not met.",
                    eligibility.BlockingReasonCode ?? "slots.not_eligible");

            var booking = new SlotBooking
            {
                SlotPoolId = pool.Id,
                TimeSlotId = slot.Id,
                StudentId = studentId,
                Status = SlotBookingStatus.Booked,
                BookedAtUtc = utcNow,
            };

            db.SlotBookings.Add(booking);
            await db.SaveChangesAsync(innerCt);

            DateTime? freezeAt = pool.ChangeFreezeMinutes > 0
                ? slot.StartsAtUtc.AddMinutes(-pool.ChangeFreezeMinutes)
                : null;
            var canModify = !freezeAt.HasValue || utcNow < freezeAt.Value;

            result = new StudentActiveBookingSummaryDto(
                booking.Id,
                session.Id,
                session.Name,
                session.Location,
                slot.Id,
                slot.StartsAtUtc,
                slot.EndsAtUtc,
                booking.Status,
                null,
                canModify,
                freezeAt);
        }, ct);

        await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
        return result!;
    }

    public async Task<StudentActiveBookingSummaryDto> MoveBookingAsync(
        Guid studentId,
        int bookingId,
        MoveSlotBookingRequest request,
        CancellationToken ct = default)
    {
        StudentActiveBookingSummaryDto? result = null;
        int oldSessionId = 0;
        int newSessionId = 0;
        int poolId = 0;

        await db.ExecuteSerializableAsync(async innerCt =>
        {
            var utcNow = DateTime.UtcNow;

            var booking = await db.SlotBookings
                .Include(b => b.SlotPool)
                .Include(b => b.TimeSlot).ThenInclude(t => t.SlotSession)
                .FirstOrDefaultAsync(b => b.Id == bookingId && b.StudentId == studentId, innerCt)
                ?? throw new NotFoundException("Booking not found.", "slots.booking_not_found");

            var pool = booking.SlotPool;
            poolId = pool.Id;
            oldSessionId = booking.TimeSlot.SlotSessionId;

            if (pool.ArchivedAtUtc is not null)
                throw new ConflictException("This slot pool is archived.", "slots.pool_archived");

            if (booking.Status != SlotBookingStatus.Booked)
                throw new ConflictException("Only a waiting booking can be moved.", "slots.booking_not_movable");

            if (SlotVisibility.IsSessionEnded(booking.TimeSlot.SlotSession.StartsAtUtc, booking.TimeSlot.SlotSession.ArchivedAtUtc, utcNow))
                throw new ConflictException("This session has already ended.", "slots.session_ended");

            var windowOpen = pool.IsRegistrationOpen
                             && (!pool.RegistrationOpensAtUtc.HasValue || utcNow >= pool.RegistrationOpensAtUtc.Value)
                             && (!pool.RegistrationClosesAtUtc.HasValue || utcNow <= pool.RegistrationClosesAtUtc.Value);
            if (!windowOpen)
                throw new ConflictException("Registration is currently closed.", "slots.registration_closed");

            if (pool.ChangeFreezeMinutes > 0 && utcNow >= booking.TimeSlot.StartsAtUtc.AddMinutes(-pool.ChangeFreezeMinutes))
                throw new ConflictException("Too late to change this slot.", "slots.change_frozen");

            if (booking.TimeSlotId == request.TargetTimeSlotId)
                throw new ConflictException("You are already booked in this slot.", "slots.same_slot");

            var targetSlot = await db.TimeSlots
                .Include(t => t.SlotSession)
                .Include(t => t.Bookings)
                .FirstOrDefaultAsync(t => t.Id == request.TargetTimeSlotId, innerCt)
                ?? throw new NotFoundException($"Target slot {request.TargetTimeSlotId} not found.", "slots.slot_not_found");

            if (targetSlot.SlotSession.SlotPoolId != pool.Id)
                throw new ConflictException("Target slot belongs to a different pool.", "slots.different_pool");

            if (SlotVisibility.IsSessionEnded(targetSlot.SlotSession.StartsAtUtc, targetSlot.SlotSession.ArchivedAtUtc, utcNow))
                throw new ConflictException("Target session has already ended.", "slots.session_ended");

            SlotVisibility.EnsureNotExpired(targetSlot.EndsAtUtc, utcNow);
            if (targetSlot.IsBlocked)
                throw new ConflictException("Target slot is blocked.", "slots.slot_blocked");

            var activeInTarget = targetSlot.Bookings.Count(b => b.Status is SlotBookingStatus.Booked or SlotBookingStatus.Checking);
            if (activeInTarget >= targetSlot.Capacity)
                throw new ConflictException("Target slot is already full.", "slots.slot_full");

            newSessionId = targetSlot.SlotSessionId;
            booking.TimeSlotId = targetSlot.Id;
            booking.BookedAtUtc = utcNow;

            await db.SaveChangesAsync(innerCt);

            DateTime? freezeAt = pool.ChangeFreezeMinutes > 0
                ? targetSlot.StartsAtUtc.AddMinutes(-pool.ChangeFreezeMinutes)
                : null;
            var canModify = !freezeAt.HasValue || utcNow < freezeAt.Value;

            result = new StudentActiveBookingSummaryDto(
                booking.Id,
                targetSlot.SlotSession.Id,
                targetSlot.SlotSession.Name,
                targetSlot.SlotSession.Location,
                targetSlot.Id,
                targetSlot.StartsAtUtc,
                targetSlot.EndsAtUtc,
                booking.Status,
                null,
                canModify,
                freezeAt);
        }, ct);

        await SafeNotifySessionChangedAsync(oldSessionId, ct);
        if (newSessionId != oldSessionId)
            await SafeNotifySessionChangedAsync(newSessionId, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
        return result!;
    }

    public async Task CancelBookingAsync(Guid studentId, int bookingId, CancellationToken ct = default)
    {
        int sessionId = 0;
        int poolId = 0;

        await db.ExecuteSerializableAsync(async innerCt =>
        {
            var utcNow = DateTime.UtcNow;

            var booking = await db.SlotBookings
                .Include(b => b.SlotPool)
                .Include(b => b.TimeSlot).ThenInclude(t => t.SlotSession)
                .FirstOrDefaultAsync(b => b.Id == bookingId && b.StudentId == studentId, innerCt)
                ?? throw new NotFoundException("Booking not found.", "slots.booking_not_found");

            poolId = booking.SlotPoolId;
            sessionId = booking.TimeSlot.SlotSessionId;
            if (booking.SlotPool.ArchivedAtUtc.HasValue)
            {
                throw new ConflictException("This pool is archived.", "slots.pool_archived");
            }

            if (booking.Status != SlotBookingStatus.Booked)
                throw new ConflictException("Only a waiting booking can be cancelled.", "slots.booking_not_movable");

            if (SlotVisibility.IsSessionEnded(booking.TimeSlot.SlotSession.StartsAtUtc, booking.TimeSlot.SlotSession.ArchivedAtUtc, utcNow))
                throw new ConflictException("This session has already ended.", "slots.session_ended");

            if (booking.SlotPool.ChangeFreezeMinutes > 0
                && utcNow >= booking.TimeSlot.StartsAtUtc.AddMinutes(-booking.SlotPool.ChangeFreezeMinutes))
                throw new ConflictException("Too late to cancel this booking.", "slots.change_frozen");

            booking.Status = SlotBookingStatus.Cancelled;
            await db.SaveChangesAsync(innerCt);
        }, ct);

        await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
    }

    private Task<List<SlotEligibilityEvaluator.BookingSnapshot>> LoadStudentPoolBookingsAsync(
        int poolId,
        Guid studentId,
        CancellationToken ct) =>
        db.SlotBookings.AsNoTracking()
            .Where(b => b.SlotPoolId == poolId && b.StudentId == studentId)
            .Select(b => new SlotEligibilityEvaluator.BookingSnapshot(
                b.Id,
                b.SlotPoolId,
                b.TimeSlotId,
                b.TimeSlot.SlotSessionId,
                b.TimeSlot.SlotSession.Name,
                b.TimeSlot.SlotSession.Location,
                b.TimeSlot.SlotSession.StartsAtUtc,
                b.TimeSlot.SlotSession.ArchivedAtUtc,
                b.TimeSlot.StartsAtUtc,
                b.TimeSlot.EndsAtUtc,
                b.StudentId,
                b.Status,
                b.Status == SlotBookingStatus.Checking && b.CurrentAdmin != null ? b.CurrentAdmin.FullName : null))
            .ToListAsync(ct);

    private async Task SafeNotifyPoolChangedAsync(int poolId, CancellationToken ct)
    {
        try { await slotNotifier.PoolChangedAsync(poolId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { logger.LogWarning(ex, "Failed to broadcast PoolChanged for pool {PoolId}.", poolId); }
    }

    private async Task SafeNotifySessionChangedAsync(int sessionId, CancellationToken ct)
    {
        try { await slotNotifier.SessionChangedAsync(sessionId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { logger.LogWarning(ex, "Failed to broadcast SessionChanged for session {SessionId}.", sessionId); }
    }
}

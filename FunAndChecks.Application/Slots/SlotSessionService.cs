using FluentValidation;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Notifications;
using FunAndChecks.Application.Profiles;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Application.Slots;

public class SlotSessionService(
    IApplicationDbContext db,
    IAdminAccessService accessService,
    IValidator<CreateSlotSessionRequest> createValidator,
    IValidator<UpdateSlotSessionRequest> updateValidator,
    IValidator<ExtendSlotSessionRequest> extendValidator,
    IValidator<UpdateTimeSlotRequest> slotValidator,
    ISlotNotifier slotNotifier,
    IUserNotifier userNotifier,
    INotificationService notifications,
    ILogger<SlotSessionService> logger,
    IProfileService? profiles = null) : ISlotSessionService
{
    private sealed record SessionAccess(int SubjectId, DateTime? ArchivedAtUtc);

    private const int MaxSlotsPerSession = 200;

    private static void EnsureDuration(DateTime start, DateTime end)
    {
        if (end - start > SlotVisibility.AutoEndAfter)
        {
            throw new ConflictException("Session exceeds its automatic end.", "slots.session_too_long");
        }
    }

    public Task EnsureSessionAllowedAsync(Guid adminId, int sessionId, CancellationToken ct = default) =>
        CheckSessionAsync(adminId, sessionId, false, ct);

    private async Task CheckSessionAsync(Guid adminId, int sessionId, bool writing, CancellationToken ct)
    {
        SessionAccess access = await db.SlotSessions
            .Where(s => s.Id == sessionId)
            .Select(s => new SessionAccess(s.SlotPool.SubjectId, s.SlotPool.ArchivedAtUtc))
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, access.SubjectId, ct);
        if (writing && access.ArchivedAtUtc.HasValue)
        {
            throw new ConflictException("This pool is archived.", "slots.pool_archived");
        }
    }

    public async Task<SlotSessionDetailsDto> CreateSessionAsync(
        Guid adminId,
        int poolId,
        CreateSlotSessionRequest request,
        CancellationToken ct = default)
    {
        await createValidator.ValidateAndThrowAsync(request, ct);

        var pool = await db.SlotPools.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == poolId, ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, ct);

        if (pool.ArchivedAtUtc is not null)
            throw new ConflictException("Cannot add sessions to an archived pool.", "slots.pool_archived");

        var startsAt = NormalizeUtc(request.StartsAtUtc);
        var endsAt = NormalizeUtc(request.EndsAtUtc);

        EnsureDuration(startsAt, endsAt);
        var slots = GenerateSlots(startsAt, endsAt, request.SlotDurationMinutes, request.BreakMinutes, request.DefaultCapacity);
        if (slots.Count == 0)
            throw new ConflictException("Session interval is too short for the chosen slot duration.", "slots.no_slots_generated");
        if (slots.Count > MaxSlotsPerSession)
            throw new ConflictException($"A session cannot contain more than {MaxSlotsPerSession} slots.", "slots.too_many_slots");

        var session = new SlotSession
        {
            SlotPoolId = poolId,
            Name = request.Name.Trim(),
            Location = string.IsNullOrWhiteSpace(request.Location) ? null : request.Location.Trim(),
            StartsAtUtc = startsAt,
            EndsAtUtc = endsAt,
            SlotDurationMinutes = request.SlotDurationMinutes,
            BreakMinutes = request.BreakMinutes,
            DefaultCapacity = request.DefaultCapacity,
            Slots = slots,
        };

        db.SlotSessions.Add(session);
        await db.SaveChangesAsync(ct);

        await SafeNotifyPoolChangedAsync(poolId, ct);
        var memberIds = await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.SlotPoolId == poolId)
            .Select(m => m.StudentId)
            .ToListAsync(ct);
        await SafeNotifyVisibilityChangedAsync(memberIds, ct);

        return await BuildSessionDetailsAsync(session.Id, adminId, ct);
    }

    public async Task<SlotSessionDetailsDto> GetSessionAsync(Guid adminId, int sessionId, CancellationToken ct = default)
    {
        await EnsureSessionAllowedAsync(adminId, sessionId, ct);
        return await BuildSessionDetailsAsync(sessionId, adminId, ct);
    }

    public async Task<SlotSessionDetailsDto> UpdateSessionAsync(
        Guid adminId,
        int sessionId,
        UpdateSlotSessionRequest request,
        CancellationToken ct = default)
    {
        await updateValidator.ValidateAndThrowAsync(request, ct);
        await CheckSessionAsync(adminId, sessionId, true, ct);

        var session = await db.SlotSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

        if (SlotVisibility.IsSessionEnded(session.StartsAtUtc, session.ArchivedAtUtc))
            throw new ConflictException("Cannot modify an ended session.", "slots.session_ended");

        session.Name = request.Name.Trim();
        session.Location = string.IsNullOrWhiteSpace(request.Location) ? null : request.Location.Trim();
        await db.SaveChangesAsync(ct);

        await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyPoolChangedAsync(session.SlotPoolId, ct);
        return await BuildSessionDetailsAsync(sessionId, adminId, ct);
    }

    public async Task<SlotSessionDetailsDto> ExtendSessionAsync(
        Guid adminId,
        int sessionId,
        ExtendSlotSessionRequest request,
        CancellationToken ct = default)
    {
        await extendValidator.ValidateAndThrowAsync(request, ct);

        int poolId = 0;
        await db.ExecuteSerializableAsync(async innerCt =>
        {
            await CheckSessionAsync(adminId, sessionId, true, innerCt);
            SlotSession session = await db.SlotSessions
                .Include(s => s.Slots)
                .FirstOrDefaultAsync(s => s.Id == sessionId, innerCt)
                ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

            if (SlotVisibility.IsSessionEnded(session.StartsAtUtc, session.ArchivedAtUtc))
            {
                throw new ConflictException("Cannot extend an ended session.", "slots.session_ended");
            }

            if (session.Slots.Count + request.AdditionalSlotsCount > MaxSlotsPerSession)
            {
                throw new ConflictException($"A session cannot contain more than {MaxSlotsPerSession} slots.", "slots.too_many_slots");
            }

            int duration = request.SlotDurationMinutes ?? session.SlotDurationMinutes;
            int breakMinutes = request.BreakMinutes ?? session.BreakMinutes;
            int capacity = request.Capacity ?? session.DefaultCapacity;

            DateTime lastEnd = session.Slots.Count > 0
                ? session.Slots.Max(t => t.EndsAtUtc)
                : session.StartsAtUtc;

            DateTime cursor = session.Slots.Count > 0 ? lastEnd.AddMinutes(breakMinutes) : lastEnd;
            for (int i = 0; i < request.AdditionalSlotsCount; i++)
            {
                DateTime slotEnd = cursor.AddMinutes(duration);
                EnsureDuration(session.StartsAtUtc, slotEnd);
                session.Slots.Add(new TimeSlot
                {
                    SlotSessionId = session.Id,
                    StartsAtUtc = cursor,
                    EndsAtUtc = slotEnd,
                    Capacity = capacity,
                });
                cursor = slotEnd.AddMinutes(breakMinutes);
                session.EndsAtUtc = slotEnd;
            }

            poolId = session.SlotPoolId;
            await db.SaveChangesAsync(innerCt);
        }, ct);

        await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
        return await BuildSessionDetailsAsync(sessionId, adminId, ct);
    }

    public async Task UpdateTimeSlotAsync(
        Guid adminId,
        int sessionId,
        int slotId,
        UpdateTimeSlotRequest request,
        CancellationToken ct = default)
    {
        await slotValidator.ValidateAndThrowAsync(request, ct);

        int poolId = 0;
        await db.ExecuteSerializableAsync(async innerCt =>
        {
            await CheckSessionAsync(adminId, sessionId, true, innerCt);
            var slot = await db.TimeSlots
                .Include(t => t.SlotSession)
                .Include(t => t.Bookings)
                .FirstOrDefaultAsync(t => t.Id == slotId && t.SlotSessionId == sessionId, innerCt)
                ?? throw new NotFoundException($"Time slot {slotId} not found.", "slots.slot_not_found");

            if (SlotVisibility.IsSessionEnded(slot.SlotSession.StartsAtUtc, slot.SlotSession.ArchivedAtUtc))
            {
                throw new ConflictException("Cannot edit slots of an ended session.", "slots.session_ended");
            }

            var activeCount = slot.Bookings.Count(b => b.Status is SlotBookingStatus.Booked or SlotBookingStatus.Checking);
            if (request.Capacity < activeCount)
            {
                throw new ConflictException("Slot capacity cannot be lower than the current number of active bookings.", "slots.capacity_below_bookings");
            }

            if (request.IsBlocked && activeCount > 0)
            {
                throw new ConflictException("Cannot block a slot that already has active bookings.", "slots.slot_has_bookings");
            }

            slot.Capacity = request.Capacity;
            slot.IsBlocked = request.IsBlocked;
            slot.Label = string.IsNullOrWhiteSpace(request.Label) ? null : request.Label.Trim();
            poolId = slot.SlotSession.SlotPoolId;

            await db.SaveChangesAsync(innerCt);
        }, ct);

        await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
    }

    public async Task ArchiveSessionAsync(Guid adminId, int sessionId, CancellationToken ct = default)
    {
        int poolId = 0;
        await db.ExecuteSerializableAsync(async innerCt =>
        {
            await CheckSessionAsync(adminId, sessionId, true, innerCt);
            SlotSession session = await db.SlotSessions.FirstOrDefaultAsync(s => s.Id == sessionId, innerCt)
                ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

            if (session.ArchivedAtUtc is not null)
                return;

            var hasChecking = await db.SlotBookings.AnyAsync(
                b => b.TimeSlot.SlotSessionId == sessionId && b.Status == SlotBookingStatus.Checking, innerCt);
            if (hasChecking)
            {
                throw new ConflictException("Finish active reviews before archiving the session.", "slots.session_has_checking");
            }

            session.ArchivedAtUtc = DateTime.UtcNow;
            poolId = session.SlotPoolId;
            await db.SaveChangesAsync(innerCt);
        }, ct);

        if (poolId > 0)
        {
            await SafeNotifySessionChangedAsync(sessionId, ct);
            await SafeNotifyPoolChangedAsync(poolId, ct);
            var memberIds = await db.SlotPoolMembers.AsNoTracking()
                .Where(m => m.SlotPoolId == poolId)
                .Select(m => m.StudentId)
                .ToListAsync(ct);
            await SafeNotifyVisibilityChangedAsync(memberIds, ct);
        }
    }

    public async Task DeleteSessionAsync(Guid adminId, int sessionId, CancellationToken ct = default)
    {
        int poolId = 0;
        await db.ExecuteSerializableAsync(async innerCt =>
        {
            await CheckSessionAsync(adminId, sessionId, true, innerCt);
            SlotSession session = await db.SlotSessions.FirstOrDefaultAsync(s => s.Id == sessionId, innerCt)
                ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

            bool hasActiveOrFinished = await db.SlotBookings.AnyAsync(
                b => b.TimeSlot.SlotSessionId == sessionId && b.Status != SlotBookingStatus.Cancelled, innerCt);
            if (hasActiveOrFinished)
            {
                throw new ConflictException("Cannot delete a session that has bookings; archive it instead.", "slots.session_has_bookings");
            }

            poolId = session.SlotPoolId;
            db.SlotSessions.Remove(session);
            await db.SaveChangesAsync(innerCt);
        }, ct);

        await SafeNotifyPoolChangedAsync(poolId, ct);
        var memberIds = await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.SlotPoolId == poolId)
            .Select(m => m.StudentId)
            .ToListAsync(ct);
        await SafeNotifyVisibilityChangedAsync(memberIds, ct);
    }

    public async Task<SlotBookingDto> UpdateBookingStatusAsync(
        Guid adminId,
        int sessionId,
        int bookingId,
        UpdateSlotBookingStatusRequest request,
        CancellationToken ct = default)
    {

        if (request.Status == SlotBookingStatus.Cancelled)
            throw new ConflictException("Use removal/cancellation instead of setting Cancelled directly.", "slots.invalid_status");

        Guid calledStudentId = Guid.Empty;
        string? pushSubject = null;
        string? adminName = null;
        int poolId = 0;

        await db.ExecuteSerializableAsync(async innerCt =>
        {
            await CheckSessionAsync(adminId, sessionId, true, innerCt);
            SlotBooking booking = await db.SlotBookings
                .Include(b => b.TimeSlot).ThenInclude(t => t.SlotSession)
                .FirstOrDefaultAsync(b => b.Id == bookingId && b.TimeSlot.SlotSessionId == sessionId, innerCt)
                ?? throw new NotFoundException($"Booking {bookingId} not found.", "slots.booking_not_found");

            bool closingReview = booking.Status == SlotBookingStatus.Checking &&
                request.Status is SlotBookingStatus.Finished or SlotBookingStatus.Skipped;
            if (!closingReview && SlotVisibility.IsSessionEnded(booking.TimeSlot.SlotSession.StartsAtUtc, booking.TimeSlot.SlotSession.ArchivedAtUtc))
            {
                throw new ConflictException("Cannot modify bookings in an ended session.", "slots.session_ended");
            }

            await accessService.EnsureStudentAllowedAsync(adminId, booking.StudentId, innerCt);

            if (booking.Status == SlotBookingStatus.Cancelled)
                throw new ConflictException("Cannot update a cancelled booking.", "slots.booking_cancelled");

            poolId = booking.SlotPoolId;
            var utcNow = DateTime.UtcNow;

            if (booking.Status is SlotBookingStatus.Finished or SlotBookingStatus.Skipped &&
                request.Status is SlotBookingStatus.Booked or SlotBookingStatus.Checking)
            {
                if (booking.TimeSlot.IsBlocked)
                {
                    throw new ConflictException("This slot is blocked.", "slots.slot_blocked");
                }
                int occupied = await db.SlotBookings.CountAsync(b => b.TimeSlotId == booking.TimeSlotId &&
                    (b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking), innerCt);
                if (occupied >= booking.TimeSlot.Capacity)
                {
                    throw new ConflictException("This slot is full.", "slots.slot_full");
                }
                await EnsureNoOtherActiveBookingInPoolAsync(booking.SlotPoolId, booking.StudentId, booking.Id, utcNow, innerCt);
            }

            if (request.Status == SlotBookingStatus.Checking)
            {
                booking.Status = SlotBookingStatus.Checking;
                booking.CurrentAdminId = adminId;
                booking.CalledAtUtc = utcNow;
                booking.FinishedAtUtc = null;
                booking.FinishedByAdminId = null;

                calledStudentId = booking.StudentId;
                var loc = string.IsNullOrWhiteSpace(booking.TimeSlot.SlotSession.Location)
                    ? string.Empty
                    : $" ({booking.TimeSlot.SlotSession.Location})";
                pushSubject = $"{booking.TimeSlot.SlotSession.Name}{loc}";
                adminName = await db.Admins.AsNoTracking()
                    .Where(a => a.Id == adminId)
                    .Select(a => a.LastName + " " + a.FirstName)
                    .FirstOrDefaultAsync(innerCt);
            }
            else if (request.Status == SlotBookingStatus.Finished)
            {
                booking.FinishedByAdminId = booking.CurrentAdminId ?? adminId;
                booking.Status = SlotBookingStatus.Finished;
                booking.CurrentAdminId = null;
                booking.FinishedAtUtc = utcNow;
            }
            else if (request.Status == SlotBookingStatus.Skipped)
            {
                booking.Status = SlotBookingStatus.Skipped;
                booking.CurrentAdminId = null;
                booking.FinishedByAdminId = null;
                booking.FinishedAtUtc = utcNow;
            }
            else if (request.Status == SlotBookingStatus.Booked)
            {
                booking.Status = SlotBookingStatus.Booked;
                booking.CurrentAdminId = null;
                booking.FinishedAtUtc = null;
                booking.FinishedByAdminId = null;
            }

            await db.SaveChangesAsync(innerCt);
        }, ct);

        if (calledStudentId != Guid.Empty && pushSubject is not null)
        {
            await notifications.NotifyAsync(
                [calledStudentId],
                new NotificationRequest(
                    NotificationType.SlotCalled,
                    pushSubject,
                    adminName,
                    $"slots/sessions/{sessionId}"),
                ct);
        }

        await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);

        return await LoadSingleBookingDtoAsync(bookingId, adminId, ct);
    }

    public async Task<SlotBookingDto> CallNextAsync(
        Guid adminId,
        int sessionId,
        CallNextSlotRequest? request = null,
        CancellationToken ct = default)
    {

        var access = await accessService.GetAccessAsync(adminId, ct);
        HashSet<int> restrictedGroups = access.RestrictedGroupIds.Concat(access.HiddenGroupIds).ToHashSet();
        var groupFilter = request?.Groups?
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim())
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);

        int chosenBookingId = 0;
        Guid calledStudentId = Guid.Empty;
        string? pushSubject = null;
        string? adminName = null;
        int poolId = 0;

        await db.ExecuteSerializableAsync(async innerCt =>
        {
            await CheckSessionAsync(adminId, sessionId, true, innerCt);
            var session = await db.SlotSessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == sessionId, innerCt)
                ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

            if (SlotVisibility.IsSessionEnded(session.StartsAtUtc, session.ArchivedAtUtc))
                throw new ConflictException("Cannot call students in an ended session.", "slots.session_ended");

            IQueryable<SlotBooking> candidates = db.SlotBookings
                .Where(b => b.TimeSlot.SlotSessionId == sessionId && b.Status == SlotBookingStatus.Booked &&
                    (!b.Student.GroupId.HasValue || !restrictedGroups.Contains(b.Student.GroupId.Value)));
            if (groupFilter is { Count: > 0 })
            {
                List<string> names = groupFilter.Select(name => name.ToLowerInvariant()).ToList();
                candidates = candidates.Where(b => b.Student.Group != null && names.Contains(b.Student.Group.Name.ToLower()));
            }
            SlotBooking? next = await candidates.OrderBy(b => b.TimeSlot.StartsAtUtc)
                .ThenBy(b => b.BookedAtUtc).ThenBy(b => b.Id).FirstOrDefaultAsync(innerCt);

            if (next is null)
                throw new ConflictException("No waiting students to call.", "slots.no_waiting_students");

            var utcNow = DateTime.UtcNow;
            next.Status = SlotBookingStatus.Checking;
            next.CurrentAdminId = adminId;
            next.CalledAtUtc = utcNow;
            next.FinishedAtUtc = null;
            next.FinishedByAdminId = null;

            chosenBookingId = next.Id;
            calledStudentId = next.StudentId;
            poolId = session.SlotPoolId;

            var loc = string.IsNullOrWhiteSpace(session.Location) ? string.Empty : $" ({session.Location})";
            pushSubject = $"{session.Name}{loc}";
            adminName = await db.Admins.AsNoTracking()
                .Where(a => a.Id == adminId)
                .Select(a => a.LastName + " " + a.FirstName)
                .FirstOrDefaultAsync(innerCt);

            await db.SaveChangesAsync(innerCt);
        }, ct);

        if (calledStudentId != Guid.Empty && pushSubject is not null)
        {
            await notifications.NotifyAsync(
                [calledStudentId],
                new NotificationRequest(
                    NotificationType.SlotCalled,
                    pushSubject,
                    adminName,
                    $"slots/sessions/{sessionId}"),
                ct);
        }

        await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);

        return await LoadSingleBookingDtoAsync(chosenBookingId, adminId, ct);
    }

    public async Task<SlotBookingDto> ManualBookAsync(
        Guid adminId,
        int sessionId,
        ManualBookSlotRequest request,
        CancellationToken ct = default)
    {
        await accessService.EnsureStudentAllowedAsync(adminId, request.StudentId, ct);

        int createdBookingId = 0;
        int poolId = 0;
        var affectedSessions = new HashSet<int> { sessionId };

        await db.ExecuteSerializableAsync(async innerCt =>
        {
            await CheckSessionAsync(adminId, sessionId, true, innerCt);
            var slot = await db.TimeSlots
                .Include(t => t.SlotSession).ThenInclude(s => s.SlotPool)
                .Include(t => t.Bookings)
                .FirstOrDefaultAsync(t => t.Id == request.TimeSlotId && t.SlotSessionId == sessionId, innerCt)
                ?? throw new NotFoundException($"Time slot {request.TimeSlotId} not found.", "slots.slot_not_found");

            if (SlotVisibility.IsSessionEnded(slot.SlotSession.StartsAtUtc, slot.SlotSession.ArchivedAtUtc))
                throw new ConflictException("Cannot book students in an ended session.", "slots.session_ended");

            if (slot.IsBlocked)
                throw new ConflictException("This slot is blocked.", "slots.slot_blocked");

            SlotVisibility.EnsureNotExpired(slot.EndsAtUtc, DateTime.UtcNow);
            var activeInSlot = slot.Bookings.Count(b => b.Status is SlotBookingStatus.Booked or SlotBookingStatus.Checking);
            if (activeInSlot >= slot.Capacity)
                throw new ConflictException("This slot is already full.", "slots.slot_full");

            poolId = slot.SlotSession.SlotPoolId;
            var subjectId = slot.SlotSession.SlotPool.SubjectId;

            var student = await db.Students.AsNoTracking()
                .Where(s => s.Id == request.StudentId && s.IsActive)
                .Select(s => new { s.Id, s.GroupId })
                .FirstOrDefaultAsync(innerCt)
                ?? throw new NotFoundException("Student not found.", "student.not_found");

            var inSubject = student.GroupId.HasValue && await db.GroupSubjects.AnyAsync(
                gs => gs.SubjectId == subjectId && gs.GroupId == student.GroupId.Value, innerCt);
            if (!inSubject)
                throw new ConflictException("Student does not belong to this subject.", "slots.student_not_in_subject");

            var utcNow = DateTime.UtcNow;

            // Если студента ещё нет в пуле — автоматически добавляем его в пул.
            var isMember = await db.SlotPoolMembers.AnyAsync(
                m => m.SlotPoolId == poolId && m.StudentId == request.StudentId, innerCt);
            if (!isMember)
            {
                db.SlotPoolMembers.Add(new SlotPoolMember
                {
                    SlotPoolId = poolId,
                    StudentId = request.StudentId,
                    AddedAtUtc = utcNow,
                    AddedByAdminId = adminId,
                });
            }

            // Если у студента уже есть активная бронь в этом пуле — переносим её или отклоняем если Checking.
            var existingActives = await db.SlotBookings
                .Include(b => b.TimeSlot).ThenInclude(t => t.SlotSession)
                .Where(b => b.SlotPoolId == poolId && b.StudentId == request.StudentId &&
                            (b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking))
                .ToListAsync(innerCt);

            var liveActives = existingActives
                .Where(b => !SlotVisibility.IsSessionEnded(b.TimeSlot.SlotSession.StartsAtUtc, b.TimeSlot.SlotSession.ArchivedAtUtc, utcNow))
                .ToList();

            if (liveActives.Any(b => b.Status == SlotBookingStatus.Checking))
                throw new ConflictException("Student is currently being checked in this pool.", "slots.member_checking");

            foreach (var old in liveActives)
            {
                old.Status = SlotBookingStatus.Cancelled;
                affectedSessions.Add(old.TimeSlot.SlotSessionId);
            }

            var booking = new SlotBooking
            {
                SlotPoolId = poolId,
                TimeSlotId = slot.Id,
                StudentId = request.StudentId,
                Status = SlotBookingStatus.Booked,
                BookedAtUtc = utcNow,
            };

            db.SlotBookings.Add(booking);
            await db.SaveChangesAsync(innerCt);
            createdBookingId = booking.Id;
        }, ct);

        foreach (var sid in affectedSessions)
            await SafeNotifySessionChangedAsync(sid, ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
        await SafeNotifyVisibilityChangedAsync([request.StudentId], ct);

        return await LoadSingleBookingDtoAsync(createdBookingId, adminId, ct);
    }

    internal async Task<SlotSessionDetailsDto> BuildSessionDetailsAsync(int sessionId, Guid? adminId, CancellationToken ct)
    {
        var session = await db.SlotSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new
            {
                s.Id,
                s.SlotPoolId,
                PoolName = s.SlotPool.Name,
                PoolArchived = s.SlotPool.ArchivedAtUtc != null,
                s.SlotPool.SubjectId,
                SubjectName = s.SlotPool.Subject.Name,
                s.Name,
                s.Location,
                s.StartsAtUtc,
                s.EndsAtUtc,
                s.SlotDurationMinutes,
                s.BreakMinutes,
                s.DefaultCapacity,
                s.ArchivedAtUtc,
            })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Slot session {sessionId} not found.", "slots.session_not_found");

        HashSet<int> restrictedGroups = [];
        if (adminId.HasValue)
        {
            var access = await accessService.GetAccessAsync(adminId.Value, ct);
            restrictedGroups = access.RestrictedGroupIds.ToHashSet();
        }

        var slots = await db.TimeSlots.AsNoTracking()
            .Where(t => t.SlotSessionId == sessionId)
            .OrderBy(t => t.StartsAtUtc)
            .ThenBy(t => t.Id)
            .ToListAsync(ct);

        var rawBookings = await db.SlotBookings.AsNoTracking()
            .Where(b => b.TimeSlot.SlotSessionId == sessionId && b.Status != SlotBookingStatus.Cancelled)
            .OrderBy(b => b.BookedAtUtc)
            .ThenBy(b => b.Id)
            .Select(b => new
            {
                b.Id,
                b.TimeSlotId,
                b.StudentId,
                b.Student.FirstName,
                b.Student.LastName,
                b.Student.GroupId,
                GroupName = b.Student.Group != null ? b.Student.Group.Name : "N/A",
                b.Student.Color,
                b.Status,
                b.BookedAtUtc,
                b.CalledAtUtc,
                b.FinishedAtUtc,
                CheckingByAdminId = b.Status == SlotBookingStatus.Checking ? b.CurrentAdminId : null,
                CheckingByAdminName = b.Status == SlotBookingStatus.Checking && b.CurrentAdmin != null ? b.CurrentAdmin.FullName : null,
            })
            .ToListAsync(ct);

        var studentIds = rawBookings.Select(b => b.StudentId).Distinct().ToList();
        var activeAchievements = studentIds.Count == 0 || profiles is null
            ? new Dictionary<Guid, IReadOnlyList<ActiveAchievementDto>>()
            : await profiles.GetActiveAchievementsAsync(studentIds, ct);

        var bookingsBySlot = rawBookings
            .Select(b => new SlotBookingDto(
                b.Id,
                b.TimeSlotId,
                b.StudentId,
                b.FirstName,
                b.LastName,
                b.GroupName,
                b.Color,
                activeAchievements.GetValueOrDefault(b.StudentId)?[0],
                b.Status,
                b.BookedAtUtc,
                b.CalledAtUtc,
                b.FinishedAtUtc,
                b.CheckingByAdminId,
                b.CheckingByAdminName,
                adminId.HasValue && (!b.GroupId.HasValue || !restrictedGroups.Contains(b.GroupId.Value))))
            .ToLookup(b => b.TimeSlotId);

        var slotDtos = slots.Select(t => new TimeSlotDto(
            t.Id,
            t.StartsAtUtc,
            t.EndsAtUtc,
            t.Capacity,
            t.IsBlocked,
            t.Label,
            bookingsBySlot[t.Id].ToList())).ToList();

        var utcNow = DateTime.UtcNow;
        return new SlotSessionDetailsDto(
            session.Id,
            session.SlotPoolId,
            session.PoolName,
            session.SubjectId,
            session.SubjectName,
            session.Name,
            session.Location,
            session.StartsAtUtc,
            session.EndsAtUtc,
            SlotVisibility.AutoEndsAtUtc(session.StartsAtUtc),
            session.SlotDurationMinutes,
            session.BreakMinutes,
            session.DefaultCapacity,
            session.ArchivedAtUtc,
            SlotVisibility.IsSessionEnded(session.StartsAtUtc, session.ArchivedAtUtc, utcNow),
            slotDtos, session.PoolArchived);
    }

    private async Task<SlotBookingDto> LoadSingleBookingDtoAsync(int bookingId, Guid adminId, CancellationToken ct)
    {
        var access = await accessService.GetAccessAsync(adminId, ct);
        var restrictedGroups = access.RestrictedGroupIds.ToHashSet();

        var b = await db.SlotBookings.AsNoTracking()
            .Where(x => x.Id == bookingId)
            .Select(x => new
            {
                x.Id,
                x.TimeSlotId,
                x.StudentId,
                x.Student.FirstName,
                x.Student.LastName,
                x.Student.GroupId,
                GroupName = x.Student.Group != null ? x.Student.Group.Name : "N/A",
                x.Student.Color,
                x.Status,
                x.BookedAtUtc,
                x.CalledAtUtc,
                x.FinishedAtUtc,
                CheckingByAdminId = x.Status == SlotBookingStatus.Checking ? x.CurrentAdminId : null,
                CheckingByAdminName = x.Status == SlotBookingStatus.Checking && x.CurrentAdmin != null ? x.CurrentAdmin.FullName : null,
            })
            .FirstAsync(ct);

        var activeAchievements = profiles is null
            ? new Dictionary<Guid, IReadOnlyList<ActiveAchievementDto>>()
            : await profiles.GetActiveAchievementsAsync([b.StudentId], ct);

        return new SlotBookingDto(
            b.Id,
            b.TimeSlotId,
            b.StudentId,
            b.FirstName,
            b.LastName,
            b.GroupName,
            b.Color,
            activeAchievements.GetValueOrDefault(b.StudentId)?[0],
            b.Status,
            b.BookedAtUtc,
            b.CalledAtUtc,
            b.FinishedAtUtc,
            b.CheckingByAdminId,
            b.CheckingByAdminName,
            !b.GroupId.HasValue || !restrictedGroups.Contains(b.GroupId.Value));
    }

    private async Task EnsureNoOtherActiveBookingInPoolAsync(
        int poolId,
        Guid studentId,
        int excludeBookingId,
        DateTime utcNow,
        CancellationToken ct)
    {
        var others = await db.SlotBookings.AsNoTracking()
            .Where(b => b.SlotPoolId == poolId && b.StudentId == studentId && b.Id != excludeBookingId &&
                        (b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking))
            .Select(b => new { b.TimeSlot.SlotSession.StartsAtUtc, b.TimeSlot.SlotSession.ArchivedAtUtc })
            .ToListAsync(ct);

        if (others.Any(o => !SlotVisibility.IsSessionEnded(o.StartsAtUtc, o.ArchivedAtUtc, utcNow)))
            throw new ConflictException("Student already has another active booking in this pool.", "slots.already_booked");
    }

    private static List<TimeSlot> GenerateSlots(
        DateTime startsAtUtc,
        DateTime endsAtUtc,
        int durationMinutes,
        int breakMinutes,
        int defaultCapacity)
    {
        var result = new List<TimeSlot>();
        var cursor = startsAtUtc;
        while (cursor.AddMinutes(durationMinutes) <= endsAtUtc && result.Count <= MaxSlotsPerSession)
        {
            DateTime slotEnd = cursor.AddMinutes(durationMinutes);
            result.Add(new TimeSlot
            {
                StartsAtUtc = cursor,
                EndsAtUtc = slotEnd,
                Capacity = defaultCapacity,
            });
            cursor = slotEnd.AddMinutes(breakMinutes);
        }
        return result;
    }

    private static DateTime NormalizeUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();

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

    private async Task SafeNotifyVisibilityChangedAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0) return;
        try { await userNotifier.SlotsVisibilityChangedAsync(userIds, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { logger.LogWarning(ex, "Failed to broadcast SlotsVisibilityChanged for {Count} users.", userIds.Count); }
    }
}

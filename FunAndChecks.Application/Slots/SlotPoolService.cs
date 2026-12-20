using FluentValidation;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Profiles;
using FunAndChecks.Application.Tasks;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Application.Slots;

public class SlotPoolService(
    IApplicationDbContext db,
    IAdminAccessService accessService,
    IValidator<SaveSlotPoolRequest> poolValidator,
    IValidator<UpdateSlotPoolMemberRequest> memberValidator,
    ISlotNotifier slotNotifier,
    IUserNotifier userNotifier,
    ILogger<SlotPoolService> logger,
    IProfileService? profiles = null) : ISlotPoolService
{
    private sealed record PoolAccess(int SubjectId, DateTime? ArchivedAtUtc);

    private static void EnsureWritable(DateTime? archivedAt)
    {
        if (archivedAt.HasValue)
        {
            throw new ConflictException("This pool is archived.", "slots.pool_archived");
        }
    }

    public Task EnsurePoolAllowedAsync(Guid adminId, int poolId, CancellationToken ct = default) =>
        CheckPoolAsync(adminId, poolId, false, ct);

    private async Task CheckPoolAsync(Guid adminId, int poolId, bool writing, CancellationToken ct)
    {
        PoolAccess pool = await db.SlotPools
            .Where(p => p.Id == poolId)
            .Select(p => new PoolAccess(p.SubjectId, p.ArchivedAtUtc))
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, ct);
        if (writing)
        {
            EnsureWritable(pool.ArchivedAtUtc);
        }
    }

    public async Task<List<SlotPoolSummaryDto>> ListPoolsAsync(
        Guid adminId,
        bool archive = false,
        int? subjectId = null,
        CancellationToken ct = default)
    {
        var access = await accessService.GetAccessAsync(adminId, ct);
        var excludedSubjects = access.RestrictedSubjectIds.Union(access.HiddenSubjectIds).ToHashSet();

        if (subjectId is int sid)
            await accessService.EnsureSubjectAllowedAsync(adminId, sid, ct);

        var utcNow = DateTime.UtcNow;
        var query = db.SlotPools.AsNoTracking()
            .Where(p => archive ? p.ArchivedAtUtc != null : p.ArchivedAtUtc == null);

        if (subjectId is int filterSid)
            query = query.Where(p => p.SubjectId == filterSid);
        else if (excludedSubjects.Count > 0)
            query = query.Where(p => !excludedSubjects.Contains(p.SubjectId));

        var raw = await query
            .OrderByDescending(p => p.CreatedAtUtc)
            .ThenByDescending(p => p.Id)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.Description,
                p.SubjectId,
                SubjectName = p.Subject.Name,
                p.IsRegistrationOpen,
                p.RegistrationOpensAtUtc,
                p.RegistrationClosesAtUtc,
                p.MinPoints,
                p.CooldownMinutes,
                RequiredTasksCount = p.RequiredTasks.Count,
                p.RepeatPolicy,
                p.MaxAttempts,
                p.ChangeFreezeMinutes,
                p.CreatedAtUtc,
                p.ArchivedAtUtc,
                MembersCount = p.Members.Count,
                Sessions = p.Sessions.Select(s => new { s.StartsAtUtc, s.ArchivedAtUtc }).ToList(),
                ActiveBookings = p.Bookings
                    .Where(b => b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking)
                    .Select(b => new { b.TimeSlot.SlotSession.StartsAtUtc, b.TimeSlot.SlotSession.ArchivedAtUtc })
                    .ToList(),
            })
            .ToListAsync(ct);

        return raw.Select(p => new SlotPoolSummaryDto(
            p.Id,
            p.Name,
            p.Description,
            p.SubjectId,
            p.SubjectName,
            p.IsRegistrationOpen,
            p.RegistrationOpensAtUtc,
            p.RegistrationClosesAtUtc,
            p.MinPoints,
            p.CooldownMinutes,
            p.RequiredTasksCount,
            p.RepeatPolicy,
            p.MaxAttempts,
            p.ChangeFreezeMinutes,
            p.CreatedAtUtc,
            p.ArchivedAtUtc,
            p.MembersCount,
            p.ActiveBookings.Count(b => !SlotVisibility.IsSessionEnded(b.StartsAtUtc, b.ArchivedAtUtc, utcNow)),
            p.Sessions.Count(s => !SlotVisibility.IsSessionEnded(s.StartsAtUtc, s.ArchivedAtUtc, utcNow)),
            p.Sessions.Count)).ToList();
    }

    public async Task<SlotPoolDetailsDto> GetPoolAsync(Guid adminId, int poolId, CancellationToken ct = default)
    {
        await EnsurePoolAllowedAsync(adminId, poolId, ct);
        return await BuildPoolDetailsAsync(poolId, ct);
    }

    public async Task<SlotPoolDetailsDto> CreatePoolAsync(Guid adminId, SaveSlotPoolRequest request, CancellationToken ct = default)
    {
        await poolValidator.ValidateAndThrowAsync(request, ct);
        await accessService.EnsureSubjectAllowedAsync(adminId, request.SubjectId, ct);

        if (!await db.Subjects.AnyAsync(s => s.Id == request.SubjectId, ct))
            throw new NotFoundException($"Subject {request.SubjectId} not found.", "subject.not_found");

        var validTaskIds = await ResolveRequiredTaskIdsAsync(request.SubjectId, request.RequiredTaskIds, ct);

        var pool = new SlotPool
        {
            Name = request.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            SubjectId = request.SubjectId,
            IsRegistrationOpen = request.IsRegistrationOpen,
            RegistrationOpensAtUtc = NormalizeUtc(request.RegistrationOpensAtUtc),
            RegistrationClosesAtUtc = NormalizeUtc(request.RegistrationClosesAtUtc),
            MinPoints = request.MinPoints,
            CooldownMinutes = request.CooldownMinutes is > 0 ? request.CooldownMinutes : null,
            RepeatPolicy = request.RepeatPolicy,
            MaxAttempts = request.RepeatPolicy == SlotRepeatPolicy.Allowed ? request.MaxAttempts : null,
            ChangeFreezeMinutes = request.ChangeFreezeMinutes,
            CreatedAtUtc = DateTime.UtcNow,
        };

        foreach (var taskId in validTaskIds)
            pool.RequiredTasks.Add(new SlotPoolRequiredTask { TaskId = taskId });

        db.SlotPools.Add(pool);
        await db.SaveChangesAsync(ct);

        return await BuildPoolDetailsAsync(pool.Id, ct);
    }

    public async Task<SlotPoolDetailsDto> UpdatePoolAsync(Guid adminId, int poolId, SaveSlotPoolRequest request, CancellationToken ct = default)
    {
        await poolValidator.ValidateAndThrowAsync(request, ct);

        var pool = await db.SlotPools
            .Include(p => p.RequiredTasks)
            .FirstOrDefaultAsync(p => p.Id == poolId, ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, ct);
        EnsureWritable(pool.ArchivedAtUtc);

        // Предмет существующего пула менять нельзя, если уже есть участники или обязательные задачи другого предмета.
        if (request.SubjectId != pool.SubjectId)
            throw new ConflictException("Cannot change the subject of an existing slot pool.", "slots.subject_immutable");

        var validTaskIds = await ResolveRequiredTaskIdsAsync(pool.SubjectId, request.RequiredTaskIds, ct);

        pool.Name = request.Name.Trim();
        pool.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        pool.IsRegistrationOpen = request.IsRegistrationOpen;
        pool.RegistrationOpensAtUtc = NormalizeUtc(request.RegistrationOpensAtUtc);
        pool.RegistrationClosesAtUtc = NormalizeUtc(request.RegistrationClosesAtUtc);
        pool.MinPoints = request.MinPoints;
        pool.CooldownMinutes = request.CooldownMinutes is > 0 ? request.CooldownMinutes : null;
        pool.RepeatPolicy = request.RepeatPolicy;
        pool.MaxAttempts = request.RepeatPolicy == SlotRepeatPolicy.Allowed ? request.MaxAttempts : null;
        pool.ChangeFreezeMinutes = request.ChangeFreezeMinutes;

        var existingTaskIds = pool.RequiredTasks.Select(rt => rt.TaskId).ToHashSet();
        var toRemove = pool.RequiredTasks.Where(rt => !validTaskIds.Contains(rt.TaskId)).ToList();
        foreach (var item in toRemove)
            pool.RequiredTasks.Remove(item);

        foreach (var taskId in validTaskIds.Where(id => !existingTaskIds.Contains(id)))
            pool.RequiredTasks.Add(new SlotPoolRequiredTask { SlotPoolId = pool.Id, TaskId = taskId });

        await db.SaveChangesAsync(ct);

        await SafeNotifyPoolChangedAsync(pool.Id, ct);
        return await BuildPoolDetailsAsync(pool.Id, ct);
    }

    public async Task ArchivePoolAsync(Guid adminId, int poolId, bool archived, CancellationToken ct = default)
    {
        await db.ExecuteSerializableAsync(async innerCt =>
        {
            SlotPool pool = await db.SlotPools.FirstOrDefaultAsync(p => p.Id == poolId, innerCt)
                ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

            await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, innerCt);

            if (archived)
            {
                bool hasChecking = await db.SlotBookings.AnyAsync(
                    b => b.SlotPoolId == poolId && b.Status == SlotBookingStatus.Checking, innerCt);
                if (hasChecking)
                {
                    throw new ConflictException("Cannot archive a pool while someone is currently being checked.", "slots.session_has_checking");
                }
                pool.ArchivedAtUtc ??= DateTime.UtcNow;
            }
            else
            {
                pool.ArchivedAtUtc = null;
            }

            await db.SaveChangesAsync(innerCt);
        }, ct);

        var memberIds = await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.SlotPoolId == poolId)
            .Select(m => m.StudentId)
            .ToListAsync(ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
        await SafeNotifyVisibilityChangedAsync(memberIds, ct);
    }

    public async Task DeletePoolAsync(Guid adminId, int poolId, CancellationToken ct = default)
    {
        var pool = await db.SlotPools.FirstOrDefaultAsync(p => p.Id == poolId, ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, ct);
        EnsureWritable(pool.ArchivedAtUtc);

        var memberIds = await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.SlotPoolId == poolId)
            .Select(m => m.StudentId)
            .ToListAsync(ct);

        // Сначала удаляем брони явно (SlotPool -> SlotBooking имеет NoAction), затем сам пул.
        var bookings = await db.SlotBookings.Where(b => b.SlotPoolId == poolId).ToListAsync(ct);
        if (bookings.Count > 0)
            db.SlotBookings.RemoveRange(bookings);

        db.SlotPools.Remove(pool);
        await db.SaveChangesAsync(ct);

        await SafeNotifyVisibilityChangedAsync(memberIds, ct);
    }

    public async Task<List<SlotPoolMemberDto>> GetMembersAsync(Guid adminId, int poolId, CancellationToken ct = default)
    {
        var pool = await db.SlotPools.AsNoTracking()
            .Include(p => p.RequiredTasks).ThenInclude(rt => rt.Task)
            .FirstOrDefaultAsync(p => p.Id == poolId, ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, ct);

        var access = await accessService.GetAccessAsync(adminId, ct);
        var restrictedGroups = access.RestrictedGroupIds.ToHashSet();

        var requiredTasks = TaskOrder.Apply(pool.RequiredTasks.Select(rt => rt.Task))
            .Select(t => new SlotRequiredTaskDto(t.Id, t.Name, t.MaxPoints))
            .ToList();

        var members = await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.SlotPoolId == poolId)
            .Select(m => new
            {
                Member = m,
                m.Student.FirstName,
                m.Student.LastName,
                m.Student.GroupId,
                GroupName = m.Student.Group != null ? m.Student.Group.Name : "N/A",
                m.Student.Color,
            })
            .ToListAsync(ct);

        var studentIds = members.Select(m => m.Member.StudentId).ToList();
        var progressByStudent = await SlotEligibilityEvaluator.LoadProgressAsync(db, pool.SubjectId, studentIds, ct);
        var activeAchievements = studentIds.Count == 0 || profiles is null
            ? new Dictionary<Guid, IReadOnlyList<ActiveAchievementDto>>()
            : await profiles.GetActiveAchievementsAsync(studentIds, ct);

        var bookings = studentIds.Count == 0
            ? []
            : await db.SlotBookings.AsNoTracking()
                .Where(b => b.SlotPoolId == poolId && studentIds.Contains(b.StudentId))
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

        var bookingsByStudent = bookings.ToLookup(b => b.StudentId);
        var utcNow = DateTime.UtcNow;

        return members
            .Select(m =>
            {
                var progress = progressByStudent.GetValueOrDefault(m.Member.StudentId)
                    ?? new SlotEligibilityEvaluator.StudentSubjectProgress(0, []);
                var (eligibility, activeBooking, completed, skipped) = SlotEligibilityEvaluator.Evaluate(
                    pool,
                    requiredTasks,
                    m.Member,
                    progress,
                    bookingsByStudent[m.Member.StudentId].ToList(),
                    utcNow);

                var canManage = !m.GroupId.HasValue || !restrictedGroups.Contains(m.GroupId.Value);

                return new SlotPoolMemberDto(
                    m.Member.StudentId,
                    m.FirstName,
                    m.LastName,
                    m.GroupName,
                    m.GroupId,
                    m.Color,
                    activeAchievements.GetValueOrDefault(m.Member.StudentId)?[0],
                    m.Member.AddedAtUtc,
                    m.Member.CustomUnlockAtUtc,
                    m.Member.BypassConditions,
                    m.Member.Note,
                    canManage,
                    eligibility,
                    activeBooking,
                    completed,
                    skipped);
            })
            .OrderBy(m => m.LastName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(m => m.FirstName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<List<SlotPoolCandidateDto>> GetCandidatesAsync(Guid adminId, int poolId, CancellationToken ct = default)
    {
        var pool = await db.SlotPools.AsNoTracking()
            .Include(p => p.RequiredTasks)
            .FirstOrDefaultAsync(p => p.Id == poolId, ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, ct);

        var access = await accessService.GetAccessAsync(adminId, ct);
        var restrictedGroups = access.RestrictedGroupIds.ToHashSet();

        var existingMemberIds = (await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.SlotPoolId == poolId)
            .Select(m => m.StudentId)
            .ToListAsync(ct)).ToHashSet();

        var students = await db.Students.AsNoTracking()
            .Where(s => s.IsActive && s.GroupId != null &&
                        db.GroupSubjects.Any(gs => gs.SubjectId == pool.SubjectId && gs.GroupId == s.GroupId))
            .Select(s => new
            {
                s.Id,
                s.FirstName,
                s.LastName,
                GroupId = s.GroupId!.Value,
                GroupName = s.Group!.Name,
            })
            .ToListAsync(ct);

        var allowedStudents = students
            .Where(s => !restrictedGroups.Contains(s.GroupId))
            .ToList();

        var progressByStudent = await SlotEligibilityEvaluator.LoadProgressAsync(
            db, pool.SubjectId, allowedStudents.Select(s => s.Id).ToList(), ct);

        var requiredTaskIds = pool.RequiredTasks.Select(rt => rt.TaskId).ToHashSet();

        return allowedStudents
            .Select(s =>
            {
                var progress = progressByStudent.GetValueOrDefault(s.Id)
                    ?? new SlotEligibilityEvaluator.StudentSubjectProgress(0, []);
                var meetsTasks = requiredTaskIds.All(id => progress.AcceptedTaskIds.Contains(id));
                return new SlotPoolCandidateDto(
                    s.Id,
                    s.FirstName,
                    s.LastName,
                    s.GroupId,
                    s.GroupName,
                    progress.TotalPoints,
                    meetsTasks,
                    existingMemberIds.Contains(s.Id));
            })
            .OrderBy(s => s.GroupName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(s => s.LastName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(s => s.FirstName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<BulkAddSlotPoolMembersResultDto> AddMembersAsync(
        Guid adminId,
        int poolId,
        BulkAddSlotPoolMembersRequest request,
        CancellationToken ct = default)
    {
        var pool = await db.SlotPools.AsNoTracking()
            .Include(p => p.RequiredTasks)
            .FirstOrDefaultAsync(p => p.Id == poolId, ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        await accessService.EnsureSubjectAllowedAsync(adminId, pool.SubjectId, ct);
        EnsureWritable(pool.ArchivedAtUtc);

        var access = await accessService.GetAccessAsync(adminId, ct);
        var restrictedGroups = access.RestrictedGroupIds.ToHashSet();

        var subjectGroupIds = (await db.GroupSubjects.AsNoTracking()
            .Where(gs => gs.SubjectId == pool.SubjectId)
            .Select(gs => gs.GroupId)
            .ToListAsync(ct)).ToHashSet();

        var targetIds = new HashSet<Guid>();

        if (request.StudentIds is { Count: > 0 } explicitIds)
        {
            var students = await db.Students.AsNoTracking()
                .Where(s => explicitIds.Contains(s.Id) && s.IsActive)
                .Select(s => new { s.Id, s.GroupId })
                .ToListAsync(ct);

            foreach (var s in students)
            {
                if (s.GroupId.HasValue && restrictedGroups.Contains(s.GroupId.Value))
                    throw new ForbiddenException("Access to one of the selected students' groups is restricted.", "access.group_restricted");
                if (!s.GroupId.HasValue || !subjectGroupIds.Contains(s.GroupId.Value))
                    continue;
                targetIds.Add(s.Id);
            }
        }

        if (request.GroupIds is { Count: > 0 } groupIds)
        {
            var distinctGroups = groupIds.Distinct().ToList();
            await accessService.EnsureGroupsAllowedAsync(adminId, distinctGroups, ct);
            var validGroups = distinctGroups.Where(subjectGroupIds.Contains).ToList();
            if (validGroups.Count > 0)
            {
                var groupStudents = await db.Students.AsNoTracking()
                    .Where(s => s.IsActive && s.GroupId.HasValue && validGroups.Contains(s.GroupId.Value))
                    .Select(s => s.Id)
                    .ToListAsync(ct);
                foreach (var id in groupStudents)
                    targetIds.Add(id);
            }
        }

        if (request.FilterMinPoints.HasValue || request.FilterRequirePoolTasks)
        {
            var allowedGroups = subjectGroupIds.Where(g => !restrictedGroups.Contains(g)).ToList();
            var subjectStudents = await db.Students.AsNoTracking()
                .Where(s => s.IsActive && s.GroupId.HasValue && allowedGroups.Contains(s.GroupId.Value))
                .Select(s => s.Id)
                .ToListAsync(ct);

            var progress = await SlotEligibilityEvaluator.LoadProgressAsync(db, pool.SubjectId, subjectStudents, ct);
            var requiredTaskIds = pool.RequiredTasks.Select(rt => rt.TaskId).ToHashSet();

            foreach (var sid in subjectStudents)
            {
                var p = progress.GetValueOrDefault(sid) ?? new SlotEligibilityEvaluator.StudentSubjectProgress(0, []);
                if (request.FilterMinPoints.HasValue && p.TotalPoints < request.FilterMinPoints.Value)
                    continue;
                if (request.FilterRequirePoolTasks && !requiredTaskIds.All(id => p.AcceptedTaskIds.Contains(id)))
                    continue;
                targetIds.Add(sid);
            }
        }

        if (targetIds.Count == 0)
            return new BulkAddSlotPoolMembersResultDto(0, 0);

        var existingIds = (await db.SlotPoolMembers.AsNoTracking()
            .Where(m => m.SlotPoolId == poolId && targetIds.Contains(m.StudentId))
            .Select(m => m.StudentId)
            .ToListAsync(ct)).ToHashSet();

        var toAdd = targetIds.Where(id => !existingIds.Contains(id)).ToList();
        var utcNow = DateTime.UtcNow;
        foreach (var studentId in toAdd)
        {
            db.SlotPoolMembers.Add(new SlotPoolMember
            {
                SlotPoolId = poolId,
                StudentId = studentId,
                AddedAtUtc = utcNow,
                AddedByAdminId = adminId,
            });
        }

        if (toAdd.Count > 0)
            await db.SaveChangesAsync(ct);

        await SafeNotifyPoolChangedAsync(poolId, ct);
        await SafeNotifyVisibilityChangedAsync(toAdd, ct);

        return new BulkAddSlotPoolMembersResultDto(toAdd.Count, existingIds.Count);
    }

    public async Task UpdateMemberAsync(
        Guid adminId,
        int poolId,
        Guid studentId,
        UpdateSlotPoolMemberRequest request,
        CancellationToken ct = default)
    {
        await memberValidator.ValidateAndThrowAsync(request, ct);
        await CheckPoolAsync(adminId, poolId, true, ct);
        await accessService.EnsureStudentAllowedAsync(adminId, studentId, ct);

        var member = await db.SlotPoolMembers
            .FirstOrDefaultAsync(m => m.SlotPoolId == poolId && m.StudentId == studentId, ct)
            ?? throw new NotFoundException("Student is not a member of this slot pool.", "slots.member_not_found");

        member.BypassConditions = request.BypassConditions;
        member.CustomUnlockAtUtc = NormalizeUtc(request.CustomUnlockAtUtc);
        member.Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();

        await db.SaveChangesAsync(ct);
        await SafeNotifyPoolChangedAsync(poolId, ct);
    }

    public async Task RemoveMemberAsync(
        Guid adminId,
        int poolId,
        Guid studentId,
        bool cancelActiveBooking = true,
        CancellationToken ct = default)
    {
        await CheckPoolAsync(adminId, poolId, true, ct);
        await accessService.EnsureStudentAllowedAsync(adminId, studentId, ct);

        var affectedSessionIds = new HashSet<int>();

        await db.ExecuteSerializableAsync(async innerCt =>
        {
            var member = await db.SlotPoolMembers
                .FirstOrDefaultAsync(m => m.SlotPoolId == poolId && m.StudentId == studentId, innerCt)
                ?? throw new NotFoundException("Student is not a member of this slot pool.", "slots.member_not_found");

            var utcNow = DateTime.UtcNow;
            var activeBookings = await db.SlotBookings
                .Include(b => b.TimeSlot).ThenInclude(t => t.SlotSession)
                .Where(b => b.SlotPoolId == poolId && b.StudentId == studentId &&
                            (b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking))
                .ToListAsync(innerCt);

            var liveBookings = activeBookings
                .Where(b => !SlotVisibility.IsSessionEnded(b.TimeSlot.SlotSession.StartsAtUtc, b.TimeSlot.SlotSession.ArchivedAtUtc, utcNow))
                .ToList();

            if (liveBookings.Any(b => b.Status == SlotBookingStatus.Checking))
                throw new ConflictException("Cannot remove a student who is currently being checked.", "slots.member_checking");

            if (liveBookings.Count > 0 && cancelActiveBooking)
            {
                foreach (var b in liveBookings)
                {
                    b.Status = SlotBookingStatus.Cancelled;
                    affectedSessionIds.Add(b.TimeSlot.SlotSessionId);
                }
            }

            db.SlotPoolMembers.Remove(member);
            await db.SaveChangesAsync(innerCt);
        }, ct);

        await SafeNotifyPoolChangedAsync(poolId, ct);
        foreach (var sessionId in affectedSessionIds)
            await SafeNotifySessionChangedAsync(sessionId, ct);
        await SafeNotifyVisibilityChangedAsync([studentId], ct);
    }

    private async Task<List<int>> ResolveRequiredTaskIdsAsync(int subjectId, List<int>? requestedIds, CancellationToken ct)
    {
        if (requestedIds is not { Count: > 0 })
            return [];

        var distinct = requestedIds.Distinct().ToList();
        var valid = await db.Tasks.AsNoTracking()
            .Where(t => t.SubjectId == subjectId && distinct.Contains(t.Id))
            .Select(t => t.Id)
            .ToListAsync(ct);

        if (valid.Count != distinct.Count)
            throw new NotFoundException("One or more required tasks do not belong to this subject.", "slots.invalid_required_task");

        return valid;
    }

    private async Task<SlotPoolDetailsDto> BuildPoolDetailsAsync(int poolId, CancellationToken ct)
    {
        var utcNow = DateTime.UtcNow;
        var pool = await db.SlotPools.AsNoTracking()
            .Include(p => p.Subject)
            .Include(p => p.RequiredTasks).ThenInclude(rt => rt.Task)
            .FirstOrDefaultAsync(p => p.Id == poolId, ct)
            ?? throw new NotFoundException($"Slot pool {poolId} not found.", "slots.pool_not_found");

        var requiredTasks = TaskOrder.Apply(pool.RequiredTasks.Select(rt => rt.Task))
            .Select(t => new SlotRequiredTaskDto(t.Id, t.Name, t.MaxPoints))
            .ToList();

        var membersCount = await db.SlotPoolMembers.AsNoTracking().CountAsync(m => m.SlotPoolId == poolId, ct);

        var sessionsRaw = await db.SlotSessions.AsNoTracking()
            .Where(s => s.SlotPoolId == poolId)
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

        var sessions = sessionsRaw.Select(s => new SlotSessionSummaryDto(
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
            s.FinishedCount)).ToList();

        var activeBookingsCount = sessions.Where(s => !s.IsEnded).Sum(s => s.ActiveBookingsCount);

        return new SlotPoolDetailsDto(
            pool.Id,
            pool.Name,
            pool.Description,
            pool.SubjectId,
            pool.Subject.Name,
            pool.IsRegistrationOpen,
            pool.RegistrationOpensAtUtc,
            pool.RegistrationClosesAtUtc,
            pool.MinPoints,
            pool.CooldownMinutes,
            pool.RepeatPolicy,
            pool.MaxAttempts,
            pool.ChangeFreezeMinutes,
            pool.CreatedAtUtc,
            pool.ArchivedAtUtc,
            requiredTasks,
            sessions,
            membersCount,
            activeBookingsCount);
    }

    private static DateTime? NormalizeUtc(DateTime? dt) =>
        dt is null ? null : dt.Value.Kind == DateTimeKind.Utc ? dt.Value : dt.Value.ToUniversalTime();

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

using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace FunAndChecks.Application.Slots;

/// <summary>
/// Вычисляет фактические баллы (Σ принятых задач по предмету), статус обязательных задач
/// и итоговый допуск студента к записи в пуле (<see cref="StudentEligibilityDto"/>).
/// </summary>
internal static class SlotEligibilityEvaluator
{
    private sealed record TaskResult(int SubjectId, Guid StudentId, int TaskId, SubmissionStatus Status, int MaxPoints);

    public sealed record StudentSubjectProgress(int TotalPoints, HashSet<int> AcceptedTaskIds);

    public sealed record BookingSnapshot(
        int Id,
        int SlotPoolId,
        int TimeSlotId,
        int SessionId,
        string SessionName,
        string? Location,
        DateTime SessionStartsAtUtc,
        DateTime? SessionArchivedAtUtc,
        DateTime SlotStartsAtUtc,
        DateTime SlotEndsAtUtc,
        Guid StudentId,
        SlotBookingStatus Status,
        string? CheckingByAdminName);

    public static async Task<Dictionary<Guid, StudentSubjectProgress>> LoadProgressAsync(
        IApplicationDbContext db,
        int subjectId,
        IReadOnlyCollection<Guid> studentIds,
        CancellationToken ct)
    {
        Dictionary<(int SubjectId, Guid StudentId), StudentSubjectProgress> progress =
            await LoadProgressBySubjectAsync(db, [subjectId], studentIds, ct);
        return progress.ToDictionary(pair => pair.Key.StudentId, pair => pair.Value);
    }

    public static async Task<Dictionary<(int SubjectId, Guid StudentId), StudentSubjectProgress>> LoadProgressBySubjectAsync(
        IApplicationDbContext db, IReadOnlyCollection<int> subjectIds, IReadOnlyCollection<Guid> studentIds, CancellationToken ct)
    {
        if (studentIds.Count == 0 || subjectIds.Count == 0)
        {
            return [];
        }

        List<TaskResult> attempts = await db.Submissions.AsNoTracking()
            .Where(s => studentIds.Contains(s.StudentId) && subjectIds.Contains(s.Task.SubjectId))
            .GroupBy(s => new { s.StudentId, s.TaskId })
            .Select(g => g.OrderByDescending(s => s.SubmittedAt).ThenByDescending(s => s.Id)
                .Select(s => new TaskResult(s.Task.SubjectId, s.StudentId, s.TaskId, s.Status, s.Task.MaxPoints)).First())
            .ToListAsync(ct);

        return attempts.GroupBy(s => (s.SubjectId, s.StudentId))
            .ToDictionary(g => g.Key, g => new StudentSubjectProgress(
                g.Where(s => s.Status == SubmissionStatus.Accepted).Sum(s => s.MaxPoints),
                g.Where(s => s.Status == SubmissionStatus.Accepted).Select(s => s.TaskId).ToHashSet()));
    }

    public static (
        StudentEligibilityDto Eligibility,
        StudentActiveBookingSummaryDto? ActiveBooking,
        int CompletedAttempts,
        int SkippedAttempts) Evaluate(
        SlotPool pool,
        IReadOnlyList<SlotRequiredTaskDto> requiredTasks,
        SlotPoolMember member,
        StudentSubjectProgress progress,
        IReadOnlyCollection<BookingSnapshot> studentPoolBookings,
        DateTime utcNow)
    {
        var active = studentPoolBookings
            .Where(b => (b.Status == SlotBookingStatus.Booked || b.Status == SlotBookingStatus.Checking)
                        && !SlotVisibility.IsSessionEnded(b.SessionStartsAtUtc, b.SessionArchivedAtUtc, utcNow))
            .OrderBy(b => b.SlotStartsAtUtc)
            .FirstOrDefault();

        var completedAttempts = studentPoolBookings.Count(b => b.Status == SlotBookingStatus.Finished);
        var skippedAttempts = studentPoolBookings.Count(b => b.Status == SlotBookingStatus.Skipped);

        // 1. Окно регистрации
        var windowOpen = pool.IsRegistrationOpen
                         && (!pool.RegistrationOpensAtUtc.HasValue || utcNow >= pool.RegistrationOpensAtUtc.Value)
                         && (!pool.RegistrationClosesAtUtc.HasValue || utcNow <= pool.RegistrationClosesAtUtc.Value);

        // 2. Период охлаждения / индивидуальное время открытия
        DateTime? unlockAtUtc = member.CustomUnlockAtUtc
            ?? (pool.CooldownMinutes is > 0 ? member.AddedAtUtc.AddMinutes(pool.CooldownMinutes.Value) : null);
        var cooldownPassed = member.BypassConditions || !unlockAtUtc.HasValue || utcNow >= unlockAtUtc.Value;

        // 3. Минимум баллов (Σ по предмету)
        var pointsMet = member.BypassConditions
                        || !pool.MinPoints.HasValue
                        || progress.TotalPoints >= pool.MinPoints.Value;

        // 4. Обязательные зачтённые задачи
        var missingTasks = member.BypassConditions
            ? new List<string>()
            : requiredTasks
                .Where(rt => !progress.AcceptedTaskIds.Contains(rt.TaskId))
                .Select(rt => rt.Name)
                .ToList();
        var tasksMet = missingTasks.Count == 0;

        // 5. Политика повторов в рамках всего пула
        var repeatAllowed = pool.RepeatPolicy switch
        {
            SlotRepeatPolicy.NoRepeat => completedAttempts == 0 && skippedAttempts == 0,
            SlotRepeatPolicy.OnSkipOnly => completedAttempts == 0,
            SlotRepeatPolicy.Allowed => !pool.MaxAttempts.HasValue || (completedAttempts + skippedAttempts) < pool.MaxAttempts.Value,
            _ => false,
        };

        string? blockingCode = null;
        if (!pool.IsRegistrationOpen)
            blockingCode = "slots.registration_closed";
        else if (pool.RegistrationOpensAtUtc.HasValue && utcNow < pool.RegistrationOpensAtUtc.Value)
            blockingCode = "slots.registration_not_started";
        else if (pool.RegistrationClosesAtUtc.HasValue && utcNow > pool.RegistrationClosesAtUtc.Value)
            blockingCode = "slots.registration_ended";
        else if (!repeatAllowed)
            blockingCode = pool.RepeatPolicy == SlotRepeatPolicy.Allowed
                ? "slots.max_attempts_reached"
                : "slots.repeat_not_allowed";
        else if (!cooldownPassed)
            blockingCode = "slots.cooldown_active";
        else if (!pointsMet)
            blockingCode = "slots.min_points_not_met";
        else if (!tasksMet)
            blockingCode = "slots.required_tasks_not_met";

        var canBook = active is null && blockingCode is null;

        StudentActiveBookingSummaryDto? activeDto = null;
        if (active is not null)
        {
            DateTime? freezeAt = pool.ChangeFreezeMinutes > 0
                ? active.SlotStartsAtUtc.AddMinutes(-pool.ChangeFreezeMinutes)
                : null;
            var canModify = active.Status == SlotBookingStatus.Booked
                            && windowOpen
                            && (!freezeAt.HasValue || utcNow < freezeAt.Value);

            activeDto = new StudentActiveBookingSummaryDto(
                active.Id,
                active.SessionId,
                active.SessionName,
                active.Location,
                active.TimeSlotId,
                active.SlotStartsAtUtc,
                active.SlotEndsAtUtc,
                active.Status,
                active.CheckingByAdminName,
                canModify,
                freezeAt);
        }

        var eligibility = new StudentEligibilityDto(
            canBook,
            member.BypassConditions,
            windowOpen,
            pool.RegistrationOpensAtUtc,
            pool.RegistrationClosesAtUtc,
            cooldownPassed,
            unlockAtUtc,
            pointsMet,
            progress.TotalPoints,
            pool.MinPoints,
            tasksMet,
            missingTasks,
            repeatAllowed,
            blockingCode);

        return (eligibility, activeDto, completedAttempts, skippedAttempts);
    }
}

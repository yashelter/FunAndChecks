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
        if (studentIds.Count == 0)
            return [];

        var submissions = await db.Submissions
            .AsNoTracking()
            .Where(s => studentIds.Contains(s.StudentId) && s.Task.SubjectId == subjectId)
            .Select(s => new { s.Id, s.StudentId, s.TaskId, s.Status, s.SubmittedAt, s.Task.MaxPoints })
            .ToListAsync(ct);

        var result = new Dictionary<Guid, StudentSubjectProgress>(studentIds.Count);
        foreach (var group in submissions.GroupBy(s => s.StudentId))
        {
            var points = 0;
            var accepted = new HashSet<int>();
            foreach (var taskGroup in group.GroupBy(s => s.TaskId))
            {
                var latest = taskGroup
                    .OrderByDescending(s => s.SubmittedAt)
                    .ThenByDescending(s => s.Id)
                    .First();
                if (latest.Status == SubmissionStatus.Accepted)
                {
                    points += latest.MaxPoints;
                    accepted.Add(taskGroup.Key);
                }
            }
            result[group.Key] = new StudentSubjectProgress(points, accepted);
        }

        return result;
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

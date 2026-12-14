using FluentValidation;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Students;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using FunAndChecks.Application.Auditing;
using FunAndChecks.Application.Surveys;

namespace FunAndChecks.Application.Submissions;

public class SubmissionService(
    IApplicationDbContext db,
    IAdminAccessService accessService,
    IResultsCacheService cache,
    IResultsNotifier resultsNotifier,
    IValidator<CreateSubmissionRequest> createSubmissionValidator,
    ILogger<SubmissionService> logger,
    AdminAuditContext? audit = null,
    ISurveyService? surveys = null)
    : ISubmissionService
{
    public async Task CreateAsync(Guid adminId, CreateSubmissionRequest request, CancellationToken cancellationToken = default)
    {
        await createSubmissionValidator.ValidateAndThrowAsync(request, cancellationToken);

        var task = await db.Tasks.FindAsync([request.TaskId], cancellationToken)
                   ?? throw new NotFoundException($"Task with ID {request.TaskId} not found.");

        await accessService.EnsureSubjectAllowedAsync(adminId, task.SubjectId, cancellationToken);

        await db.ExecuteSerializableAsync(async ct =>
        {
            var student = await db.Students
                .Where(s => s.Id == request.StudentId)
                .Select(s => new { s.Id, s.GroupId })
                .FirstOrDefaultAsync(ct)
                ?? throw new NotFoundException($"Student with ID {request.StudentId} not found.");

            var enrolled = student.GroupId is int groupId && await db.GroupSubjects
                .AnyAsync(gs => gs.GroupId == groupId && gs.SubjectId == task.SubjectId, ct);
            if (student.GroupId is int currentGroupId)
                await accessService.EnsureGroupAllowedAsync(adminId, currentGroupId, ct);
            if (!enrolled)
                throw new ConflictException(
                    "Student is not enrolled in this subject.",
                    "student.not_enrolled",
                    new Dictionary<string, object?> { ["studentId"] = request.StudentId, ["subjectId"] = task.SubjectId });

            var previous = audit?.Enabled == true
                ? await db.Submissions.AsNoTracking().Where(s => s.StudentId == request.StudentId && s.TaskId == request.TaskId)
                    .OrderByDescending(s => s.SubmittedAt).ThenByDescending(s => s.Id).FirstOrDefaultAsync(ct)
                : null;
            var submission = new Submission
            {
                StudentId = request.StudentId,
                TaskId = request.TaskId,
                Status = request.Status,
                Comment = request.Comment,
                AdminId = adminId,
                SubmittedAt = DateTime.UtcNow,
            };
            audit?.SetPreviousSubmission(submission, previous);
            db.Submissions.Add(submission);
            await db.SaveChangesAsync(ct);
        }, cancellationToken);

        cache.Invalidate(task.SubjectId);

        try
        {
            await resultsNotifier.ResultUpdatedAsync(
                task.SubjectId,
                new ResultUpdateDto(request.StudentId, request.TaskId, request.Status.ToString()),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Submission committed, but results notification failed for subject {SubjectId}.", task.SubjectId);
        }

        // Сдача могла открыть опрос «после N сдач» — клиент студента перечитает список (best-effort внутри).
        if (surveys is not null) await surveys.NotifySubmissionAsync(request.StudentId, task.SubjectId, cancellationToken);
    }

    /// <summary>Сколько времени после отметки её можно отменить без следа в истории.</summary>
    public static readonly TimeSpan UndoWindow = TimeSpan.FromMinutes(10);

    public async Task<SubmissionStatus> UndoLatestAsync(Guid adminId, Guid studentId, int taskId, CancellationToken cancellationToken = default)
    {
        var task = await db.Tasks.FindAsync([taskId], cancellationToken)
                   ?? throw new NotFoundException($"Task with ID {taskId} not found.");
        await accessService.EnsureSubjectAllowedAsync(adminId, task.SubjectId, cancellationToken);
        await accessService.EnsureStudentAllowedAsync(adminId, studentId, cancellationToken);

        var current = SubmissionStatus.NotSubmitted;
        await db.ExecuteSerializableAsync(async ct =>
        {
            var attempts = await db.Submissions.Where(s => s.StudentId == studentId && s.TaskId == taskId)
                .OrderByDescending(s => s.SubmittedAt).ThenByDescending(s => s.Id).Take(2).ToListAsync(ct);
            var latest = attempts.FirstOrDefault();
            if (latest is null || latest.AdminId != adminId || latest.SubmittedAt < DateTime.UtcNow - UndoWindow)
                throw new ConflictException("Only your own mark from the last few minutes can be undone.", "submission.undo_unavailable");
            db.Submissions.Remove(latest);
            await db.SaveChangesAsync(ct);
            current = attempts.Count > 1 ? attempts[1].Status : SubmissionStatus.NotSubmitted;
        }, cancellationToken);

        cache.Invalidate(task.SubjectId);
        try
        {
            await resultsNotifier.ResultUpdatedAsync(task.SubjectId,
                new ResultUpdateDto(studentId, taskId, current.ToString()), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Submission undo committed, but results notification failed for subject {SubjectId}.", task.SubjectId);
        }
        return current;
    }

    public async Task<BatchSubmissionResultDto> CreateBatchAsync(Guid adminId, BatchSubmissionRequest request, CancellationToken cancellationToken = default)
    {
        await new BatchSubmissionRequestValidator().ValidateAndThrowAsync(request, cancellationToken);
        await accessService.EnsureSubjectAllowedAsync(adminId, request.SubjectId, cancellationToken);

        // Повторы одной и той же ячейки сводим к последнему значению в запросе.
        var deduped = new Dictionary<(Guid StudentId, int TaskId), BatchSubmissionItem>();
        foreach (var item in request.Items)
            deduped[(item.StudentId, item.TaskId)] = item;

        var items = deduped.Values.ToList();
        var taskIds = items.Select(i => i.TaskId).Distinct().ToList();
        var studentIds = items.Select(i => i.StudentId).Distinct().ToList();

        var applied = new List<BatchSubmissionAppliedItem>();
        int skipped = 0;

        await db.ExecuteSerializableAsync(async ct =>
        {
            applied.Clear();
            skipped = 0;

            var validTaskIds = await db.Tasks.AsNoTracking()
                .Where(t => taskIds.Contains(t.Id) && t.SubjectId == request.SubjectId)
                .Select(t => t.Id)
                .ToListAsync(ct);
            if (validTaskIds.Count != taskIds.Count)
                throw new NotFoundException("One or more tasks were not found in this subject.");

            var students = await db.Students.AsNoTracking()
                .Where(s => studentIds.Contains(s.Id))
                .Select(s => new { s.Id, s.GroupId })
                .ToListAsync(ct);
            if (students.Count != studentIds.Count)
                throw new NotFoundException("One or more students were not found.");

            var groupIds = students.Where(s => s.GroupId.HasValue).Select(s => s.GroupId!.Value).Distinct().ToList();
            foreach (var groupId in groupIds)
                await accessService.EnsureGroupAllowedAsync(adminId, groupId, ct);

            var enrolledGroupIds = (await db.GroupSubjects.AsNoTracking()
                .Where(gs => gs.SubjectId == request.SubjectId && groupIds.Contains(gs.GroupId))
                .Select(gs => gs.GroupId)
                .ToListAsync(ct)).ToHashSet();
            foreach (var student in students)
            {
                if (student.GroupId is not int gid || !enrolledGroupIds.Contains(gid))
                {
                    throw new ConflictException(
                        "Student is not enrolled in this subject.",
                        "student.not_enrolled",
                        new Dictionary<string, object?> { ["studentId"] = student.Id, ["subjectId"] = request.SubjectId });
                }
            }

            var existing = await db.Submissions.AsNoTracking()
                .Where(s => studentIds.Contains(s.StudentId) && taskIds.Contains(s.TaskId))
                .OrderByDescending(s => s.SubmittedAt).ThenByDescending(s => s.Id)
                .ToListAsync(ct);
            var latestByKey = new Dictionary<(Guid StudentId, int TaskId), Submission>();
            foreach (var sub in existing)
                latestByKey.TryAdd((sub.StudentId, sub.TaskId), sub);

            var now = DateTime.UtcNow;
            foreach (var item in items)
            {
                latestByKey.TryGetValue((item.StudentId, item.TaskId), out var previous);
                if (previous is not null && previous.Status == item.Status)
                {
                    skipped++;
                    continue;
                }

                var submission = new Submission
                {
                    StudentId = item.StudentId,
                    TaskId = item.TaskId,
                    Status = item.Status,
                    Comment = item.Comment,
                    AdminId = adminId,
                    SubmittedAt = now,
                };
                if (audit?.Enabled == true)
                    audit.SetPreviousSubmission(submission, previous);
                db.Submissions.Add(submission);
                applied.Add(new BatchSubmissionAppliedItem(item.StudentId, item.TaskId, item.Status));
            }

            if (applied.Count > 0)
                await db.SaveChangesAsync(ct);
        }, cancellationToken);

        if (applied.Count > 0)
        {
            cache.Invalidate(request.SubjectId);

            try
            {
                foreach (var item in applied)
                {
                    await resultsNotifier.ResultUpdatedAsync(
                        request.SubjectId,
                        new ResultUpdateDto(item.StudentId, item.TaskId, item.Status.ToString()),
                        cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Batch submission committed, but results notification failed for subject {SubjectId}.", request.SubjectId);
            }

            if (surveys is not null)
            {
                foreach (var sid in applied.Select(a => a.StudentId).Distinct())
                    await surveys.NotifySubmissionAsync(sid, request.SubjectId, cancellationToken);
            }
        }

        return new BatchSubmissionResultDto(applied.Count, skipped, applied);
    }

    public async Task<BatchUndoSubmissionResultDto> UndoBatchAsync(Guid adminId, BatchUndoSubmissionRequest request, CancellationToken cancellationToken = default)
    {
        await new BatchUndoSubmissionRequestValidator().ValidateAndThrowAsync(request, cancellationToken);
        await accessService.EnsureSubjectAllowedAsync(adminId, request.SubjectId, cancellationToken);

        var keys = request.Items.Distinct().ToList();
        var taskIds = keys.Select(k => k.TaskId).Distinct().ToList();
        var studentIds = keys.Select(k => k.StudentId).Distinct().ToList();

        var undone = new List<BatchUndoItemResult>();
        int skipped = 0;

        await db.ExecuteSerializableAsync(async ct =>
        {
            undone.Clear();
            skipped = 0;

            var validTaskIds = await db.Tasks.AsNoTracking()
                .Where(t => taskIds.Contains(t.Id) && t.SubjectId == request.SubjectId)
                .Select(t => t.Id)
                .ToListAsync(ct);
            if (validTaskIds.Count != taskIds.Count)
                throw new NotFoundException("One or more tasks were not found in this subject.");

            var students = await db.Students.AsNoTracking()
                .Where(s => studentIds.Contains(s.Id))
                .Select(s => new { s.Id, s.GroupId })
                .ToListAsync(ct);
            if (students.Count != studentIds.Count)
                throw new NotFoundException("One or more students were not found.");

            foreach (var groupId in students.Where(s => s.GroupId.HasValue).Select(s => s.GroupId!.Value).Distinct())
                await accessService.EnsureGroupAllowedAsync(adminId, groupId, ct);

            var allAttempts = await db.Submissions
                .Where(s => studentIds.Contains(s.StudentId) && taskIds.Contains(s.TaskId))
                .OrderByDescending(s => s.SubmittedAt).ThenByDescending(s => s.Id)
                .ToListAsync(ct);

            var byKey = allAttempts.GroupBy(s => (s.StudentId, s.TaskId))
                .ToDictionary(g => g.Key, g => g.Take(2).ToList());
            var cutoff = DateTime.UtcNow - UndoWindow;

            foreach (var key in keys)
            {
                if (!byKey.TryGetValue((key.StudentId, key.TaskId), out var attempts) || attempts.Count == 0)
                {
                    skipped++;
                    continue;
                }

                var latest = attempts[0];
                if (latest.AdminId != adminId || latest.SubmittedAt < cutoff)
                {
                    skipped++;
                    continue;
                }

                db.Submissions.Remove(latest);
                var newStatus = attempts.Count > 1 ? attempts[1].Status : SubmissionStatus.NotSubmitted;
                undone.Add(new BatchUndoItemResult(key.StudentId, key.TaskId, newStatus));
            }

            if (undone.Count > 0)
                await db.SaveChangesAsync(ct);
        }, cancellationToken);

        if (undone.Count > 0)
        {
            cache.Invalidate(request.SubjectId);

            try
            {
                foreach (var item in undone)
                {
                    await resultsNotifier.ResultUpdatedAsync(
                        request.SubjectId,
                        new ResultUpdateDto(item.StudentId, item.TaskId, item.NewStatus.ToString()),
                        cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Batch undo committed, but results notification failed for subject {SubjectId}.", request.SubjectId);
            }
        }

        return new BatchUndoSubmissionResultDto(undone.Count, skipped, undone);
    }

    public async Task<Dictionary<int, List<SubmissionLogDto>>> GetSubjectLogsAsync(Guid adminId, Guid studentId, int subjectId,
        CancellationToken cancellationToken = default)
    {
        await accessService.EnsureSubjectAllowedAsync(adminId, subjectId, cancellationToken);
        var student = await db.Students
            .Where(s => s.Id == studentId)
            .Select(s => new { s.GroupId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Student with ID {studentId} not found.");
        if (student.GroupId is int groupId)
            await accessService.EnsureGroupAllowedAsync(adminId, groupId, cancellationToken);

        // Одним запросом вместо запроса на каждую задачу: окно студента открывает историю всех несданных задач.
        var rows = await db.Submissions
            .Where(s => s.StudentId == studentId && s.Task.SubjectId == subjectId)
            .OrderBy(s => s.SubmittedAt).ThenBy(s => s.Id)
            .Select(s => new
            {
                s.TaskId,
                Log = new SubmissionLogDto(
                    s.Status,
                    s.Comment,
                    s.SubmittedAt,
                    new AdminDto(s.Admin.Id, s.Admin.FirstName, s.Admin.LastName, s.Admin.Color, s.Admin.Letter)),
            })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.TaskId).ToDictionary(g => g.Key, g => g.Select(r => r.Log).ToList());
    }

    public async Task<List<SubmissionLogDto>> GetLogAsync(Guid adminId, Guid studentId, int taskId, CancellationToken cancellationToken = default)
    {
        var subjectId = await db.Tasks.Where(t => t.Id == taskId).Select(t => (int?)t.SubjectId).FirstOrDefaultAsync(cancellationToken)
                        ?? throw new NotFoundException($"Task with ID {taskId} not found.");
        await accessService.EnsureSubjectAllowedAsync(adminId, subjectId, cancellationToken);
        var student = await db.Students
            .Where(s => s.Id == studentId)
            .Select(s => new { s.GroupId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Student with ID {studentId} not found.");
        if (student.GroupId is int groupId)
            await accessService.EnsureGroupAllowedAsync(adminId, groupId, cancellationToken);

        var log = await db.Submissions
            .Where(s => s.TaskId == taskId && s.StudentId == studentId)
            .OrderBy(s => s.SubmittedAt)
            .Select(s => new SubmissionLogDto(
                s.Status,
                s.Comment,
                s.SubmittedAt,
                new AdminDto(s.Admin.Id, s.Admin.FirstName, s.Admin.LastName, s.Admin.Color, s.Admin.Letter)))
            .ToListAsync(cancellationToken);

        if (log.Count == 0)
            throw new NotFoundException($"No submissions of task {taskId} found for student {studentId}.");

        return log;
    }
}

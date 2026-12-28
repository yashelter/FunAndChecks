using FluentValidation;
using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Application.Grades;

public class GradeService(
    IApplicationDbContext db,
    IAdminAccessService accessService,
    IResultsCacheService cache,
    IResultsNotifier resultsNotifier,
    IValidator<CreateGradeComponentRequest> createComponentValidator,
    IValidator<UpdateGradeComponentRequest> updateComponentValidator,
    IValidator<SetGradeRequest> setGradeValidator,
    ILogger<GradeService> logger)
    : IGradeService
{
    public Task<List<GradeComponentDto>> GetComponentsAsync(int subjectId, CancellationToken cancellationToken = default) =>
        db.GradeComponents
            .Where(c => c.SubjectId == subjectId)
            .OrderBy(c => c.Name)
            .Select(c => new GradeComponentDto(c.Id, c.SubjectId, c.Name, c.MinPoints, c.MaxPoints))
            .ToListAsync(cancellationToken);

    public async Task<GradeComponentDto> CreateComponentAsync(Guid adminId, int subjectId, CreateGradeComponentRequest request, CancellationToken cancellationToken = default)
    {
        await createComponentValidator.ValidateAndThrowAsync(request, cancellationToken);

        if (!await db.Subjects.AnyAsync(s => s.Id == subjectId, cancellationToken))
            throw new NotFoundException($"Subject with ID {subjectId} not found.");

        await accessService.EnsureSubjectAllowedAsync(adminId, subjectId, cancellationToken);

        var component = new GradeComponent
        {
            Name = request.Name,
            MinPoints = request.MinPoints,
            MaxPoints = request.MaxPoints,
            SubjectId = subjectId,
        };
        db.GradeComponents.Add(component);
        await db.SaveChangesAsync(cancellationToken);

        cache.Invalidate(subjectId);
        return new GradeComponentDto(component.Id, component.SubjectId, component.Name, component.MinPoints, component.MaxPoints);
    }

    public async Task<GradeComponentDto> UpdateComponentAsync(Guid adminId, int componentId, UpdateGradeComponentRequest request, CancellationToken cancellationToken = default)
    {
        await updateComponentValidator.ValidateAndThrowAsync(request, cancellationToken);

        GradeComponent component = null!;
        await db.ExecuteSerializableAsync(async ct =>
        {
            component = await db.GradeComponents.FindAsync([componentId], ct)
                ?? throw new NotFoundException($"Grade component with ID {componentId} not found.");
            await accessService.EnsureSubjectAllowedAsync(adminId, component.SubjectId, ct);
            if (await db.StudentGrades.AnyAsync(g => g.GradeComponentId == componentId &&
                !g.IsAbsent && (g.Points < request.MinPoints || g.Points > request.MaxPoints), ct))
            {
                throw new ConflictException("Existing grades exceed the proposed range.", "grade.range_conflict");
            }
            component.Name = request.Name;
            component.MinPoints = request.MinPoints;
            component.MaxPoints = request.MaxPoints;
            await db.SaveChangesAsync(ct);
        }, cancellationToken);

        cache.Invalidate(component.SubjectId);
        return new GradeComponentDto(component.Id, component.SubjectId, component.Name, component.MinPoints, component.MaxPoints);
    }

    public async Task DeleteComponentAsync(Guid adminId, int componentId, CancellationToken cancellationToken = default)
    {
        var component = await db.GradeComponents.FindAsync([componentId], cancellationToken)
                        ?? throw new NotFoundException($"Grade component with ID {componentId} not found.");

        await accessService.EnsureSubjectAllowedAsync(adminId, component.SubjectId, cancellationToken);

        db.GradeComponents.Remove(component);
        await db.SaveChangesAsync(cancellationToken);

        cache.Invalidate(component.SubjectId);
    }

    public async Task SetGradeAsync(Guid adminId, int componentId, Guid studentId, SetGradeRequest request, CancellationToken cancellationToken = default)
    {
        await setGradeValidator.ValidateAndThrowAsync(request, cancellationToken);

        var component = await db.GradeComponents.FindAsync([componentId], cancellationToken)
                        ?? throw new NotFoundException($"Grade component with ID {componentId} not found.");

        await accessService.EnsureSubjectAllowedAsync(adminId, component.SubjectId, cancellationToken);

        await db.ExecuteSerializableAsync(async ct =>
        {
            GradeComponent current = await db.GradeComponents.AsNoTracking().SingleAsync(c => c.Id == componentId, ct);
            if (!request.IsAbsent && (request.Points < current.MinPoints || request.Points > current.MaxPoints))
            {
                throw new ConflictException($"Points must be between {current.MinPoints} and {current.MaxPoints}.");
            }
            var student = await db.Students
                .Where(s => s.Id == studentId)
                .Select(s => new { s.Id, s.GroupId })
                .FirstOrDefaultAsync(ct)
                ?? throw new NotFoundException($"Student with ID {studentId} not found.");

            var enrolled = student.GroupId is int groupId && await db.GroupSubjects
                .AnyAsync(gs => gs.GroupId == groupId && gs.SubjectId == component.SubjectId, ct);
            if (student.GroupId is int currentGroupId)
                await accessService.EnsureGroupAllowedAsync(adminId, currentGroupId, ct);
            if (!enrolled)
                throw new ConflictException(
                    "Student is not enrolled in this subject.",
                    "student.not_enrolled",
                    new Dictionary<string, object?> { ["studentId"] = studentId, ["subjectId"] = component.SubjectId });

            var grade = await db.StudentGrades
                .FirstOrDefaultAsync(g => g.GradeComponentId == componentId && g.StudentId == studentId, ct);
            if (grade is null)
            {
                grade = new StudentGrade { GradeComponentId = componentId, StudentId = studentId };
                db.StudentGrades.Add(grade);
            }

            grade.IsAbsent = request.IsAbsent;
            grade.Points = request.IsAbsent ? 0 : request.Points;
            grade.Comment = request.Comment;
            grade.AdminId = adminId;
            grade.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }, cancellationToken);

        cache.Invalidate(component.SubjectId);
        try
        {
            await resultsNotifier.GradeUpdatedAsync(
                component.SubjectId,
                new GradeUpdateDto(studentId, componentId, request.IsAbsent ? 0 : request.Points, IsAbsent: request.IsAbsent),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Grade committed, but results notification failed for subject {SubjectId}.", component.SubjectId);
        }
    }

    public async Task DeleteGradeAsync(Guid adminId, int componentId, Guid studentId, CancellationToken cancellationToken = default)
    {
        var grade = await db.StudentGrades
            .Include(g => g.GradeComponent)
            .FirstOrDefaultAsync(g => g.GradeComponentId == componentId && g.StudentId == studentId, cancellationToken)
            ?? throw new NotFoundException("Grade not found.");

        await accessService.EnsureSubjectAllowedAsync(adminId, grade.GradeComponent.SubjectId, cancellationToken);
        await accessService.EnsureStudentAllowedAsync(adminId, studentId, cancellationToken);

        var subjectId = grade.GradeComponent.SubjectId;
        db.StudentGrades.Remove(grade);
        await db.SaveChangesAsync(cancellationToken);

        cache.Invalidate(subjectId);
        try
        {
            await resultsNotifier.GradeUpdatedAsync(
                subjectId,
                new GradeUpdateDto(studentId, componentId, 0, Removed: true),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Grade deleted, but results notification failed for subject {SubjectId}.", subjectId);
        }
    }

    public async Task<List<StudentGradeDto>> GetStudentGradesAsync(Guid adminId, Guid studentId, int subjectId, CancellationToken cancellationToken = default)
    {
        await accessService.EnsureSubjectAllowedAsync(adminId, subjectId, cancellationToken);
        var student = await db.Students
            .Where(s => s.Id == studentId)
            .Select(s => new { s.GroupId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Student with ID {studentId} not found.");
        if (student.GroupId is int currentGroupId)
            await accessService.EnsureGroupAllowedAsync(adminId, currentGroupId, cancellationToken);

        // Тот же критерий, что и при выставлении баллов: без зачисления чтение тоже запрещено.
        if (student.GroupId is int enrolledGroupId &&
            !await db.GroupSubjects.AnyAsync(gs => gs.GroupId == enrolledGroupId && gs.SubjectId == subjectId, cancellationToken))
            throw new ConflictException(
                "Student is not enrolled in this subject.",
                "student.not_enrolled",
                new Dictionary<string, object?> { ["studentId"] = studentId, ["subjectId"] = subjectId });

        return await db.GradeComponents
            .Where(c => c.SubjectId == subjectId)
            .OrderBy(c => c.Name)
            .Select(c => new
            {
                Component = c,
                Grade = c.Grades.FirstOrDefault(g => g.StudentId == studentId),
            })
            .Where(x => x.Grade != null)
            .Select(x => new StudentGradeDto(
                x.Component.Id,
                x.Component.Name,
                studentId,
                x.Grade!.Points,
                x.Component.MinPoints,
                x.Component.MaxPoints,
                x.Grade.Comment,
                x.Grade.UpdatedAt,
                x.Grade.IsAbsent))
            .ToListAsync(cancellationToken);
    }
}

using FluentValidation;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Profiles;
using FunAndChecks.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace FunAndChecks.Application.Admins;

public sealed class ReviewerIconService(IApplicationDbContext db, IProfileMediaProcessor processor,
    IValidator<SetReviewerIconRequest> validator)
{
    private const int ICON_SIZE = 256;
    private const string STILL_MODE = "Still";

    public async Task<IReadOnlyList<ReviewerIconDto>> GetAllAsync(CancellationToken cancellationToken) =>
        await db.ReviewerIcons.AsNoTracking()
            .Select(icon => new ReviewerIconDto(icon.AdminId, icon.Id))
            .ToListAsync(cancellationToken);

    public async Task<MediaFileDto> GetFileAsync(Guid iconId, CancellationToken cancellationToken) =>
        await db.ReviewerIcons.AsNoTracking().Where(icon => icon.Id == iconId)
            .Select(icon => new MediaFileDto(icon.Data, icon.ContentType)).SingleOrDefaultAsync(cancellationToken)
        ?? throw new NotFoundException("Reviewer icon not found.", "media.not_found");

    public async Task<ReviewerIconDto> SetAsync(Guid actorId, Guid adminId, SetReviewerIconRequest request,
        CancellationToken cancellationToken)
    {
        await validator.ValidateAndThrowAsync(request, cancellationToken);

        if (!await db.Admins.AnyAsync(admin => admin.Id == adminId, cancellationToken))
        {
            throw new NotFoundException($"Admin with ID {adminId} not found.");
        }

        MediaRenderRequest crop = request.Media! with { Mode = STILL_MODE };
        await using IProfileMediaRenderLease lease = await processor.RenderAsync(actorId, request.MediaSessionId,
            crop, ICON_SIZE, cancellationToken);
        Guid iconId = Guid.NewGuid();
        await db.ExecuteSerializableAsync(async token =>
        {
            ReviewerIcon? icon = await db.ReviewerIcons.FindAsync([adminId], token);
            if (icon is null)
            {
                icon = new ReviewerIcon { AdminId = adminId };
                db.ReviewerIcons.Add(icon);
            }

            icon.Id = iconId;
            icon.Data = lease.Media.Data;
            icon.ContentType = lease.Media.ContentType;
            await db.SaveChangesAsync(token);
        }, cancellationToken);
        await lease.CommitAsync(cancellationToken);
        return new ReviewerIconDto(adminId, iconId);
    }

    public async Task RemoveAsync(Guid adminId, CancellationToken cancellationToken)
    {
        await db.ReviewerIcons.Where(icon => icon.AdminId == adminId).ExecuteDeleteAsync(cancellationToken);
    }
}

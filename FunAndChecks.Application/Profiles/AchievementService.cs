using FunAndChecks.Application.Common;
using FunAndChecks.Application.Admins.Interfaces;
using FluentValidation;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Domain.Constants;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Application.Notifications;
using Microsoft.EntityFrameworkCore;

namespace FunAndChecks.Application.Profiles;

public sealed partial class AchievementService(IApplicationDbContext db, IIdentityService identity, IProfileMediaProcessor processor,
    IValidator<UpsertAchievementRequest> validator, IAdminPermissionService permissions, INotificationService? notifications = null,
    IResultsCacheService? resultsCache = null) : IAchievementService
{
    public async Task<string> GetEffectsStylesheetAsync(CancellationToken ct = default)
    {
        var styles = await db.AchievementDefinitions.AsNoTracking()
            .Where(a => a.CompiledCss != null && a.CompiledCss != "")
            .OrderBy(a => a.Id).Select(a => new { a.Id, a.CompiledCss }).ToListAsync(ct);
        if (styles.Count == 0) return "";
        var ids = styles.Select(s => s.Id).ToList();
        var media = await db.ProfileMediaAssets.AsNoTracking()
            .Where(m => m.AchievementDefinitionId.HasValue && ids.Contains(m.AchievementDefinitionId.Value))
            .Select(m => new { AchievementId = m.AchievementDefinitionId!.Value, m.Slot, m.Id, m.ContentType })
            .ToListAsync(ct);
        var pictures = media.ToLookup(m => m.AchievementId);
        var css = new System.Text.StringBuilder();
        foreach (var style in styles)
        {
            css.Append(EffectCssGenerator.ImageVariables(Scope(style.Id),
                pictures[style.Id].Select(m => (m.Slot, m.Id, IsVideo(m.ContentType)))));
            css.Append(style.CompiledCss).Append('\n');
        }
        return css.ToString();
    }

    public async Task<EffectPreviewDto> PreviewEffectsAsync(Guid adminId, EffectPreviewRequest request, CancellationToken ct = default)
    {
        await EnsureAdminAsync(adminId, false, ct);
        var result = EffectCssGenerator.Build(PreviewScope, request.Effects, request.CustomCss);
        if (!result.Ok) return new("", result.Errors);
        var media = request.AchievementId is int id
            ? await db.ProfileMediaAssets.AsNoTracking().Where(m => m.AchievementDefinitionId == id)
                .Select(m => new { m.Slot, m.Id, m.ContentType }).ToListAsync(ct)
            : [];
        return new(EffectCssGenerator.ImageVariables(PreviewScope, media.Select(m => (m.Slot, m.Id, IsVideo(m.ContentType)))) + result.Css, []);
    }

    public async Task<AchievementEditDto> GetForEditAsync(Guid adminId, int id, CancellationToken ct = default)
    {
        await EnsureAdminAsync(adminId, false, ct);
        var achievement = await GetByIdAsync(id, ct);
        var media = await db.ProfileMediaAssets.AsNoTracking().Where(m => m.AchievementDefinitionId == id)
            .Select(m => new { m.Slot, Media = new MediaAssetDto(m.Id, m.ContentType, m.Width, m.Height, m.DurationSeconds, m.IsAnimated, m.PosterData.Length > 0) })
            .ToListAsync(ct);
        return new(achievement, media.ToDictionary(m => m.Slot.ToString().ToLowerInvariant(), m => m.Media));
    }

    public async Task<MediaAssetDto> SetMediaAsync(Guid adminId, int id, AchievementMediaSlot slot,
        SetAchievementMediaRequest request, CancellationToken ct = default)
    {
        await EnsureAdminAsync(adminId, true, ct);
        if (!Enum.IsDefined(slot) || request.MediaSessionId == Guid.Empty || request.Media is null)
            throw new ValidationException("Choose a picture slot, a media session and its edit settings.");
        await RequireDefinitionAsync(id, ct);
        var (width, height) = SlotSize(slot);
        await using var lease = await processor.RenderAsync(adminId, request.MediaSessionId, request.Media, width, height, ct);
        var assetId = Guid.NewGuid();
        await db.ExecuteSerializableAsync(async token =>
        {
            await EnsureAdminAsync(adminId, true, token);
            var definition = await RequireDefinitionAsync(id, token);
            var previous = await db.ProfileMediaAssets.Where(a => a.AchievementDefinitionId == id && a.Slot == slot).ToListAsync(token);
            db.ProfileMediaAssets.RemoveRange(previous);
            // The slot is unique per achievement: free it before the new picture takes it.
            await db.SaveChangesAsync(token);
            var asset = ProfileService.FromProcessed(assetId, lease.Media);
            asset.AchievementDefinitionId = id;
            asset.Slot = slot;
            db.ProfileMediaAssets.Add(asset);
            definition.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(token);
        }, ct);
        await lease.CommitAsync(ct);
        // The badge is shown in cached results tables of everyone who wears the achievement.
        if (slot == AchievementMediaSlot.Badge) resultsCache?.Clear();
        return ProfileService.Metadata(assetId, lease.Media);
    }

    public async Task RemoveMediaAsync(Guid adminId, int id, AchievementMediaSlot slot, CancellationToken ct = default)
    {
        await db.ExecuteSerializableAsync(async token =>
        {
            await EnsureAdminAsync(adminId, true, token);
            await RequireDefinitionAsync(id, token);
            var previous = await db.ProfileMediaAssets.Where(a => a.AchievementDefinitionId == id && a.Slot == slot).ToListAsync(token);
            db.ProfileMediaAssets.RemoveRange(previous);
            await db.SaveChangesAsync(token);
        }, ct);
        if (slot == AchievementMediaSlot.Badge) resultsCache?.Clear();
    }

    public async Task<MediaFileDto> GetPublicMediaAsync(Guid mediaId, bool poster, CancellationToken ct = default)
    {
        var file = await db.ProfileMediaAssets.AsNoTracking()
            .Where(a => a.Id == mediaId && a.AchievementDefinitionId != null)
            .Select(a => new MediaFileDto(poster ? a.PosterData : a.Data, poster ? a.PosterContentType : a.ContentType))
            .SingleOrDefaultAsync(ct);
        return file ?? throw new NotFoundException("Media not found.", "media.not_found");
    }

    internal const string PreviewScope = "preview";

    private static string Scope(int id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsVideo(string contentType) => contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Rendered size of each picture. Only the banner is not square.</summary>
    internal static (int Width, int Height) SlotSize(AchievementMediaSlot slot) => slot switch
    {
        AchievementMediaSlot.Banner => (1600, 400),
        AchievementMediaSlot.Pattern or AchievementMediaSlot.Decor => (256, 256),
        _ => (512, 512)
    };

    public async Task<AchievementPageDto> GetAsync(string? query, int page, int pageSize, bool includeArchived,
        string? sort = null, Guid? viewerId = null, int previewCount = 0, CancellationToken ct = default)
    {
        ProfileValidation.Page(page, pageSize);
        int clampedPreview = Math.Clamp(previewCount, 0, 10);
        var definitions = db.AchievementDefinitions.AsNoTracking().Where(a => includeArchived || !a.IsArchived);
        var term = query?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(term))
            definitions = definitions.Where(a => a.Name.ToLower().Contains(term) || a.Description.ToLower().Contains(term));
        var count = await definitions.CountAsync(ct);
        IOrderedQueryable<AchievementDefinition> ordered = (sort?.Trim().ToLowerInvariant()) switch
        {
            "popular" => definitions.OrderBy(a => a.IsArchived)
                .ThenByDescending(a => db.AchievementAwards.Count(aw => aw.AchievementId == a.Id && aw.RevokedAtUtc == null))
                .ThenBy(a => a.Name).ThenBy(a => a.Id),
            "rare" => definitions.OrderBy(a => a.IsArchived)
                .ThenBy(a => db.AchievementAwards.Count(aw => aw.AchievementId == a.Id && aw.RevokedAtUtc == null))
                .ThenBy(a => a.Name).ThenBy(a => a.Id),
            "mine" when viewerId.HasValue => definitions.OrderBy(a => a.IsArchived)
                .ThenByDescending(a => db.AchievementAwards.Any(aw => aw.AchievementId == a.Id && aw.UserId == viewerId.Value && aw.RevokedAtUtc == null))
                .ThenByDescending(a => db.AchievementAwards.Count(aw => aw.AchievementId == a.Id && aw.RevokedAtUtc == null))
                .ThenBy(a => a.Name).ThenBy(a => a.Id),
            _ => definitions.OrderBy(a => a.IsArchived).ThenBy(a => a.Name).ThenBy(a => a.Id)
        };
        var entries = await ordered.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var items = await ToDtosAsync(entries, viewerId, clampedPreview, ct);
        int totalStudents = await db.Students.AsNoTracking()
            .CountAsync(s => s.IsActive && !db.Admins.Any(a => a.Id == s.Id), ct);
        return new(items, count, page, pageSize, totalStudents);
    }

    public async Task<AchievementDto> GetByIdAsync(int id, CancellationToken ct = default) =>
        (await ToDtosAsync([await RequireDefinitionAsync(id, ct)], ct))[0];

    public async Task<AchievementRecipientPageDto> GetRecipientsAsync(int id, int page, int pageSize, CancellationToken ct = default)
    {
        ProfileValidation.Page(page, pageSize);
        await RequireDefinitionAsync(id, ct);
        var awards = db.AchievementAwards.AsNoTracking().Where(a => a.AchievementId == id && a.RevokedAtUtc == null);
        var count = await awards.CountAsync(ct);
        var entries = await awards.OrderByDescending(a => a.GrantedAtUtc).ThenByDescending(a => a.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var accounts = await identity.GetProfileAccountsAsync(entries.Select(a => a.UserId), ct);
        var items = new List<AchievementRecipientDto>();
        foreach (var award in entries)
        {
            if (accounts.TryGetValue(award.UserId, out var account))
                items.Add(new(award.UserId, account.FullName, account.GroupName, account.IsAdmin, award.Id, award.GrantedAtUtc));
        }
        return new(items, count, page, pageSize);
    }

    public async Task<AchievementDto> CreateAsync(Guid adminId, UpsertAchievementRequest request, CancellationToken ct = default)
    {
        await EnsureAdminAsync(adminId, true, ct);
        if (request.DraftId is Guid replayId && replayId != Guid.Empty)
        {
            int? existingId = await FindCreatedDraftAsync(adminId, replayId, ct);
            if (existingId.HasValue)
            {
                return await GetByIdAsync(existingId.Value, ct);
            }
        }

        await validator.ValidateAndThrowAsync(request, ct);
        IReadOnlyDictionary<AchievementMediaSlot, Guid> slots = ValidateDraftSlots(request);
        ProfileAccountInfo account = await RequireAccountAsync(adminId, ct);
        await using IProfileMediaRenderLease? lease = request.MediaSessionId.HasValue
            ? await processor.RenderAsync(adminId, request.MediaSessionId.Value, request.Media!, 512, ct) : null;
        int id = 0;
        try
        {
            await db.ExecuteSerializableAsync(async token =>
            {
                await EnsureAdminAsync(adminId, true, token);
                AchievementDraft? draft = null;
                if (request.DraftId is Guid draftId)
                {
                    int? existingId = await FindCreatedDraftAsync(adminId, draftId, token);
                    if (existingId.HasValue)
                    {
                        id = existingId.Value;
                        return;
                    }
                    draft = await FindDraftAsync(adminId, draftId, token);
                }

                IReadOnlyList<AchievementDraftMedia> staged = await ResolveDraftSlotsAsync(draft, slots, token);
                AchievementDefinition definition = new()
                {
                    Name = request.Name!.Trim(), Description = request.Description?.Trim() ?? "",
                    ActiveByDefault = request.ActiveByDefault,
                    CreatedByUserId = adminId, CreatedByName = account.FullName,
                    CreatedFromDraftId = request.DraftId,
                    CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
                };
                db.AchievementDefinitions.Add(definition);
                await db.SaveChangesAsync(token);
                id = definition.Id;
                ApplyEffects(definition, request);

                if (lease is not null)
                {
                    ProfileMediaAsset asset = ProfileService.FromProcessed(Guid.NewGuid(), lease.Media);
                    asset.AchievementDefinitionId = id;
                    db.ProfileMediaAssets.Add(asset);
                }

                foreach (AchievementDraftMedia media in staged)
                {
                    db.ProfileMediaAssets.Add(new ProfileMediaAsset
                    {
                        Id = media.Id, AchievementDefinitionId = id, Slot = media.Slot,
                        Data = media.Data, ContentType = media.ContentType,
                        PosterData = media.PosterData, PosterContentType = media.PosterContentType,
                        Width = media.Width, Height = media.Height,
                        DurationSeconds = media.DurationSeconds, IsAnimated = media.IsAnimated
                    });
                }

                if (draft is not null)
                {
                    db.AchievementDrafts.Remove(draft);
                }
                await db.SaveChangesAsync(token);
            }, ct);
        }
        catch (DbUpdateException ex) when (request.DraftId.HasValue && DatabaseErrors.IsUniqueViolation(ex))
        {
            int? existingId = await FindCreatedDraftAsync(adminId, request.DraftId.Value, ct);
            if (!existingId.HasValue)
            {
                throw;
            }
            id = existingId.Value;
        }
        if (lease is not null)
        {
            await lease.CommitAsync(ct);
        }
        return await GetByIdAsync(id, ct);
    }

    public async Task<AchievementDto> UpdateAsync(Guid adminId, int id, UpsertAchievementRequest request, CancellationToken ct = default)
    {
        await EnsureAdminAsync(adminId, true, ct);
        if (request.DraftId.HasValue || request.DraftSlots is not null)
        {
            throw new ValidationException("Draft media is only supported when creating an achievement.");
        }
        await validator.ValidateAndThrowAsync(request, ct);
        await RequireDefinitionAsync(id, ct);
        await using var lease = request.MediaSessionId.HasValue
            ? await processor.RenderAsync(adminId, request.MediaSessionId.Value, request.Media!, 512, ct) : null;
        var badgeChanged = false;
        await db.ExecuteSerializableAsync(async token =>
        {
            await EnsureAdminAsync(adminId, true, token);
            var definition = await RequireDefinitionAsync(id, token);
            badgeChanged = definition.Name != request.Name!.Trim() || lease is not null || request.RemoveImage
                || definition.ActiveByDefault != request.ActiveByDefault;
            ApplyEffects(definition, request);
            definition.Name = request.Name!.Trim();
            definition.Description = request.Description?.Trim() ?? "";
            definition.UpdatedAtUtc = DateTime.UtcNow;
            if (lease is not null || request.RemoveImage)
            {
                var previous = await db.ProfileMediaAssets.Where(a => a.AchievementDefinitionId == id && a.Slot == FunAndChecks.Domain.Enums.AchievementMediaSlot.Badge).ToListAsync(token);
                db.ProfileMediaAssets.RemoveRange(previous);
                await db.SaveChangesAsync(token);
                if (lease is not null)
                {
                    var asset = ProfileService.FromProcessed(Guid.NewGuid(), lease.Media);
                    asset.AchievementDefinitionId = id;
                    db.ProfileMediaAssets.Add(asset);
                }
            }
            await db.SaveChangesAsync(token);
        }, ct);
        if (lease is not null) await lease.CommitAsync(ct);
        // Название, значок и «активно по умолчанию» видны в таблицах результатов всех, кто носит это достижение.
        if (badgeChanged) resultsCache?.Clear();
        return await GetByIdAsync(id, ct);
    }

    public async Task ArchiveAsync(Guid adminId, int id, bool archived, CancellationToken ct = default) =>
        await db.ExecuteSerializableAsync(async token =>
        {
            await EnsureAdminAsync(adminId, true, token);
            var definition = await RequireDefinitionAsync(id, token);
            definition.IsArchived = archived;
            definition.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(token);
        }, ct);

    public async Task<AchievementAwardDto> GrantAsync(Guid adminId, int id, GrantAchievementRequest request, CancellationToken ct = default)
    {
        AchievementAward? award = null;
        try
        {
            await db.ExecuteSerializableAsync(async token =>
            {
                await EnsureAdminAsync(adminId, false, token);
                if (request.UserId == adminId)
                {
                    await permissions.EnsureAsync(adminId, AdminPermissions.GRANT_SELF, token);
                }

                var definition = await RequireDefinitionAsync(id, token);
                if (definition.IsArchived) throw new ConflictException("Archived achievements cannot be awarded.", "achievement.archived");
                await RequireAccountAsync(request.UserId, token);
                var issuer = await RequireAccountAsync(adminId, token);
                if (await db.AchievementAwards.AnyAsync(a => a.AchievementId == id && a.UserId == request.UserId && a.RevokedAtUtc == null, token))
                    throw DuplicateAward();
                award = new AchievementAward
                {
                    AchievementId = id, UserId = request.UserId, IssuedByUserId = adminId,
                    IssuedByName = issuer.FullName, GrantedAtUtc = DateTime.UtcNow
                };
                db.AchievementAwards.Add(award);
                await db.SaveChangesAsync(token);
            }, ct);
        }
        catch (DbUpdateException ex) when (DatabaseErrors.IsUniqueViolation(ex)) { throw DuplicateAward(); }
        var awardedDefinition = await RequireDefinitionAsync(id, ct);
        var image = await ProfileService.MediaMetadata(db.ProfileMediaAssets.Where(a => a.AchievementDefinitionId == id && a.Slot == FunAndChecks.Domain.Enums.AchievementMediaSlot.Badge))
            .SingleOrDefaultAsync(ct);
        await ProfileService.InvalidateResultsAsync(db, resultsCache, request.UserId, ct);
        if (notifications is not null)
            await notifications.NotifyAsync([request.UserId], new(NotificationType.AchievementGranted, awardedDefinition.Name,
                award!.IssuedByName, "profile"), ct);
        return new(award!.Id, id, awardedDefinition.Name, awardedDefinition.Description, image,
            award.GrantedAtUtc, award.IssuedByUserId, award.IssuedByName, false, true);
    }

    public async Task RevokeAsync(Guid adminId, int awardId, CancellationToken ct = default)
    {
        Guid? affectedUserId = null;
        try
        {
            await db.ExecuteSerializableAsync(async token =>
            {
                await EnsureAdminAsync(adminId, false, token);
                var award = await db.AchievementAwards.SingleOrDefaultAsync(a => a.Id == awardId, token)
                    ?? throw new NotFoundException("Award not found.", "achievement.award_not_found");
                if (award.IssuedByUserId != adminId)
                {
                    await permissions.EnsureAsync(adminId, AdminPermissions.REVOKE_OTHERS, token);
                }
                if (award.RevokedAtUtc.HasValue) return;
                var actor = await RequireAccountAsync(adminId, token);
                award.RevokedAtUtc = DateTime.UtcNow;
                award.RevokedByUserId = adminId;
                award.RevokedByName = actor.FullName;
                award.Version = Guid.NewGuid();
                List<UserProfile> profiles = await db.UserProfiles.Where(p => p.ActiveAwardId == awardId).ToListAsync(token);
                foreach (UserProfile profile in profiles)
                {
                    profile.ActiveAwardId = null;
                }
                await db.SaveChangesAsync(token);
                affectedUserId = award.UserId;
            }, ct);
        }
        catch (DbUpdateConcurrencyException) { throw new ConflictException("Award changed. Refresh and try again.", "achievement.changed"); }
        if (affectedUserId is Guid userId) await ProfileService.InvalidateResultsAsync(db, resultsCache, userId, ct);
    }

    public async Task<AchievementRecipientAccountPageDto> SearchRecipientsAsync(Guid adminId, string? query, int page,
        int pageSize, CancellationToken ct = default)
    {
        await EnsureAdminAsync(adminId, false, ct);
        ProfileValidation.Page(page, pageSize);
        return await identity.SearchAchievementRecipientsAsync(query, page, pageSize, ct);
    }

    private async Task EnsureAdminAsync(Guid adminId, bool catalogWrite, CancellationToken ct)
    {
        if (catalogWrite)
        {
            await permissions.EnsureAsync(adminId, AdminPermissions.ACHIEVEMENT_CATALOG, ct);
            return;
        }

        IReadOnlyCollection<string> roles = await identity.GetCurrentRolesAsync(adminId, ct);
        if (!roles.Contains(Roles.Admin) && !roles.Contains(Roles.SuperAdmin))
        {
            throw new ForbiddenException("You do not have permission to manage achievements.");
        }
    }

    private async Task<ProfileAccountInfo> RequireAccountAsync(Guid userId, CancellationToken ct) =>
        await identity.GetProfileAccountAsync(userId, ct) ?? throw new NotFoundException("Profile not found.", "profile.not_found");

    private async Task<AchievementDefinition> RequireDefinitionAsync(int id, CancellationToken ct) =>
        await db.AchievementDefinitions.SingleOrDefaultAsync(a => a.Id == id, ct) ??
            throw new NotFoundException("Achievement not found.", "achievement.not_found");

    private async Task<List<AchievementDto>> ToDtosAsync(IReadOnlyList<AchievementDefinition> definitions, CancellationToken ct) =>
        await ToDtosAsync(definitions, null, 0, ct);

    private async Task<List<AchievementDto>> ToDtosAsync(IReadOnlyList<AchievementDefinition> definitions,
        Guid? viewerId, int previewCount, CancellationToken ct)
    {
        if (definitions.Count == 0) return [];
        var ids = definitions.Select(d => d.Id).ToArray();
        var images = await db.ProfileMediaAssets.AsNoTracking().Where(a => a.Slot == AchievementMediaSlot.Badge && a.AchievementDefinitionId.HasValue && ids.Contains(a.AchievementDefinitionId.Value))
            .Select(a => new { AchievementId = a.AchievementDefinitionId!.Value,
                Image = new MediaAssetDto(a.Id, a.ContentType, a.Width, a.Height, a.DurationSeconds, a.IsAnimated, a.PosterData.Length > 0) })
            .ToDictionaryAsync(a => a.AchievementId, a => a.Image, ct);

        Dictionary<int, int> counts;
        Dictionary<int, IReadOnlyList<AchievementRecipientPreviewDto>>? previews = null;
        if (previewCount > 0)
        {
            var awards = await db.AchievementAwards.AsNoTracking()
                .Where(a => ids.Contains(a.AchievementId) && a.RevokedAtUtc == null)
                .OrderByDescending(a => a.GrantedAtUtc).ThenByDescending(a => a.Id)
                .Select(a => new { a.AchievementId, a.UserId })
                .ToListAsync(ct);
            var grouped = awards.GroupBy(a => a.AchievementId).ToList();
            counts = grouped.ToDictionary(g => g.Key, g => g.Count());
            var previewUserIdsByAchievement = grouped.ToDictionary(g => g.Key, g => g.Select(x => x.UserId).Distinct().Take(previewCount).ToList());
            var accounts = await identity.GetProfileAccountsAsync(previewUserIdsByAchievement.Values.SelectMany(x => x), ct);
            previews = previewUserIdsByAchievement.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<AchievementRecipientPreviewDto>)pair.Value
                    .Where(accounts.ContainsKey)
                    .Select(uid =>
                    {
                        var acc = accounts[uid];
                        return new AchievementRecipientPreviewDto(acc.UserId, acc.FullName, acc.GroupName, acc.IsAdmin);
                    }).ToList());
        }
        else
        {
            counts = await db.AchievementAwards.AsNoTracking().Where(a => ids.Contains(a.AchievementId) && a.RevokedAtUtc == null)
                .GroupBy(a => a.AchievementId).Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.Count, ct);
        }

        Dictionary<int, int>? myAwards = null;
        int? effectiveActiveAwardId = null;
        if (viewerId.HasValue)
        {
            var viewerAwards = await db.AchievementAwards.AsNoTracking()
                .Where(a => a.UserId == viewerId.Value && a.RevokedAtUtc == null)
                .OrderByDescending(a => a.GrantedAtUtc).ThenByDescending(a => a.Id)
                .Select(a => new { a.Id, a.AchievementId, a.Achievement.ActiveByDefault })
                .ToListAsync(ct);
            if (viewerAwards.Count > 0)
            {
                int? chosenAwardId = await db.UserProfiles.AsNoTracking()
                    .Where(p => p.UserId == viewerId.Value)
                    .Select(p => p.ActiveAwardId)
                    .SingleOrDefaultAsync(ct);
                effectiveActiveAwardId = viewerAwards.FirstOrDefault(a => a.Id == chosenAwardId)?.Id
                    ?? viewerAwards.FirstOrDefault(a => a.ActiveByDefault)?.Id;
                myAwards = viewerAwards.GroupBy(a => a.AchievementId).ToDictionary(g => g.Key, g => g.First().Id);
            }
        }

        return definitions.Select(d =>
        {
            int? myAwardId = myAwards is not null && myAwards.TryGetValue(d.Id, out var aid) ? aid : null;
            bool isActiveForMe = myAwardId.HasValue && myAwardId == effectiveActiveAwardId;
            return new AchievementDto(d.Id, d.Name, d.Description, images.GetValueOrDefault(d.Id),
                d.IsArchived, counts.GetValueOrDefault(d.Id), d.CreatedAtUtc, d.ActiveByDefault,
                AchievementEffects.Parse(d.EffectsJson), d.CustomCss,
                HasEffects: !string.IsNullOrWhiteSpace(d.CompiledCss),
                MyAwardId: myAwardId,
                IsActiveForMe: isActiveForMe,
                PreviewRecipients: previews?.GetValueOrDefault(d.Id));
        }).ToList();
    }

    private static ConflictException DuplicateAward() => new("This user already has the achievement.", "achievement.already_awarded");

    private static void ApplyEffects(AchievementDefinition definition, UpsertAchievementRequest request)
    {
        EffectCssResult result = EffectCssGenerator.Build(
            definition.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), request.Effects, request.CustomCss);
        if (!result.Ok)
        {
            throw new ValidationException(result.Errors.Select(error => new FluentValidation.Results.ValidationFailure(
                nameof(request.CustomCss), $"Строка {error.Line}. {error.Message}") { ErrorCode = "achievement.effects_invalid" }));
        }
        definition.ActiveByDefault = request.ActiveByDefault;
        definition.EffectsJson = request.Effects?.ToJson();
        definition.CustomCss = request.CustomCss;
        definition.CompiledCss = result.Css;
        definition.EffectsVersion++;
    }

}

using FunAndChecks.Application.Profiles;
using FunAndChecks.Common;
using FunAndChecks.Domain.Constants;
using FunAndChecks.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace FunAndChecks.Controllers;

[ApiController]
[Authorize]
public class AchievementsController(IAchievementService achievements) : ControllerBase
{
    private const string DRAFT_MEDIA_ROUTE = "api/admin/achievements/drafts/{draftId:guid}/media/{slot}";

    [HttpPut(DRAFT_MEDIA_ROUTE)]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    [EnableRateLimiting(RateLimitPolicies.MediaProcessing)]
    public async Task<ActionResult<MediaAssetDto>> StageDraftMediaAsync(Guid draftId, AchievementMediaSlot slot,
        SetAchievementMediaRequest request, CancellationToken ct) =>
        Ok(await achievements.StageDraftMediaAsync(User.GetUserId(), draftId, slot, request, ct));

    [HttpGet(DRAFT_MEDIA_ROUTE)]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    public async Task<IActionResult> GetDraftMediaAsync(Guid draftId, AchievementMediaSlot slot,
        [FromQuery] bool poster = true, [FromQuery] Guid? uploadId = null, CancellationToken ct = default)
    {
        MediaFileDto media = await achievements.GetDraftMediaAsync(User.GetUserId(), draftId, slot, poster, uploadId, ct);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(media.Data, media.ContentType);
    }

    [HttpDelete(DRAFT_MEDIA_ROUTE)]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    public async Task<IActionResult> RemoveDraftMediaAsync(Guid draftId, AchievementMediaSlot slot, CancellationToken ct)
    {
        await achievements.RemoveDraftMediaAsync(User.GetUserId(), draftId, slot, ct);
        return NoContent();
    }

    [HttpGet("api/achievements/effects.css")]
    [AllowAnonymous]
    public async Task<IActionResult> Effects(CancellationToken ct)
    {
        string css = await achievements.GetEffectsStylesheetAsync(ct);
        string etag = "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(css))) + "\"";
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "no-cache";
        if (Request.Headers.IfNoneMatch.Any(value => value == etag))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }
        return Content(css, "text/css", System.Text.Encoding.UTF8);
    }

    [HttpPost("api/admin/achievements/effects/preview")]
    [Authorize(Roles = Roles.Admin + "," + Roles.SuperAdmin)]
    public async Task<ActionResult<EffectPreviewDto>> Preview(EffectPreviewRequest request, CancellationToken ct) =>
        Ok(await achievements.PreviewEffectsAsync(User.GetUserId(), request, ct));

    /// <summary>Картинки достижений открыты так же, как сами достижения: их показывает публичная таблица результатов.</summary>
    [HttpGet("api/achievements/media/{mediaId:guid}")]
    [AllowAnonymous]
    public async Task<IActionResult> Media(Guid mediaId, [FromQuery] bool poster, CancellationToken ct)
    {
        var media = await achievements.GetPublicMediaAsync(mediaId, poster, ct);
        // Заменённая картинка получает новый id, поэтому файл по адресу не меняется никогда.
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(media.Data, media.ContentType, enableRangeProcessing: true);
    }

    [HttpGet("api/admin/achievements/{id:int}")]
    [Authorize(Roles = Roles.Admin + "," + Roles.SuperAdmin)]
    public async Task<ActionResult<AchievementEditDto>> GetForEdit(int id, CancellationToken ct) =>
        Ok(await achievements.GetForEditAsync(User.GetUserId(), id, ct));

    [HttpPut("api/admin/achievements/{id:int}/media/{slot}")]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    public async Task<ActionResult<MediaAssetDto>> SetMedia(int id, FunAndChecks.Domain.Enums.AchievementMediaSlot slot,
        SetAchievementMediaRequest request, CancellationToken ct) =>
        Ok(await achievements.SetMediaAsync(User.GetUserId(), id, slot, request, ct));

    [HttpDelete("api/admin/achievements/{id:int}/media/{slot}")]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    public async Task<IActionResult> RemoveMedia(int id, FunAndChecks.Domain.Enums.AchievementMediaSlot slot, CancellationToken ct)
    {
        await achievements.RemoveMediaAsync(User.GetUserId(), id, slot, ct);
        return NoContent();
    }

    [HttpGet("api/achievements")]
    public async Task<ActionResult<AchievementPageDto>> Get([FromQuery] string? query,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 24, [FromQuery] bool includeArchived = false,
        [FromQuery] string? sort = null, [FromQuery] int previewCount = 0,
        CancellationToken ct = default) =>
        Ok(await achievements.GetAsync(query, page, pageSize, includeArchived, sort, User.GetUserId(), previewCount, ct));

    [HttpGet("api/achievements/{id:int}")]
    // Бейджи видны и на публичной странице /results: диалог ачивки открывается без входа.
    [AllowAnonymous]
    public async Task<ActionResult<AchievementDto>> GetOne(int id, CancellationToken ct) =>
        Ok(await achievements.GetByIdAsync(id, ct));

    [HttpGet("api/achievements/{id:int}/recipients")]
    public async Task<ActionResult<AchievementRecipientPageDto>> Recipients(int id, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25, CancellationToken ct = default) =>
        Ok(await achievements.GetRecipientsAsync(id, page, pageSize, ct));

    [HttpPost("api/admin/achievements")]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    public async Task<ActionResult<AchievementDto>> Create(UpsertAchievementRequest request, CancellationToken ct)
    {
        var result = await achievements.CreateAsync(User.GetUserId(), request, ct);
        return CreatedAtAction(nameof(GetOne), new { id = result.Id }, result);
    }

    [HttpPut("api/admin/achievements/{id:int}")]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    public async Task<ActionResult<AchievementDto>> Update(int id, UpsertAchievementRequest request, CancellationToken ct) =>
        Ok(await achievements.UpdateAsync(User.GetUserId(), id, request, ct));

    [HttpPut("api/admin/achievements/{id:int}/archive")]
    [Authorize(Policy = AdminPermissions.ACHIEVEMENT_CATALOG)]
    public async Task<IActionResult> Archive(int id, ArchiveAchievementRequest request, CancellationToken ct)
    {
        await achievements.ArchiveAsync(User.GetUserId(), id, request.Archived, ct);
        return NoContent();
    }

    [HttpPost("api/admin/achievements/{id:int}/awards")]
    [Authorize(Roles = Roles.Admin + "," + Roles.SuperAdmin)]
    public async Task<ActionResult<AchievementAwardDto>> Grant(int id, GrantAchievementRequest request, CancellationToken ct) =>
        Ok(await achievements.GrantAsync(User.GetUserId(), id, request, ct));

    [HttpPost("api/admin/achievement-awards/{awardId:int}/revoke")]
    [Authorize(Roles = Roles.Admin + "," + Roles.SuperAdmin)]
    public async Task<IActionResult> Revoke(int awardId, CancellationToken ct)
    {
        await achievements.RevokeAsync(User.GetUserId(), awardId, ct);
        return NoContent();
    }

    [HttpGet("api/admin/achievement-recipients")]
    [Authorize(Roles = Roles.Admin + "," + Roles.SuperAdmin)]
    public async Task<ActionResult<AchievementRecipientAccountPageDto>> SearchRecipients([FromQuery] string? query,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default) =>
        Ok(await achievements.SearchRecipientsAsync(User.GetUserId(), query, page, pageSize, ct));
}

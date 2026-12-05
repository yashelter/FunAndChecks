using FunAndChecks.Application.Admins;
using FunAndChecks.Application.Profiles;
using FunAndChecks.Common;
using FunAndChecks.Domain.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace FunAndChecks.Controllers;

[ApiController]
public sealed class ReviewerIconsController(ReviewerIconService icons) : ControllerBase
{
    private const string ICON_ROUTE = "api/results/reviewer-icons";
    private const string ADMIN_ICON_ROUTE = "api/admins/{adminId:guid}/reviewer-icon";

    [HttpGet(ICON_ROUTE)]
    [Authorize(Roles = Roles.Admin + "," + Roles.SuperAdmin + "," + Roles.Student)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<IReadOnlyList<ReviewerIconDto>>> GetAllAsync(CancellationToken cancellationToken) =>
        Ok(await icons.GetAllAsync(cancellationToken));

    [HttpGet(ICON_ROUTE + "/{iconId:guid}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetFileAsync(Guid iconId, CancellationToken cancellationToken)
    {
        MediaFileDto media = await icons.GetFileAsync(iconId, cancellationToken);
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(media.Data, media.ContentType);
    }

    [HttpPut(ADMIN_ICON_ROUTE)]
    [Authorize(Policy = AuthorizationPolicies.SuperAdmin)]
    [EnableRateLimiting(RateLimitPolicies.MediaProcessing)]
    public async Task<ActionResult<ReviewerIconDto>> SetAsync(Guid adminId, SetReviewerIconRequest request,
        CancellationToken cancellationToken) =>
        Ok(await icons.SetAsync(User.GetUserId(), adminId, request, cancellationToken));

    [HttpDelete(ADMIN_ICON_ROUTE)]
    [Authorize(Policy = AuthorizationPolicies.SuperAdmin)]
    public async Task<IActionResult> RemoveAsync(Guid adminId, CancellationToken cancellationToken)
    {
        await icons.RemoveAsync(adminId, cancellationToken);
        return NoContent();
    }
}

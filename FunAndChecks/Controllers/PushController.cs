using FunAndChecks.Application.Notifications;
using FunAndChecks.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FunAndChecks.Controllers;

[ApiController]
[Authorize]
[Route("api/me/push")]
public class PushController(IPushSubscriptionService push) : ControllerBase
{
    [HttpGet("config")]
    [ProducesResponseType(typeof(PushConfigDto), StatusCodes.Status200OK)]
    public ActionResult<PushConfigDto> GetConfig() => Ok(push.GetConfig());

    [HttpPost("subscribe")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Subscribe(PushSubscribeRequest request, CancellationToken ct)
    {
        var userAgent = Request.Headers.UserAgent.ToString();
        await push.SubscribeAsync(User.GetUserId(), request, userAgent, ct);
        return NoContent();
    }

    [HttpPost("unsubscribe")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Unsubscribe(PushUnsubscribeRequest request, CancellationToken ct)
    {
        await push.UnsubscribeAsync(User.GetUserId(), request.Endpoint, ct);
        return NoContent();
    }
}

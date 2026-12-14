using FunAndChecks.Application.Slots;
using FunAndChecks.Common;
using FunAndChecks.Domain.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FunAndChecks.Controllers;

/// <summary>Управление пулами записи по слотам, списком допущенных, сессиями и живой очередью.</summary>
[ApiController]
[Route("api/admin/slots")]
[Authorize(Policy = AdminPermissions.SLOTS_MANAGE)]
public class SlotsAdminController(
    ISlotPoolService pools,
    ISlotSessionService sessions) : ControllerBase
{
    [HttpGet("pools")]
    public async Task<ActionResult<List<SlotPoolSummaryDto>>> ListPools(
        [FromQuery] bool archive = false,
        [FromQuery] int? subjectId = null,
        CancellationToken ct = default) =>
        Ok(await pools.ListPoolsAsync(User.GetUserId(), archive, subjectId, ct));

    [HttpPost("pools")]
    public async Task<ActionResult<SlotPoolDetailsDto>> CreatePool(
        [FromBody] SaveSlotPoolRequest request,
        CancellationToken ct = default)
    {
        var created = await pools.CreatePoolAsync(User.GetUserId(), request, ct);
        return CreatedAtAction(nameof(GetPool), new { poolId = created.Id }, created);
    }

    [HttpGet("pools/{poolId:int}")]
    public async Task<ActionResult<SlotPoolDetailsDto>> GetPool(int poolId, CancellationToken ct = default) =>
        Ok(await pools.GetPoolAsync(User.GetUserId(), poolId, ct));

    [HttpPut("pools/{poolId:int}")]
    public async Task<ActionResult<SlotPoolDetailsDto>> UpdatePool(
        int poolId,
        [FromBody] SaveSlotPoolRequest request,
        CancellationToken ct = default) =>
        Ok(await pools.UpdatePoolAsync(User.GetUserId(), poolId, request, ct));

    [HttpPost("pools/{poolId:int}/archive")]
    public async Task<IActionResult> ArchivePool(
        int poolId,
        [FromQuery] bool archived = true,
        CancellationToken ct = default)
    {
        await pools.ArchivePoolAsync(User.GetUserId(), poolId, archived, ct);
        return NoContent();
    }

    [HttpDelete("pools/{poolId:int}")]
    public async Task<IActionResult> DeletePool(int poolId, CancellationToken ct = default)
    {
        await pools.DeletePoolAsync(User.GetUserId(), poolId, ct);
        return NoContent();
    }

    [HttpGet("pools/{poolId:int}/members")]
    public async Task<ActionResult<List<SlotPoolMemberDto>>> GetMembers(int poolId, CancellationToken ct = default) =>
        Ok(await pools.GetMembersAsync(User.GetUserId(), poolId, ct));

    [HttpGet("pools/{poolId:int}/candidates")]
    public async Task<ActionResult<List<SlotPoolCandidateDto>>> GetCandidates(int poolId, CancellationToken ct = default) =>
        Ok(await pools.GetCandidatesAsync(User.GetUserId(), poolId, ct));

    [HttpPost("pools/{poolId:int}/members/bulk")]
    public async Task<ActionResult<BulkAddSlotPoolMembersResultDto>> AddMembers(
        int poolId,
        [FromBody] BulkAddSlotPoolMembersRequest request,
        CancellationToken ct = default) =>
        Ok(await pools.AddMembersAsync(User.GetUserId(), poolId, request, ct));

    [HttpPatch("pools/{poolId:int}/members/{studentId:guid}")]
    public async Task<IActionResult> UpdateMember(
        int poolId,
        Guid studentId,
        [FromBody] UpdateSlotPoolMemberRequest request,
        CancellationToken ct = default)
    {
        await pools.UpdateMemberAsync(User.GetUserId(), poolId, studentId, request, ct);
        return NoContent();
    }

    [HttpDelete("pools/{poolId:int}/members/{studentId:guid}")]
    public async Task<IActionResult> RemoveMember(
        int poolId,
        Guid studentId,
        [FromQuery] bool cancelActiveBooking = true,
        CancellationToken ct = default)
    {
        await pools.RemoveMemberAsync(User.GetUserId(), poolId, studentId, cancelActiveBooking, ct);
        return NoContent();
    }

    [HttpPost("pools/{poolId:int}/sessions")]
    public async Task<ActionResult<SlotSessionDetailsDto>> CreateSession(
        int poolId,
        [FromBody] CreateSlotSessionRequest request,
        CancellationToken ct = default)
    {
        var created = await sessions.CreateSessionAsync(User.GetUserId(), poolId, request, ct);
        return CreatedAtAction(nameof(GetSession), new { sessionId = created.Id }, created);
    }

    [HttpGet("sessions/{sessionId:int}")]
    public async Task<ActionResult<SlotSessionDetailsDto>> GetSession(int sessionId, CancellationToken ct = default) =>
        Ok(await sessions.GetSessionAsync(User.GetUserId(), sessionId, ct));

    [HttpPut("sessions/{sessionId:int}")]
    public async Task<ActionResult<SlotSessionDetailsDto>> UpdateSession(
        int sessionId,
        [FromBody] UpdateSlotSessionRequest request,
        CancellationToken ct = default) =>
        Ok(await sessions.UpdateSessionAsync(User.GetUserId(), sessionId, request, ct));

    [HttpPost("sessions/{sessionId:int}/slots/extend")]
    public async Task<ActionResult<SlotSessionDetailsDto>> ExtendSession(
        int sessionId,
        [FromBody] ExtendSlotSessionRequest request,
        CancellationToken ct = default) =>
        Ok(await sessions.ExtendSessionAsync(User.GetUserId(), sessionId, request, ct));

    [HttpPatch("sessions/{sessionId:int}/slots/{slotId:int}")]
    public async Task<IActionResult> UpdateTimeSlot(
        int sessionId,
        int slotId,
        [FromBody] UpdateTimeSlotRequest request,
        CancellationToken ct = default)
    {
        await sessions.UpdateTimeSlotAsync(User.GetUserId(), sessionId, slotId, request, ct);
        return NoContent();
    }

    [HttpPost("sessions/{sessionId:int}/archive")]
    public async Task<IActionResult> ArchiveSession(int sessionId, CancellationToken ct = default)
    {
        await sessions.ArchiveSessionAsync(User.GetUserId(), sessionId, ct);
        return NoContent();
    }

    [HttpDelete("sessions/{sessionId:int}")]
    public async Task<IActionResult> DeleteSession(int sessionId, CancellationToken ct = default)
    {
        await sessions.DeleteSessionAsync(User.GetUserId(), sessionId, ct);
        return NoContent();
    }

    [HttpPost("sessions/{sessionId:int}/bookings/{bookingId:int}/status")]
    public async Task<ActionResult<SlotBookingDto>> UpdateBookingStatus(
        int sessionId,
        int bookingId,
        [FromBody] UpdateSlotBookingStatusRequest request,
        CancellationToken ct = default) =>
        Ok(await sessions.UpdateBookingStatusAsync(User.GetUserId(), sessionId, bookingId, request, ct));

    [HttpPost("sessions/{sessionId:int}/call-next")]
    public async Task<ActionResult<SlotBookingDto>> CallNext(
        int sessionId,
        [FromBody] CallNextSlotRequest? request = null,
        CancellationToken ct = default) =>
        Ok(await sessions.CallNextAsync(User.GetUserId(), sessionId, request, ct));

    [HttpPost("sessions/{sessionId:int}/manual-book")]
    public async Task<ActionResult<SlotBookingDto>> ManualBook(
        int sessionId,
        [FromBody] ManualBookSlotRequest request,
        CancellationToken ct = default) =>
        Ok(await sessions.ManualBookAsync(User.GetUserId(), sessionId, request, ct));
}

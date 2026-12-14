using FunAndChecks.Application.Slots;
using FunAndChecks.Common;
using FunAndChecks.Domain.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FunAndChecks.Controllers;

/// <summary>Самозапись студентов по слотам, перенос и живой статус.</summary>
[ApiController]
[Route("api/me/slots")]
[Authorize(Roles = Roles.Student)]
public class SlotsStudentController(IStudentSlotService studentSlots) : ControllerBase
{
    [HttpGet("visibility")]
    public async Task<ActionResult<StudentSlotsVisibilityDto>> GetVisibility(CancellationToken ct = default) =>
        Ok(await studentSlots.GetVisibilityAsync(User.GetUserId(), ct));

    [HttpGet("pools")]
    public async Task<ActionResult<List<StudentSlotPoolDto>>> GetPools(CancellationToken ct = default) =>
        Ok(await studentSlots.GetMyPoolsAsync(User.GetUserId(), ct));

    [HttpGet("sessions/{sessionId:int}")]
    public async Task<ActionResult<SlotSessionDetailsDto>> GetSession(int sessionId, CancellationToken ct = default) =>
        Ok(await studentSlots.GetSessionAsync(User.GetUserId(), sessionId, ct));

    [HttpPost("slots/{timeSlotId:int}/book")]
    public async Task<ActionResult<StudentActiveBookingSummaryDto>> BookSlot(int timeSlotId, CancellationToken ct = default) =>
        Ok(await studentSlots.BookSlotAsync(User.GetUserId(), timeSlotId, ct));

    [HttpPost("bookings/{bookingId:int}/move")]
    public async Task<ActionResult<StudentActiveBookingSummaryDto>> MoveBooking(
        int bookingId,
        [FromBody] MoveSlotBookingRequest request,
        CancellationToken ct = default) =>
        Ok(await studentSlots.MoveBookingAsync(User.GetUserId(), bookingId, request, ct));

    [HttpDelete("bookings/{bookingId:int}")]
    public async Task<IActionResult> CancelBooking(int bookingId, CancellationToken ct = default)
    {
        await studentSlots.CancelBookingAsync(User.GetUserId(), bookingId, ct);
        return NoContent();
    }
}

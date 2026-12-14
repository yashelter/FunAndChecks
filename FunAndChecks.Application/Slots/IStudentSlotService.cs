namespace FunAndChecks.Application.Slots;

public interface IStudentSlotService
{
    Task<StudentSlotsVisibilityDto> GetVisibilityAsync(Guid studentId, CancellationToken ct = default);
    Task<List<StudentSlotPoolDto>> GetMyPoolsAsync(Guid studentId, CancellationToken ct = default);
    Task<SlotSessionDetailsDto> GetSessionAsync(Guid studentId, int sessionId, CancellationToken ct = default);
    Task<StudentActiveBookingSummaryDto> BookSlotAsync(Guid studentId, int timeSlotId, CancellationToken ct = default);
    Task<StudentActiveBookingSummaryDto> MoveBookingAsync(Guid studentId, int bookingId, MoveSlotBookingRequest request, CancellationToken ct = default);
    Task CancelBookingAsync(Guid studentId, int bookingId, CancellationToken ct = default);
    Task EnsureSessionVisibleToStudentAsync(Guid studentId, int sessionId, CancellationToken ct = default);
}

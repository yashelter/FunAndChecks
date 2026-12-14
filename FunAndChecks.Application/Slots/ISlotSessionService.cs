namespace FunAndChecks.Application.Slots;

public interface ISlotSessionService
{
    Task<SlotSessionDetailsDto> CreateSessionAsync(Guid adminId, int poolId, CreateSlotSessionRequest request, CancellationToken ct = default);
    Task<SlotSessionDetailsDto> GetSessionAsync(Guid adminId, int sessionId, CancellationToken ct = default);
    Task<SlotSessionDetailsDto> UpdateSessionAsync(Guid adminId, int sessionId, UpdateSlotSessionRequest request, CancellationToken ct = default);
    Task<SlotSessionDetailsDto> ExtendSessionAsync(Guid adminId, int sessionId, ExtendSlotSessionRequest request, CancellationToken ct = default);
    Task UpdateTimeSlotAsync(Guid adminId, int sessionId, int slotId, UpdateTimeSlotRequest request, CancellationToken ct = default);
    Task ArchiveSessionAsync(Guid adminId, int sessionId, CancellationToken ct = default);
    Task DeleteSessionAsync(Guid adminId, int sessionId, CancellationToken ct = default);

    Task<SlotBookingDto> UpdateBookingStatusAsync(Guid adminId, int sessionId, int bookingId, UpdateSlotBookingStatusRequest request, CancellationToken ct = default);
    Task<SlotBookingDto> CallNextAsync(Guid adminId, int sessionId, CallNextSlotRequest? request = null, CancellationToken ct = default);
    Task<SlotBookingDto> ManualBookAsync(Guid adminId, int sessionId, ManualBookSlotRequest request, CancellationToken ct = default);
    Task EnsureSessionAllowedAsync(Guid adminId, int sessionId, CancellationToken ct = default);
}

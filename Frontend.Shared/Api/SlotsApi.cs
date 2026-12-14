using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;

namespace Frontend.Shared.Api;

public class SlotsApi(HttpClient http, IStringLocalizer<AppStrings> loc) : ApiClientBase(http, loc)
{
    // --- Admin: Pools ---
    public Task<List<SlotPoolSummaryDto>> ListPoolsAsync(bool archive = false, int? subjectId = null)
    {
        var query = $"api/admin/slots/pools?archive={archive.ToString().ToLowerInvariant()}";
        if (subjectId is int sid) query += $"&subjectId={sid}";
        return GetAsync<List<SlotPoolSummaryDto>>(query);
    }

    public Task<SlotPoolDetailsDto> GetPoolAsync(int poolId) =>
        GetAsync<SlotPoolDetailsDto>($"api/admin/slots/pools/{poolId}");

    public Task<SlotPoolDetailsDto> CreatePoolAsync(SaveSlotPoolRequest request) =>
        PostAsync<SlotPoolDetailsDto>("api/admin/slots/pools", request);

    public Task<SlotPoolDetailsDto> UpdatePoolAsync(int poolId, SaveSlotPoolRequest request) =>
        PutAsync<SlotPoolDetailsDto>($"api/admin/slots/pools/{poolId}", request);

    public Task ArchivePoolAsync(int poolId, bool archived = true) =>
        PostAsync($"api/admin/slots/pools/{poolId}/archive?archived={archived.ToString().ToLowerInvariant()}");

    public Task DeletePoolAsync(int poolId) =>
        DeleteAsync($"api/admin/slots/pools/{poolId}");

    // --- Admin: Members ---
    public Task<List<SlotPoolMemberDto>> GetMembersAsync(int poolId) =>
        GetAsync<List<SlotPoolMemberDto>>($"api/admin/slots/pools/{poolId}/members");

    public Task<List<SlotPoolCandidateDto>> GetCandidatesAsync(int poolId) =>
        GetAsync<List<SlotPoolCandidateDto>>($"api/admin/slots/pools/{poolId}/candidates");

    public Task<BulkAddSlotPoolMembersResultDto> AddMembersAsync(int poolId, BulkAddSlotPoolMembersRequest request) =>
        PostAsync<BulkAddSlotPoolMembersResultDto>($"api/admin/slots/pools/{poolId}/members/bulk", request);

    public Task UpdateMemberAsync(int poolId, Guid studentId, UpdateSlotPoolMemberRequest request) =>
        PatchAsync($"api/admin/slots/pools/{poolId}/members/{studentId}", request);

    public Task RemoveMemberAsync(int poolId, Guid studentId, bool cancelActiveBooking = true) =>
        DeleteAsync($"api/admin/slots/pools/{poolId}/members/{studentId}?cancelActiveBooking={cancelActiveBooking.ToString().ToLowerInvariant()}");

    // --- Admin: Sessions & Live Queue ---
    public Task<SlotSessionDetailsDto> CreateSessionAsync(int poolId, CreateSlotSessionRequest request) =>
        PostAsync<SlotSessionDetailsDto>($"api/admin/slots/pools/{poolId}/sessions", request);

    public Task<SlotSessionDetailsDto> GetSessionAsync(int sessionId) =>
        GetAsync<SlotSessionDetailsDto>($"api/admin/slots/sessions/{sessionId}");

    public Task<SlotSessionDetailsDto> UpdateSessionAsync(int sessionId, UpdateSlotSessionRequest request) =>
        PutAsync<SlotSessionDetailsDto>($"api/admin/slots/sessions/{sessionId}", request);

    public Task<SlotSessionDetailsDto> ExtendSessionAsync(int sessionId, ExtendSlotSessionRequest request) =>
        PostAsync<SlotSessionDetailsDto>($"api/admin/slots/sessions/{sessionId}/slots/extend", request);

    public Task UpdateTimeSlotAsync(int sessionId, int slotId, UpdateTimeSlotRequest request) =>
        PatchAsync($"api/admin/slots/sessions/{sessionId}/slots/{slotId}", request);

    public Task ArchiveSessionAsync(int sessionId) =>
        PostAsync($"api/admin/slots/sessions/{sessionId}/archive");

    public Task DeleteSessionAsync(int sessionId) =>
        DeleteAsync($"api/admin/slots/sessions/{sessionId}");

    public Task<SlotBookingDto> UpdateBookingStatusAsync(int sessionId, int bookingId, SlotBookingStatus status) =>
        PostAsync<SlotBookingDto>($"api/admin/slots/sessions/{sessionId}/bookings/{bookingId}/status",
            new UpdateSlotBookingStatusRequest(status));

    public Task<SlotBookingDto> CallNextAsync(int sessionId, List<string>? groups = null) =>
        PostAsync<SlotBookingDto>($"api/admin/slots/sessions/{sessionId}/call-next",
            new CallNextSlotRequest(groups));

    public Task<SlotBookingDto> ManualBookAsync(int sessionId, int timeSlotId, Guid studentId) =>
        PostAsync<SlotBookingDto>($"api/admin/slots/sessions/{sessionId}/manual-book",
            new ManualBookSlotRequest(timeSlotId, studentId));

    // --- Student ---
    public Task<StudentSlotsVisibilityDto> GetVisibilityAsync() =>
        GetAsync<StudentSlotsVisibilityDto>("api/me/slots/visibility");

    public Task<List<StudentSlotPoolDto>> GetMyPoolsAsync() =>
        GetAsync<List<StudentSlotPoolDto>>("api/me/slots/pools");

    public Task<SlotSessionDetailsDto> GetStudentSessionAsync(int sessionId) =>
        GetAsync<SlotSessionDetailsDto>($"api/me/slots/sessions/{sessionId}");

    public Task<StudentActiveBookingSummaryDto> BookSlotAsync(int timeSlotId) =>
        PostAsync<StudentActiveBookingSummaryDto>($"api/me/slots/slots/{timeSlotId}/book", new { });

    public Task<StudentActiveBookingSummaryDto> MoveBookingAsync(int bookingId, int targetTimeSlotId) =>
        PostAsync<StudentActiveBookingSummaryDto>($"api/me/slots/bookings/{bookingId}/move",
            new MoveSlotBookingRequest(targetTimeSlotId));

    public Task CancelBookingAsync(int bookingId) =>
        DeleteAsync($"api/me/slots/bookings/{bookingId}");
}

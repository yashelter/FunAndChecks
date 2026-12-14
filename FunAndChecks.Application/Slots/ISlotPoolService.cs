namespace FunAndChecks.Application.Slots;

public interface ISlotPoolService
{
    Task<List<SlotPoolSummaryDto>> ListPoolsAsync(Guid adminId, bool archive = false, int? subjectId = null, CancellationToken ct = default);
    Task<SlotPoolDetailsDto> GetPoolAsync(Guid adminId, int poolId, CancellationToken ct = default);
    Task<SlotPoolDetailsDto> CreatePoolAsync(Guid adminId, SaveSlotPoolRequest request, CancellationToken ct = default);
    Task<SlotPoolDetailsDto> UpdatePoolAsync(Guid adminId, int poolId, SaveSlotPoolRequest request, CancellationToken ct = default);
    Task ArchivePoolAsync(Guid adminId, int poolId, bool archived, CancellationToken ct = default);
    Task DeletePoolAsync(Guid adminId, int poolId, CancellationToken ct = default);

    Task<List<SlotPoolMemberDto>> GetMembersAsync(Guid adminId, int poolId, CancellationToken ct = default);
    Task<List<SlotPoolCandidateDto>> GetCandidatesAsync(Guid adminId, int poolId, CancellationToken ct = default);
    Task<BulkAddSlotPoolMembersResultDto> AddMembersAsync(Guid adminId, int poolId, BulkAddSlotPoolMembersRequest request, CancellationToken ct = default);
    Task UpdateMemberAsync(Guid adminId, int poolId, Guid studentId, UpdateSlotPoolMemberRequest request, CancellationToken ct = default);
    Task RemoveMemberAsync(Guid adminId, int poolId, Guid studentId, bool cancelActiveBooking = true, CancellationToken ct = default);
    Task EnsurePoolAllowedAsync(Guid adminId, int poolId, CancellationToken ct = default);
}

using FunAndChecks.Application.Profiles;
using FunAndChecks.Domain.Enums;

namespace FunAndChecks.Application.Slots;

public record SlotRequiredTaskDto(int TaskId, string Name, int MaxPoints);

public record SlotPoolSummaryDto(
    int Id,
    string Name,
    string? Description,
    int SubjectId,
    string SubjectName,
    bool IsRegistrationOpen,
    DateTime? RegistrationOpensAtUtc,
    DateTime? RegistrationClosesAtUtc,
    double? MinPoints,
    int? CooldownMinutes,
    int RequiredTasksCount,
    SlotRepeatPolicy RepeatPolicy,
    int? MaxAttempts,
    int ChangeFreezeMinutes,
    DateTime CreatedAtUtc,
    DateTime? ArchivedAtUtc,
    int MembersCount,
    int ActiveBookingsCount,
    int ActiveSessionsCount,
    int TotalSessionsCount);

public record SlotSessionSummaryDto(
    int Id,
    int SlotPoolId,
    string Name,
    string? Location,
    DateTime StartsAtUtc,
    DateTime EndsAtUtc,
    DateTime AutoEndsAtUtc,
    int SlotDurationMinutes,
    int BreakMinutes,
    int DefaultCapacity,
    DateTime? ArchivedAtUtc,
    bool IsEnded,
    int TotalSlots,
    int TotalCapacity,
    int ActiveBookingsCount,
    int CheckingCount,
    int FinishedCount);

public record SlotPoolDetailsDto(
    int Id,
    string Name,
    string? Description,
    int SubjectId,
    string SubjectName,
    bool IsRegistrationOpen,
    DateTime? RegistrationOpensAtUtc,
    DateTime? RegistrationClosesAtUtc,
    double? MinPoints,
    int? CooldownMinutes,
    SlotRepeatPolicy RepeatPolicy,
    int? MaxAttempts,
    int ChangeFreezeMinutes,
    DateTime CreatedAtUtc,
    DateTime? ArchivedAtUtc,
    List<SlotRequiredTaskDto> RequiredTasks,
    List<SlotSessionSummaryDto> Sessions,
    int MembersCount,
    int ActiveBookingsCount);

public record SaveSlotPoolRequest(
    string Name,
    string? Description,
    int SubjectId,
    bool IsRegistrationOpen,
    DateTime? RegistrationOpensAtUtc,
    DateTime? RegistrationClosesAtUtc,
    double? MinPoints,
    int? CooldownMinutes,
    SlotRepeatPolicy RepeatPolicy,
    int? MaxAttempts,
    int ChangeFreezeMinutes,
    List<int>? RequiredTaskIds);

public record SlotPoolMemberDto(
    Guid StudentId,
    string FirstName,
    string LastName,
    string GroupName,
    int? GroupId,
    string? StudentColor,
    ActiveAchievementDto? ActiveAchievement,
    DateTime AddedAtUtc,
    DateTime? CustomUnlockAtUtc,
    bool BypassConditions,
    string? Note,
    bool CanManage,
    StudentEligibilityDto Eligibility,
    StudentActiveBookingSummaryDto? ActiveBooking,
    int CompletedAttempts,
    int SkippedAttempts);

public record SlotPoolCandidateDto(
    Guid StudentId,
    string FirstName,
    string LastName,
    int GroupId,
    string GroupName,
    int TotalPoints,
    bool MeetsRequiredTasks,
    bool AlreadyInPool);

public record BulkAddSlotPoolMembersRequest(
    List<Guid>? StudentIds = null,
    List<int>? GroupIds = null,
    double? FilterMinPoints = null,
    bool FilterRequirePoolTasks = false);

public record BulkAddSlotPoolMembersResultDto(int AddedCount, int AlreadyInPoolCount);

public record UpdateSlotPoolMemberRequest(
    bool BypassConditions,
    DateTime? CustomUnlockAtUtc,
    string? Note);

public record CreateSlotSessionRequest(
    string Name,
    string? Location,
    DateTime StartsAtUtc,
    DateTime EndsAtUtc,
    int SlotDurationMinutes,
    int BreakMinutes = 0,
    int DefaultCapacity = 1);

public record UpdateSlotSessionRequest(
    string Name,
    string? Location);

public record ExtendSlotSessionRequest(
    int AdditionalSlotsCount,
    int? SlotDurationMinutes = null,
    int? BreakMinutes = null,
    int? Capacity = null);

public record UpdateTimeSlotRequest(
    int Capacity,
    bool IsBlocked,
    string? Label);

/// <summary>
/// Запись студента в слоте (в очереди и таблице слотов намеренно не содержит баллов).
/// </summary>
public record SlotBookingDto(
    int Id,
    int TimeSlotId,
    Guid StudentId,
    string FirstName,
    string LastName,
    string GroupName,
    string? StudentColor,
    ActiveAchievementDto? ActiveAchievement,
    SlotBookingStatus Status,
    DateTime BookedAtUtc,
    DateTime? CalledAtUtc,
    DateTime? FinishedAtUtc,
    Guid? CheckingByAdminId,
    string? CheckingByAdminName,
    bool CanManage);

public record TimeSlotDto(
    int Id,
    DateTime StartsAtUtc,
    DateTime EndsAtUtc,
    int Capacity,
    bool IsBlocked,
    string? Label,
    List<SlotBookingDto> Bookings);

public record SlotSessionDetailsDto(
    int Id,
    int SlotPoolId,
    string PoolName,
    int SubjectId,
    string SubjectName,
    string Name,
    string? Location,
    DateTime StartsAtUtc,
    DateTime EndsAtUtc,
    DateTime AutoEndsAtUtc,
    int SlotDurationMinutes,
    int BreakMinutes,
    int DefaultCapacity,
    DateTime? ArchivedAtUtc,
    bool IsEnded,
    List<TimeSlotDto> Slots,
    bool PoolArchived = false);

public record UpdateSlotBookingStatusRequest(SlotBookingStatus Status);

public record ManualBookSlotRequest(int TimeSlotId, Guid StudentId);

public record CallNextSlotRequest(List<string>? Groups = null);

public record StudentActiveBookingSummaryDto(
    int BookingId,
    int SessionId,
    string SessionName,
    string? Location,
    int TimeSlotId,
    DateTime StartsAtUtc,
    DateTime EndsAtUtc,
    SlotBookingStatus Status,
    string? CheckingByAdminName,
    bool CanModify,
    DateTime? FreezeAtUtc);

public record StudentEligibilityDto(
    bool CanBook,
    bool BypassConditions,
    bool WindowOpen,
    DateTime? WindowOpensAtUtc,
    DateTime? WindowClosesAtUtc,
    bool CooldownPassed,
    DateTime? UnlockAtUtc,
    bool PointsMet,
    int CurrentPoints,
    double? RequiredMinPoints,
    bool TasksMet,
    List<string> MissingTaskNames,
    bool RepeatAllowed,
    string? BlockingReasonCode);

public record StudentSlotsVisibilityDto(
    bool HasVisiblePools,
    int ActivePoolsCount,
    int ActiveBookingsCount);

public record StudentSlotPoolDto(
    int Id,
    string Name,
    string? Description,
    int SubjectId,
    string SubjectName,
    SlotRepeatPolicy RepeatPolicy,
    int? MaxAttempts,
    int ChangeFreezeMinutes,
    StudentEligibilityDto Eligibility,
    StudentActiveBookingSummaryDto? ActiveBooking,
    int CompletedAttempts,
    int SkippedAttempts,
    List<SlotSessionSummaryDto> Sessions);

public record MoveSlotBookingRequest(int TargetTimeSlotId);

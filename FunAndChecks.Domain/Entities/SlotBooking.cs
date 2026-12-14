using FunAndChecks.Domain.Enums;

namespace FunAndChecks.Domain.Entities;

/// <summary>
/// Запись (бронь) студента на конкретный временной слот.
/// </summary>
public class SlotBooking
{
    public int Id { get; set; }

    public int SlotPoolId { get; set; }
    public SlotPool SlotPool { get; set; } = null!;

    public int TimeSlotId { get; set; }
    public TimeSlot TimeSlot { get; set; } = null!;

    public Guid StudentId { get; set; }
    public Student Student { get; set; } = null!;

    public SlotBookingStatus Status { get; set; } = SlotBookingStatus.Booked;

    public DateTime BookedAtUtc { get; set; }
    public DateTime? CalledAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }

    public Guid? CurrentAdminId { get; set; }
    public Admin? CurrentAdmin { get; set; }

    public Guid? FinishedByAdminId { get; set; }
    public Admin? FinishedByAdmin { get; set; }
}

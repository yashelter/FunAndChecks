namespace FunAndChecks.Domain.Entities;

/// <summary>
/// Конкретный временной слот внутри физической сессии.
/// </summary>
public class TimeSlot
{
    public int Id { get; set; }

    public int SlotSessionId { get; set; }
    public SlotSession SlotSession { get; set; } = null!;

    public DateTime StartsAtUtc { get; set; }
    public DateTime EndsAtUtc { get; set; }

    /// <summary>Сколько студентов может записаться на этот интервал одновременно (≥ 1).</summary>
    public int Capacity { get; set; } = 1;

    /// <summary>Слот закрыт преподавателем (напр. технический перерыв).</summary>
    public bool IsBlocked { get; set; }

    public string? Label { get; set; }

    public ICollection<SlotBooking> Bookings { get; set; } = new List<SlotBooking>();
}

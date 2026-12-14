namespace FunAndChecks.Domain.Entities;

/// <summary>
/// Физическое событие (день/сессия приёма) внутри пула записи по слотам.
/// Автоматически считается завершённой через 24 часа после <see cref="StartsAtUtc"/> или при ручной архивации.
/// </summary>
public class SlotSession
{
    public int Id { get; set; }

    public int SlotPoolId { get; set; }
    public SlotPool SlotPool { get; set; } = null!;

    public required string Name { get; set; }
    public string? Location { get; set; }

    public DateTime StartsAtUtc { get; set; }
    public DateTime EndsAtUtc { get; set; }

    public int SlotDurationMinutes { get; set; }
    public int BreakMinutes { get; set; }
    public int DefaultCapacity { get; set; } = 1;

    public DateTime? ArchivedAtUtc { get; set; }

    public ICollection<TimeSlot> Slots { get; set; } = new List<TimeSlot>();
}

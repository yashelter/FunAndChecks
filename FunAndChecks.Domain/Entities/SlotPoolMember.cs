namespace FunAndChecks.Domain.Entities;

/// <summary>
/// Участник пула (допущенный студент). Хранит точное время добавления для расчёта периода охлаждения
/// и точечные исключения преподавателя.
/// </summary>
public class SlotPoolMember
{
    public int Id { get; set; }

    public int SlotPoolId { get; set; }
    public SlotPool SlotPool { get; set; } = null!;

    public Guid StudentId { get; set; }
    public Student Student { get; set; } = null!;

    public DateTime AddedAtUtc { get; set; }

    public Guid? AddedByAdminId { get; set; }
    public Admin? AddedByAdmin { get; set; }

    /// <summary>Индивидуальное время открытия записи (UTC); если задано, перекрывает AddedAtUtc + CooldownMinutes.</summary>
    public DateTime? CustomUnlockAtUtc { get; set; }

    /// <summary>Индивидуальное исключение: игнорировать порог баллов, обязательные задачи и охлаждение.</summary>
    public bool BypassConditions { get; set; }

    /// <summary>Служебная заметка преподавателя (студенту не показывается).</summary>
    public string? Note { get; set; }
}

using FunAndChecks.Domain.Enums;

namespace FunAndChecks.Domain.Entities;

/// <summary>
/// Пул записи по слотам в рамках одного предмета. Может включать несколько физических событий (сессий)
/// и произвольное число допущенных студентов; все свойства редактируются в процессе работы.
/// </summary>
public class SlotPool
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }

    public int SubjectId { get; set; }
    public Subject Subject { get; set; } = null!;

    /// <summary>Ручной мастер-переключатель записи.</summary>
    public bool IsRegistrationOpen { get; set; } = true;

    /// <summary>Опциональное время автоматического открытия записи (UTC).</summary>
    public DateTime? RegistrationOpensAtUtc { get; set; }

    /// <summary>Опциональное время автоматического закрытия записи (UTC).</summary>
    public DateTime? RegistrationClosesAtUtc { get; set; }

    /// <summary>Минимальная сумма баллов по предмету (Σ) для допуска к записи; null — не проверяется.</summary>
    public double? MinPoints { get; set; }

    /// <summary>
    /// Период охлаждения в минутах от момента добавления студента в пул (<see cref="SlotPoolMember.AddedAtUtc"/>);
    /// null или 0 — без охлаждения.
    /// </summary>
    public int? CooldownMinutes { get; set; }

    /// <summary>Политика повторов в рамках всего пула.</summary>
    public SlotRepeatPolicy RepeatPolicy { get; set; } = SlotRepeatPolicy.OnSkipOnly;

    /// <summary>Максимальное число попыток при <see cref="SlotRepeatPolicy.Allowed"/>; null — без лимита.</summary>
    public int? MaxAttempts { get; set; }

    /// <summary>За сколько минут до начала слота студент уже не может перенести или отменить бронь.</summary>
    public int ChangeFreezeMinutes { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ArchivedAtUtc { get; set; }

    public ICollection<SlotPoolMember> Members { get; set; } = new List<SlotPoolMember>();
    public ICollection<SlotPoolRequiredTask> RequiredTasks { get; set; } = new List<SlotPoolRequiredTask>();
    public ICollection<SlotSession> Sessions { get; set; } = new List<SlotSession>();
    public ICollection<SlotBooking> Bookings { get; set; } = new List<SlotBooking>();
}

namespace FunAndChecks.Domain.Enums;

/// <summary>
/// Статус записи (брони) студента в конкретном временном слоте.
/// </summary>
public enum SlotBookingStatus
{
    /// <summary>Записан в слот и ожидает вызова.</summary>
    Booked = 0,

    /// <summary>Вызван преподавателем и сейчас сдаёт.</summary>
    Checking = 1,

    /// <summary>Сдача завершена.</summary>
    Finished = 2,

    /// <summary>Не явился / пропущен.</summary>
    Skipped = 3,

    /// <summary>Бронь отменена (студентом или при удалении из пула).</summary>
    Cancelled = 4,
}

namespace FunAndChecks.Domain.Enums;

/// <summary>
/// Политика повторных записей студента в рамках одного пула слотов (охватывающего 1..N физических событий).
/// </summary>
public enum SlotRepeatPolicy
{
    /// <summary>Без повторов: одна попытка на весь пул (после завершения или неявки повторно записаться нельзя).</summary>
    NoRepeat = 0,

    /// <summary>Повтор только после пропуска (неявки): после успешного завершения (Finished) запись закрыта.</summary>
    OnSkipOnly = 1,

    /// <summary>Повтор разрешён (с опциональным лимитом попыток MaxAttempts на пуле).</summary>
    Allowed = 2,
}

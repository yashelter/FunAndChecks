namespace FunAndChecks.Application.Slots;

/// <summary>
/// Единое правило жизненного цикла физических событий (сессий) и видимости пулов.
/// Событие считается завершённым, если оно архивировано вручную или прошли сутки с момента начала.
/// </summary>
public static class SlotVisibility
{
    public static readonly TimeSpan AutoEndAfter = TimeSpan.FromHours(24);

    public static DateTime AutoEndsAtUtc(DateTime startsAtUtc) => startsAtUtc + AutoEndAfter;

    public static bool IsSessionEnded(DateTime startsAtUtc, DateTime? archivedAtUtc, DateTime utcNow) =>
        archivedAtUtc is not null || utcNow >= startsAtUtc + AutoEndAfter;

    public static bool IsSessionEnded(DateTime startsAtUtc, DateTime? archivedAtUtc) =>
        IsSessionEnded(startsAtUtc, archivedAtUtc, DateTime.UtcNow);
}

using FunAndChecks.Application.Common.Exceptions;

namespace FunAndChecks.Application.Slots;

/// <summary>
/// Единое правило жизненного цикла физических событий (сессий) и видимости пулов.
/// Событие считается завершённым, если оно архивировано вручную или прошли сутки с момента начала.
/// </summary>
public static class SlotVisibility
{
    internal static void EnsureNotExpired(DateTime endsAtUtc, DateTime utcNow)
    {
        if (utcNow >= endsAtUtc)
        {
            throw new ConflictException("This slot has ended.", "slots.slot_ended");
        }
    }

    public static readonly TimeSpan AutoEndAfter = TimeSpan.FromHours(24);

    public static DateTime AutoEndsAtUtc(DateTime startsAtUtc) => startsAtUtc + AutoEndAfter;

    public static bool IsSessionEnded(DateTime startsAtUtc, DateTime? archivedAtUtc, DateTime utcNow) =>
        archivedAtUtc is not null || utcNow >= startsAtUtc + AutoEndAfter;

    public static bool IsSessionEnded(DateTime startsAtUtc, DateTime? archivedAtUtc) =>
        IsSessionEnded(startsAtUtc, archivedAtUtc, DateTime.UtcNow);
}

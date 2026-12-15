using System.Linq.Expressions;
using FunAndChecks.Domain.Entities;

namespace FunAndChecks.Application.Queues;

/// <summary>Какие очереди вернуть: текущие, архив или все.</summary>
public enum QueueListScope
{
    Current,
    Archive,
    All,
}

/// <summary>
/// Единое правило «текущая или архивная очередь» для списков преподавателя, студента, автозаполнения и проверки записи.
/// Очередь автоматически архивируется по прошествии суток (<see cref="CurrentWindow"/>) от даты начала
/// <see cref="QueueEvent.EventDateTime"/>. Преподаватель может разархивировать любую очередь ещё на сутки
/// (<see cref="QueueEvent.ReopenedUntilUtc"/>), после чего она снова станет архивной.
/// </summary>
public static class QueueVisibility
{
    /// <summary>Сколько событие остаётся активным после начала или после разархивации.</summary>
    public static readonly TimeSpan CurrentWindow = TimeSpan.FromDays(1);

    public static Expression<Func<QueueEvent, bool>> Current(DateTime utcNow)
    {
        var threshold = utcNow - CurrentWindow;
        return qe => qe.ArchivedAt == null
                     && (qe.EventDateTime > threshold || (qe.ReopenedUntilUtc != null && qe.ReopenedUntilUtc > utcNow));
    }

    public static Expression<Func<QueueEvent, bool>> Archive(DateTime utcNow)
    {
        var threshold = utcNow - CurrentWindow;
        return qe => qe.ArchivedAt != null
                     || (qe.EventDateTime <= threshold && (qe.ReopenedUntilUtc == null || qe.ReopenedUntilUtc <= utcNow));
    }

    /// <summary>
    /// Фактическая отметка архивации (UTC): ручная <see cref="QueueEvent.ArchivedAt"/> или момент автоматического
    /// истечения суточного окна (<c>EventDateTime + 24h</c> / <c>ReopenedUntilUtc</c>); null — очередь активна.
    /// </summary>
    public static DateTime? EffectiveArchivedAt(DateTime? archivedAt, DateTime eventDateTime, DateTime? reopenedUntilUtc, DateTime utcNow)
    {
        if (archivedAt is not null) return archivedAt;
        if (reopenedUntilUtc is { } reopened)
            return reopened > utcNow ? null : reopened;
        var autoArchiveAt = eventDateTime + CurrentWindow;
        return autoArchiveAt <= utcNow ? autoArchiveAt : null;
    }

    public static bool IsArchived(QueueEvent qe, DateTime utcNow) =>
        EffectiveArchivedAt(qe.ArchivedAt, qe.EventDateTime, qe.ReopenedUntilUtc, utcNow) is not null;

    public static IQueryable<QueueEvent> InScope(this IQueryable<QueueEvent> events, QueueListScope scope, DateTime utcNow) => scope switch
    {
        QueueListScope.Current => events.Where(Current(utcNow)),
        QueueListScope.Archive => events.Where(Archive(utcNow)),
        _ => events,
    };
}

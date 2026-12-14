using FunAndChecks.Application.Forum;
using FunAndChecks.Application.Grades;
using FunAndChecks.Application.Notifications;
using FunAndChecks.Application.Queues;
using FunAndChecks.Application.Submissions;
using FunAndChecks.Application.Students;

namespace FunAndChecks.Application.Common.Interfaces;

/// <summary>
/// Уведомления об изменениях в очереди (реализуется через SignalR в Presentation).
/// </summary>
public interface IQueueNotifier
{
    Task QueueEntryUpdatedAsync(QueueEntryUpdateDto update, CancellationToken cancellationToken = default);

    Task StudentColorUpdatedAsync(int eventId, StudentColorUpdateDto update, CancellationToken cancellationToken = default);

    /// <summary>Изменилось само событие (например, флаг самозаписи): клиенты перечитывают очередь.</summary>
    Task QueueChangedAsync(int eventId, CancellationToken cancellationToken = default);

    /// <summary>Уведомление об изменении настроек очереди (AllowSelfJoin).</summary>
    Task QueueSettingsChangedAsync(QueueSettingsUpdateDto update, CancellationToken cancellationToken = default);

    /// <summary>Подсказка клиентам перечитать список очередей (создана, удалена или архивирована очередь).</summary>
    Task QueueListChangedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// Уведомления об изменениях результатов (реализуется через SignalR в Presentation).
/// </summary>
public interface IResultsNotifier
{
    Task ResultUpdatedAsync(int subjectId, ResultUpdateDto update, CancellationToken cancellationToken = default);

    Task GradeUpdatedAsync(int subjectId, GradeUpdateDto update, CancellationToken cancellationToken = default);

    Task StudentColorUpdatedAsync(int subjectId, StudentColorUpdateDto update, CancellationToken cancellationToken = default);
}

/// <summary>Персональные события пользователя (уведомления, появление опросов).</summary>
public interface IUserNotifier
{
    Task NotificationCreatedAsync(Guid userId, NotificationDto notification, CancellationToken cancellationToken = default);

    /// <summary>Подсказка клиенту перечитать список доступных опросов.</summary>
    Task SurveysChangedAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Подсказка студентам перечитать видимость раздела «Запись по слотам».</summary>
    Task SlotsVisibilityChangedAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>Живые обновления сессий и пулов записи по слотам.</summary>
public interface ISlotNotifier
{
    Task SessionChangedAsync(int sessionId, CancellationToken cancellationToken = default);

    Task PoolChangedAsync(int poolId, CancellationToken cancellationToken = default);
}

/// <summary>Живые обновления открытой темы форума.</summary>
public interface IForumNotifier
{
    Task TopicChangedAsync(ForumTopicEventDto update, CancellationToken cancellationToken = default);

    /// <summary>Подсказка перечитать список чатов: null — всем на форуме (тема раздела), иначе только участникам.</summary>
    Task ChatsChangedAsync(IReadOnlyCollection<Guid>? userIds, CancellationToken cancellationToken = default);
}

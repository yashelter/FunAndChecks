using FunAndChecks.Application.Queues;

namespace FunAndChecks.Application.Common.Interfaces;

/// <summary>
/// Потокобезопасный кэш студенческого снимка открытой очереди (<c>adminId == null</c>).
/// Склеивает одновременные запросы десятков студентов (single-flight) и сбрасывается при
/// любом изменении очереди, сдач или профилей предмета.
/// </summary>
public interface IQueueDetailsCache
{
    Task<QueueDetailsDto> GetOrAddAsync(int eventId, Func<Task<QueueDetailsDto>> factory);

    void Invalidate(int eventId);

    void InvalidateBySubject(int subjectId);

    void Clear();
}

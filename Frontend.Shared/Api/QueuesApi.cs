using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;

namespace Frontend.Shared.Api;

/// <summary>Эндпоинты очередей — /api/queues.</summary>
public class QueuesApi(HttpClient http, IStringLocalizer<AppStrings> loc) : ApiClientBase(http, loc)
{
    public Task<List<QueueEventDto>> GetActiveAsync(CancellationToken ct = default) =>
        GetAsync<List<QueueEventDto>>("api/queues", ct);

    public Task<List<QueueEventDto>> GetAllAsync(CancellationToken ct = default) =>
        GetAsync<List<QueueEventDto>>("api/queues/all", ct);

    /// <summary>Архив: вручную завершённые и прошедшие очереди (свежие первыми).</summary>
    public Task<List<QueueEventDto>> GetArchiveAsync(CancellationToken ct = default) =>
        GetAsync<List<QueueEventDto>>("api/queues?scope=archive", ct);

    /// <summary>Завершить и архивировать очередь (повторный вызов ничего не меняет).</summary>
    public Task<QueueEventDto> ArchiveAsync(int eventId, CancellationToken ct = default) =>
        PostAsync<QueueEventDto>($"api/queues/{eventId}/archive", new { }, ct);

    /// <summary>Разархивировать (восстановить) очередь ещё на сутки.</summary>
    public Task<QueueEventDto> UnarchiveAsync(int eventId, CancellationToken ct = default) =>
        PostAsync<QueueEventDto>($"api/queues/{eventId}/unarchive", new { }, ct);

    public Task<QueueDetailsDto> GetDetailsAsync(int eventId, CancellationToken ct = default) =>
        GetAsync<QueueDetailsDto>($"api/queues/{eventId}", ct);

    public Task<QueueEventDto> CreateAsync(CreateQueueEventRequest request, CancellationToken ct = default) =>
        PostAsync<QueueEventDto>("api/queues", request, ct);

    public Task<QueueEventDto> UpdateAsync(int eventId, UpdateQueueEventRequest request, CancellationToken ct = default) =>
        PutAsync<QueueEventDto>($"api/queues/{eventId}", request, ct);

    public Task DeleteAsync(int eventId, CancellationToken ct = default) =>
        DeleteAsync($"api/queues/{eventId}", ct);

    public Task JoinAsync(int eventId, CancellationToken ct = default) =>
        PostAsync($"api/queues/{eventId}/join", body: null, ct);

    public Task LeaveAsync(int eventId, CancellationToken ct = default) =>
        DeleteAsync($"api/queues/{eventId}/join", ct);

    public Task UpdateStatusAsync(int eventId, Guid studentId, UpdateQueueStatusRequest request, CancellationToken ct = default) =>
        PutAsync($"api/queues/{eventId}/students/{studentId}/status", request, ct);

    public Task SetLateRuleAsync(int eventId, int? lateAfterMinutes, CancellationToken ct = default) =>
        PutAsync($"api/queues/{eventId}/late-rule", new SetQueueLateRuleRequest(lateAfterMinutes), ct);

    public Task SetLateExcusedAsync(int eventId, int entryId, bool excused, CancellationToken ct = default) =>
        PutAsync($"api/queues/{eventId}/entries/{entryId}/late-excused", new SetLateExcusedRequest(excused), ct);
}

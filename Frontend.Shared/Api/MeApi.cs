using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;

namespace Frontend.Shared.Api;

/// <summary>Эндпоинты текущего пользователя — /api/me.</summary>
public class MeApi(HttpClient http, IStringLocalizer<AppStrings> loc) : ApiClientBase(http, loc)
{
    public Task CreateMonitoringSessionAsync(CancellationToken ct = default) =>
        PostAsync("api/monitoring/session", ct: ct);

    public Task<MeDto> GetMeAsync(CancellationToken ct = default) =>
        GetAsync<MeDto>("api/me", ct);

    public Task SetPreferredCultureAsync(string culture, CancellationToken ct = default) =>
        PutAsync("api/account/preferences/culture", new SetPreferredCultureRequest(culture), ct);

    public Task<List<SubjectDto>> GetMySubjectsAsync(CancellationToken ct = default) =>
        GetAsync<List<SubjectDto>>("api/me/subjects", ct);

    public Task<GroupDto> GetMyGroupAsync(CancellationToken ct = default) =>
        GetAsync<GroupDto>("api/me/group", ct);

    public Task<List<QueueEventDto>> GetMyQueueEventsAsync(bool includePast = false, CancellationToken ct = default) =>
        GetAsync<List<QueueEventDto>>($"api/me/queue-events?includePast={includePast}", ct);

    /// <summary>Архив студента: завершённые и прошедшие очереди, в которых он участвовал.</summary>
    public Task<List<QueueEventDto>> GetMyArchivedQueueEventsAsync(CancellationToken ct = default) =>
        GetAsync<List<QueueEventDto>>("api/me/queue-events?scope=archive", ct);

    public Task<List<QueueEventDto>> GetAvailableQueueEventsAsync(bool includePast = false, CancellationToken ct = default) =>
        GetAsync<List<QueueEventDto>>($"api/me/available-queue-events?includePast={includePast}", ct);

    public Task<StudentSubjectResultsDto> GetMyResultsAsync(int subjectId, CancellationToken ct = default) =>
        GetAsync<StudentSubjectResultsDto>($"api/me/results/subjects/{subjectId}", ct);

    public Task<AdminAccessDto> GetMyAccessAsync(CancellationToken ct = default) =>
        GetAsync<AdminAccessDto>("api/me/access", ct);

    /// <summary>Видимые админу предметы (без запрещённых и архивных).</summary>
    public Task<List<SubjectDto>> GetVisibleSubjectsAsync(CancellationToken ct = default) =>
        GetAsync<List<SubjectDto>>("api/me/admin/subjects", ct);

    /// <summary>Видимые админу группы (без запрещённых и архивных).</summary>
    public Task<List<GroupDto>> GetVisibleGroupsAsync(CancellationToken ct = default) =>
        GetAsync<List<GroupDto>>("api/me/admin/groups", ct);

    public Task SetSubjectHiddenAsync(int subjectId, bool hidden, CancellationToken ct = default) =>
        PutAsync($"api/me/subjects/{subjectId}/hidden", new SetHiddenRequest(hidden), ct);

    public Task SetGroupHiddenAsync(int groupId, bool hidden, CancellationToken ct = default) =>
        PutAsync($"api/me/groups/{groupId}/hidden", new SetHiddenRequest(hidden), ct);

    /// <summary>Студент: сменить фамилию и имя.</summary>
    public Task ChangeNameAsync(ChangeNameRequest request, CancellationToken ct = default) =>
        PutAsync("api/me/account/name", request, ct);

    /// <summary>Схема проверки пароля (v0/v1 и соль) перед сменой почты.</summary>
    public Task<LoginSchemeResponse> GetPasswordSchemeAsync(CancellationToken ct = default) =>
        GetAsync<LoginSchemeResponse>("api/me/account/password-scheme", ct);

    /// <summary>Студент: отправить код на новую почту (нужен текущий пароль).</summary>
    public Task RequestEmailChangeAsync(RequestEmailChangeRequest request, CancellationToken ct = default) =>
        PostAsync("api/me/account/email/change", request, ct);

    /// <summary>Студент: подтвердить новую почту кодом из письма.</summary>
    public Task ConfirmEmailChangeAsync(ConfirmEmailChangeRequest request, CancellationToken ct = default) =>
        PostAsync("api/me/account/email/confirm", request, ct);
}

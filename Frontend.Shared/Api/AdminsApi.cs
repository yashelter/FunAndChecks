using Frontend.Shared.Models;
using Frontend.Shared.Profiles;
using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;

namespace Frontend.Shared.Api;

/// <summary>Эндпоинты управления админами — /api/admins.</summary>
public class AdminsApi(HttpClient http, IStringLocalizer<AppStrings> loc) : ApiClientBase(http, loc)
{
    private sealed record IdResponse(Guid Id);

    public Task<List<AdminDto>> GetAllAsync(CancellationToken ct = default) =>
        GetAsync<List<AdminDto>>("api/admins", ct);

    /// <summary>Админы с почтой и ролью — экран управления (только суперадмин).</summary>
    public Task<List<AdminDetailsDto>> GetDetailsAsync(CancellationToken ct = default) =>
        GetAsync<List<AdminDetailsDto>>("api/admins/details", ct);

    /// <summary>Статистика проверяющих (только суперадмин): по всем предметам или по одному.</summary>
    public Task<List<ReviewerStatsDto>> GetReviewerStatsAsync(int? subjectId, CancellationToken ct = default) =>
        GetAsync<List<ReviewerStatsDto>>(subjectId is int id ? $"api/statistics/reviewers?subjectId={id}" : "api/statistics/reviewers", ct);

    /// <summary>Расширенная сводка активности админов (только суперадмин).</summary>
    public Task<List<AdminActivityStatsDto>> GetAdminActivityStatsAsync(
        int? subjectId, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (subjectId is int id) query.Add($"subjectId={id}");
        if (fromUtc is DateTime from) query.Add($"from={Uri.EscapeDataString(from.ToString("O"))}");
        if (toUtc is DateTime to) query.Add($"to={Uri.EscapeDataString(to.ToString("O"))}");
        var url = query.Count > 0 ? $"api/statistics/activity?{string.Join("&", query)}" : "api/statistics/activity";
        return GetAsync<List<AdminActivityStatsDto>>(url, ct);
    }

    public async Task<Guid> CreateAsync(CreateAdminRequest request, CancellationToken ct = default)
    {
        var result = await PostAsync<IdResponse>("api/admins", request, ct);
        return result.Id;
    }

    public Task UpdateAsync(Guid adminId, UpdateAdminRequest request, CancellationToken ct = default) =>
        PutAsync($"api/admins/{adminId}", request, ct);

    public Task DeleteAsync(Guid adminId, CancellationToken ct = default) =>
        DeleteAsync($"api/admins/{adminId}", ct);

    public Task<ReviewerIconDto> SetReviewerIconAsync(Guid adminId, MediaSelection selection, CancellationToken cancellationToken) =>
        PutAsync<ReviewerIconDto>($"api/admins/{adminId}/reviewer-icon",
            new { mediaSessionId = selection.SessionId, media = selection.Media }, cancellationToken);

    public Task RemoveReviewerIconAsync(Guid adminId, CancellationToken cancellationToken) =>
        DeleteAsync($"api/admins/{adminId}/reviewer-icon", cancellationToken);

    public Task<AdminAccessDto> GetAccessAsync(Guid adminId, CancellationToken ct = default) =>
        GetAsync<AdminAccessDto>($"api/admins/{adminId}/access", ct);

    public Task ReplaceRestrictionsAsync(Guid adminId, ReplaceAdminRestrictionsRequest request, CancellationToken ct = default) =>
        PutAsync($"api/admins/{adminId}/access/restrictions", request, ct);

    public Task ReplacePermissionsAsync(Guid adminId, ReplaceAdminPermissionsRequest request, CancellationToken ct = default) =>
        PutAsync($"api/admins/{adminId}/access/permissions", request, ct);

    public Task ReplaceSpecialPermissionsAsync(Guid adminId, ReplaceSpecialPermissionsRequest request, CancellationToken cancellationToken = default) =>
        PutAsync($"api/admins/{adminId}/access/special-permissions", request, cancellationToken);

    public Task SetSubjectRestrictionAsync(Guid adminId, int subjectId, bool restricted, CancellationToken ct = default) =>
        PutAsync($"api/admins/{adminId}/subjects/{subjectId}/restriction", new SetRestrictionRequest(restricted), ct);

    public Task SetGroupRestrictionAsync(Guid adminId, int groupId, bool restricted, CancellationToken ct = default) =>
        PutAsync($"api/admins/{adminId}/groups/{groupId}/restriction", new SetRestrictionRequest(restricted), ct);
}

using Frontend.Shared.Api;
using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Frontend.Shared.Profiles;

public class ProfileApi(HttpClient http, IStringLocalizer<AppStrings> loc) : ApiClientBase(http, loc)
{
    private static string DraftMediaPath(Guid draftId, string slot) =>
        $"api/admin/achievements/drafts/{draftId}/media/{slot}";

    public Task<MediaDto> StageAchievementMediaAsync(Guid draftId, string slot, MediaSelection selection,
        CancellationToken ct = default) => PutAsync<MediaDto>(DraftMediaPath(draftId, slot),
        new { mediaSessionId = selection.SessionId, media = selection.Media }, ct);

    public Task RemoveDraftAchievementMediaAsync(Guid draftId, string slot, CancellationToken ct = default) =>
        DeleteAsync(DraftMediaPath(draftId, slot), ct);

    public Task ConsumeDraftAchievementMediaAsync(Guid draftId, string slot, Guid uploadId, bool poster, Func<Stream, Task> consume,
        CancellationToken ct = default) => ConsumeAsync($"{DraftMediaPath(draftId, slot)}?poster={poster}&uploadId={uploadId}", consume, ct);
    public event Action? ProfileChanged;
    public Task<UserProfileDto> MineAsync(CancellationToken ct = default) => GetAsync<UserProfileDto>("api/me/profile", ct);
    public Task<UserProfileDto> GetProfileAsync(Guid userId, CancellationToken ct = default) => GetAsync<UserProfileDto>($"api/profiles/{userId}", ct);
    public Task<ProfileStatsDto> StatsAsync(Guid? userId, CancellationToken ct = default) =>
        GetAsync<ProfileStatsDto>(userId is Guid id ? $"api/profiles/{id}/stats" : "api/me/profile/stats", ct);
    public Task<Dictionary<Guid, UserLookDto>> LooksAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        GetAsync<Dictionary<Guid, UserLookDto>>("api/profiles/looks?" + string.Join("&", ids.Select(id => $"ids={id}")), ct);
    public Task<AchievementEditDto> AchievementForEditAsync(int id, CancellationToken ct = default) => GetAsync<AchievementEditDto>($"api/admin/achievements/{id}", ct);
    public Task<EffectPreviewDto> PreviewEffectsAsync(EffectPreviewRequest request, CancellationToken ct = default) => PostAsync<EffectPreviewDto>("api/admin/achievements/effects/preview", request, ct);
    public Task<MediaDto> SetAchievementMediaAsync(int id, string slot, MediaSelection selection, CancellationToken ct = default) =>
        PutAsync<MediaDto>($"api/admin/achievements/{id}/media/{slot}", new { mediaSessionId = selection.SessionId, media = selection.Media }, ct);
    public Task RemoveAchievementMediaAsync(int id, string slot, CancellationToken ct = default) => DeleteAsync($"api/admin/achievements/{id}/media/{slot}", ct);
    public async Task<UserProfileDto> SaveProfileAsync(UpdateProfileRequest request, CancellationToken ct = default) { var profile = await PutAsync<UserProfileDto>("api/me/profile", request, ct); ProfileChanged?.Invoke(); return profile; }
    public async Task SetAvatarAsync(MediaSelection selection, CancellationToken ct = default) { await PostAsync("api/me/avatar", new { mediaSessionId = selection.SessionId, media = selection.Media }, ct); ProfileChanged?.Invoke(); }
    public async Task RemoveAvatarAsync(CancellationToken ct = default) { await DeleteAsync("api/me/avatar", ct); ProfileChanged?.Invoke(); }
    public Task<AchievementCatalogPageDto> CatalogAsync(string? query = null, int page = 1, bool includeArchived = false, CancellationToken ct = default) =>
        CatalogAsync(query, page, 24, includeArchived, null, 0, ct);
    public Task<AchievementCatalogPageDto> CatalogAsync(string? query, int page, int pageSize, bool includeArchived,
        string? sort, int previewCount, CancellationToken ct = default) =>
        GetAsync<AchievementCatalogPageDto>(
            $"api/achievements?query={Uri.EscapeDataString(query ?? "")}&page={page}&pageSize={pageSize}&includeArchived={includeArchived}" +
            $"{(string.IsNullOrEmpty(sort) ? "" : $"&sort={Uri.EscapeDataString(sort)}")}" +
            $"{(previewCount > 0 ? $"&previewCount={previewCount}" : "")}", ct);
    public Task<AchievementDefinitionDto> AchievementAsync(int id, CancellationToken ct = default) => GetAsync<AchievementDefinitionDto>($"api/achievements/{id}", ct);
    public Task<ProfilePageDto<AchievementRecipientDto>> RecipientsAsync(int id, int page = 1, CancellationToken ct = default) =>
        RecipientsAsync(id, page, 20, ct);
    public Task<ProfilePageDto<AchievementRecipientDto>> RecipientsAsync(int id, int page, int pageSize, CancellationToken ct = default) =>
        GetAsync<ProfilePageDto<AchievementRecipientDto>>($"api/achievements/{id}/recipients?page={page}&pageSize={pageSize}", ct);
    public Task<ProfilePageDto<AchievementUserDto>> SearchRecipientsAsync(string query, int page = 1, CancellationToken ct = default) => GetAsync<ProfilePageDto<AchievementUserDto>>($"api/admin/achievement-recipients?query={Uri.EscapeDataString(query)}&page={page}&pageSize=20", ct);
    public Task<AchievementDefinitionDto> CreateAchievementAsync(SaveAchievementRequest request, CancellationToken ct = default) => PostAsync<AchievementDefinitionDto>("api/admin/achievements", request, ct);
    public async Task<AchievementDefinitionDto> UpdateAchievementAsync(int id, SaveAchievementRequest request, CancellationToken ct = default)
    {
        AchievementDefinitionDto updated = await PutAsync<AchievementDefinitionDto>($"api/admin/achievements/{id}", request, ct);
        ProfileChanged?.Invoke();
        return updated;
    }
    public Task ArchiveAsync(int id, bool archived, CancellationToken ct = default) => PutAsync($"api/admin/achievements/{id}/archive", new { archived }, ct);
    public async Task GrantAsync(int id, Guid userId, CancellationToken ct = default)
    {
        await PostAsync($"api/admin/achievements/{id}/awards", new { userId }, ct);
        ProfileChanged?.Invoke();
    }

    public async Task RevokeAsync(int awardId, CancellationToken ct = default)
    {
        await PostAsync($"api/admin/achievement-awards/{awardId}/revoke", null, ct);
        ProfileChanged?.Invoke();
    }

    public string EditorSessionsUploadUrl =>
        Http.BaseAddress is { } baseUri
            ? new Uri(baseUri, "api/media/editor-sessions?skipPreview=true").ToString()
            : "/api/media/editor-sessions?skipPreview=true";

    public Task<MediaSessionDto> ParseUploadedSessionAsync(int status, string? body, CancellationToken ct = default) => GuardAsync(async () =>
    {
        if (status <= 0) throw new HttpRequestException();
        using var response = new HttpResponseMessage((System.Net.HttpStatusCode)status)
        {
            Content = new StringContent(body ?? "", System.Text.Encoding.UTF8, "application/json")
        };
        await response.EnsureSuccessAsync(Loc);
        return (await response.Content.ReadFromJsonAsync<MediaSessionDto>(ct))!;
    }, Loc, ct);

    public Task<MediaSessionDto> UploadAsync(Stream stream, string name, string contentType, bool skipPreview, CancellationToken ct = default) => GuardAsync(async () =>
    {
        using var form = new MultipartFormDataContent();
        using var source = new StreamContent(stream);
        source.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        form.Add(source, "file", name);
        var path = skipPreview ? "api/media/editor-sessions?skipPreview=true" : "api/media/editor-sessions";
        using var response = await Http.PostAsync(path, form, ct);
        await response.EnsureSuccessAsync(Loc);
        return (await response.Content.ReadFromJsonAsync<MediaSessionDto>(ct))!;
    }, Loc, ct);

    public Task<MediaSessionDto> UploadAsync(Stream stream, string name, string contentType, CancellationToken ct = default) =>
        UploadAsync(stream, name, contentType, skipPreview: false, ct);
    public Task CancelSessionAsync(Guid sessionId, CancellationToken ct = default) => DeleteAsync($"api/media/editor-sessions/{sessionId}", ct);
    public Task ConsumeMediaAsync(Guid id, bool poster, Func<Stream, Task> consume, CancellationToken ct = default) => ConsumeAsync($"api/media/{id}?poster={poster}", consume, ct);
    public Task ConsumeAchievementMediaAsync(Guid id, bool poster, Func<Stream, Task> consume, CancellationToken ct = default) => ConsumeAsync($"api/achievements/media/{id}?poster={poster}", consume, ct);
    public Task ConsumePreviewAsync(Guid sessionId, Func<Stream, Task> consume, CancellationToken ct = default) => ConsumeAsync($"api/media/editor-sessions/{sessionId}/preview?poster=false", consume, ct);
    public Task ConsumeFrameAsync(Guid sessionId, double seconds, Func<Stream, Task> consume, CancellationToken ct = default) => ConsumeAsync($"api/media/editor-sessions/{sessionId}/frame?timeSeconds={seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}", consume, ct);
    private Task ConsumeAsync(string url, Func<Stream, Task> consume, CancellationToken ct) => GuardAsync(async () =>
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        await response.EnsureSuccessAsync(Loc);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await consume(stream);
        return true;
    }, Loc, ct);
}

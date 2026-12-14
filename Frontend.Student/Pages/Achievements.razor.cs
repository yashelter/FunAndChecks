using System.Security.Claims;
using Frontend.Shared.Api;
using Frontend.Shared.Profiles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using MudBlazor;

namespace Frontend.Student.Pages;

public partial class Achievements : IDisposable
{
    private const int PageSize = 50;
    private const int PreviewLimit = 5;
    private const int RecipientsPageSize = 100;

    [Inject] private ProfileApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;

    private List<AchievementDefinitionDto> _items = [];
    private readonly HashSet<int> _expanded = [];
    private readonly Dictionary<int, RecipientsState> _recipients = [];
    private string _query = "";
    private string _sort = "popular";
    private string? _error;
    private bool _loading = true;
    private int _page = 1;
    private int _total;
    private int _totalStudents;
    private int _version;
    private int? _togglingId;
    private Guid? _currentUserId;
    private readonly CancellationTokenSource _life = new();

    protected override async Task OnInitializedAsync()
    {
        var state = await Authentication.GetAuthenticationStateAsync();
        if (Guid.TryParse(state.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId))
            _currentUserId = userId;
        await LoadAsync();
    }

    private async Task QueryAsync(string query)
    {
        _query = query ?? "";
        _page = 1;
        await LoadAsync();
    }

    private async Task SortChangedAsync(string sort)
    {
        _sort = string.IsNullOrWhiteSpace(sort) ? "popular" : sort;
        _page = 1;
        await LoadAsync();
    }

    private async Task PageChangedAsync(int page)
    {
        _page = page;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var version = ++_version;
        _loading = true;
        _error = null;
        try
        {
            var result = await Api.CatalogAsync(_query, _page, PageSize, false, _sort, PreviewLimit, _life.Token);
            if (version != _version) return;
            _items = result.Items;
            _total = result.TotalCount;
            _totalStudents = result.TotalStudents;
        }
        catch (ApiException ex)
        {
            if (version == _version) _error = ex.Message;
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        finally
        {
            if (version == _version) _loading = false;
        }
    }

    private async Task ToggleRowAsync(int achievementId)
    {
        if (!_expanded.Add(achievementId))
        {
            _expanded.Remove(achievementId);
            return;
        }

        if (!_recipients.TryGetValue(achievementId, out var state) || (!state.Loaded && !state.Loading))
            await LoadRecipientsAsync(achievementId, reset: true);
    }

    private RecipientsState GetRecipientsState(int achievementId)
    {
        if (!_recipients.TryGetValue(achievementId, out var state))
        {
            state = new RecipientsState();
            _recipients[achievementId] = state;
        }
        return state;
    }

    private async Task LoadRecipientsAsync(int achievementId, bool reset)
    {
        var state = GetRecipientsState(achievementId);
        if (reset)
        {
            state.Loading = true;
            state.Error = null;
            state.Page = 1;
            state.Items.Clear();
            state.SelectedGroup = null;
        }
        else
        {
            if (state.LoadingMore) return;
            state.LoadingMore = true;
            state.Page++;
        }

        try
        {
            var page = await Api.RecipientsAsync(achievementId, state.Page, RecipientsPageSize, _life.Token);
            if (reset) state.Items.Clear();
            var seen = state.Items.Select(x => x.UserId).ToHashSet();
            foreach (var item in page.Items)
            {
                if (seen.Add(item.UserId))
                    state.Items.Add(item);
            }
            state.TotalCount = page.TotalCount;
            state.Loaded = true;
            state.Error = null;
        }
        catch (ApiException ex)
        {
            if (!reset && state.Page > 1) state.Page--;
            state.Error = ex.Message;
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        finally
        {
            state.Loading = false;
            state.LoadingMore = false;
        }
    }

    private void SelectGroup(int achievementId, string? group)
    {
        var state = GetRecipientsState(achievementId);
        state.SelectedGroup = group;
    }

    private async Task ToggleActiveAsync(AchievementDefinitionDto item)
    {
        if (item.MyAwardId is not int awardId || _togglingId is not null) return;
        _togglingId = item.Id;
        var wasActive = item.IsActiveForMe;
        try
        {
            var profile = await Api.SetActiveAwardAsync(wasActive ? null : awardId, _life.Token);
            var activeAwardId = profile.ActiveAchievement?.AwardId;
            for (int i = 0; i < _items.Count; i++)
            {
                var current = _items[i];
                bool nowActive = current.MyAwardId.HasValue && current.MyAwardId == activeAwardId;
                if (current.IsActiveForMe != nowActive)
                    _items[i] = current with { IsActiveForMe = nowActive };
            }

            if (wasActive && activeAwardId == awardId)
            {
                Snackbar.Add(
                    ProfileText.T(
                        "Это достижение активно по умолчанию. Чтобы сменить оформление, сделайте активным другое.",
                        "This achievement is active by default. Make another one active to change your look."),
                    Severity.Info);
            }
            else if (activeAwardId == awardId)
            {
                Snackbar.Add(ProfileText.T("Достижение сделано активным", "Active achievement updated"), Severity.Success);
            }
            else
            {
                Snackbar.Add(ProfileText.T("Активное достижение снято", "Active achievement cleared"), Severity.Success);
            }
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        finally
        {
            _togglingId = null;
        }
    }

    private string FormatRarity(int count)
    {
        if (_totalStudents <= 0 || count <= 0) return "0%";
        int percent = (int)Math.Round(100d * count / _totalStudents);
        if (percent <= 0) return "<1%";
        return $"{Math.Min(100, percent)}%";
    }

    private static string FormatRecipientCount(int count) =>
        ProfileText.T($"{count} чел.", count == 1 ? "1 user" : $"{count} users");

    private string RarityTooltip(int count) =>
        _totalStudents > 0
            ? ProfileText.T($"Получили {count} из {_totalStudents} студентов ({FormatRarity(count)})",
                $"{count} of {_totalStudents} students ({FormatRarity(count)})")
            : FormatRecipientCount(count);

    private string RecipientsHeading(int count) =>
        _totalStudents > 0
            ? ProfileText.T($"Получили ({count} из {_totalStudents})", $"Recipients ({count} of {_totalStudents})")
            : ProfileText.T($"Получили ({count})", $"Recipients ({count})");

    private static string PreviewTitle(AchievementRecipientPreviewDto user) =>
        $"{user.FullName} · {GroupLabel(user.GroupName, user.IsAdmin)}";

    private static string GroupLabel(AchievementRecipientDto user) => GroupLabel(user.GroupName, user.IsAdmin);

    private static string GroupLabel(string? groupName, bool isAdmin) =>
        isAdmin
            ? ProfileText.T("Преподаватель", "Teacher")
            : string.IsNullOrWhiteSpace(groupName)
                ? ProfileText.T("Без группы", "No group")
                : groupName;

    private static List<GroupCount> GetGroupCounts(List<AchievementRecipientDto> items)
    {
        var teacherLabel = ProfileText.T("Преподаватель", "Teacher");
        var noGroupLabel = ProfileText.T("Без группы", "No group");
        return items
            .GroupBy(GroupLabel)
            .Select(g => new GroupCount(g.Key, g.Count()))
            .OrderBy(g => g.Name == noGroupLabel ? 2 : g.Name == teacherLabel ? 1 : 0)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static IEnumerable<AchievementRecipientDto> FilterByGroup(List<AchievementRecipientDto> items, string? group) =>
        group is null ? items : items.Where(u => GroupLabel(u) == group);

    public void Dispose()
    {
        _life.Cancel();
        _life.Dispose();
    }

    private sealed class RecipientsState
    {
        public List<AchievementRecipientDto> Items { get; } = [];
        public int TotalCount { get; set; }
        public int Page { get; set; } = 1;
        public bool Loading { get; set; }
        public bool LoadingMore { get; set; }
        public bool Loaded { get; set; }
        public string? Error { get; set; }
        public string? SelectedGroup { get; set; }
    }

    private sealed record GroupCount(string Name, int Count);
}

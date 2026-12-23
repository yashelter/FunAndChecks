using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MudBlazor;

namespace Frontend.Admin.UI;

public sealed partial class ReviewerStatsBoard
{
    [Inject] private AdminsApi Admins { get; set; } = null!;
    [Inject] private MeApi Me { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;

    private const int CUSTOM = -1;
    private const int MOSCOW_OFFSET = 3;
    private static readonly Dictionary<int, string> Periods = new()
    {
        [0] = "Stats_PeriodAll", [1] = "Stats_PeriodToday", [7] = "Stats_Period7Days",
        [30] = "Stats_Period30Days", [CUSTOM] = "Stats_PeriodCustom"
    };
    private static readonly Dictionary<string, string> Panels = new()
    {
        ["Si_Overview"] = Icons.Material.Outlined.Insights,
        ["Si_People"] = Icons.Material.Outlined.People,
        ["Si_Tasks"] = Icons.Material.Outlined.Assignment,
        ["Si_Titles"] = Icons.Material.Outlined.EmojiEvents
    };
    private static readonly DialogOptions Options = new()
    {
        FullWidth = true, MaxWidth = MaxWidth.ExtraLarge, CloseButton = true, CloseOnEscapeKey = true
    };
    private readonly CancellationTokenSource _life = new();
    private List<SubjectDto> _subjects = [];
    private List<GroupDto> _groups = [];
    private IReadOnlyCollection<int> _selected = [];
    private int? _subject;
    private int _period;
    private DateTime? _start, _end;
    private bool _ready, _loading, _open;
    private string? _error;
    private string _panel = "Si_Overview", _context = "";
    private StatisticsReport? _report;
    private string GroupName(int id) => _groups.FirstOrDefault(g => g.Id == id)?.Name ?? "";

    protected override Task OnInitializedAsync() => InitializeAsync();

    private async Task InitializeAsync()
    {
        _loading = true;
        _error = null;
        try
        {
            _subjects = await Me.GetVisibleSubjectsAsync(_life.Token);
            _groups = await Me.GetVisibleGroupsAsync(_life.Token);
            _ready = true;
        }
        catch (ApiException ex) { _error = ex.Message; }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        finally { _loading = false; }
    }

    private async Task OpenAsync(string panel, CancellationToken ct)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(MOSCOW_OFFSET));
        DateOnly? from = _period > 0 ? today.AddDays(1 - _period)
            : _period == CUSTOM && _start.HasValue ? DateOnly.FromDateTime(_start.Value) : null;
        DateOnly? to = _period > 0 ? today : _period == CUSTOM && _end.HasValue ? DateOnly.FromDateTime(_end.Value) : null;
        if (from > to)
        {
            _error = Loc["Si_Dates"];
            return;
        }
        _loading = true;
        _error = null;
        List<int> groups = _selected.ToList();
        string subject = _subjects.FirstOrDefault(x => x.Id == _subject)?.Name ?? Loc["Stats_AllSubjects"].Value;
        string labels = groups.Count == 0 ? Loc["Si_AllGroups"].Value : string.Join(", ", groups.Select(GroupName));
        string period = _period == CUSTOM ? $"{from:dd.MM.yyyy} — {to:dd.MM.yyyy}" : Loc[Periods[_period]].Value;
        _context = $"{subject} · {labels} · {period} · {Loc["Si_Moscow"]}";
        try
        {
            _report = await Admins.ReportAsync(new(_subject, groups, from, to), ct);
            _panel = panel;
            _open = true;
        }
        catch (ApiException ex) { _error = ex.Message; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { _loading = false; }
    }

    public void Dispose()
    {
        _life.Cancel();
        _life.Dispose();
    }
}

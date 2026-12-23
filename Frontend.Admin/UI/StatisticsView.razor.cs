using System.Security.Claims;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;

namespace Frontend.Admin.UI;

public sealed partial class StatisticsView
{
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Auth { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Parameter, EditorRequired] public StatisticsReport Report { get; set; } = null!;
    [Parameter, EditorRequired] public string Panel { get; set; } = "";

    private const int DEFAULT_MIN = 20, NIGHT_START = 22, NIGHT_END = 6, MORNING_END = 9, HOURS = 24, LEADERS = 3;
    private const int TOP = 5, MOSCOW_OFFSET = 3;
    private const string PEOPLE = "Si_People", DASHBOARD = "Si_Overview", TASKS = "Si_Tasks";
    private enum ClientOrder { Days, Checks, Tasks }
    private sealed record Metric(string Key, Func<ReviewerReport, double?> Read, string Unit = "");
    private sealed record Score(ReviewerReport Person, int Value, int? Base = null)
    {
        public decimal Result => Base > 0 ? (decimal)Value / Base.Value : Value;
        public string Display => Base > 0 ? $"{Result:P1} · {Value}/{Base}" : Value.ToString();
    }
    private sealed record Prize(string Icon, string Key, List<Score> Scores, int? BestBase);
    private readonly List<Prize> _prizes = [];
    private List<Metric> _metrics = [];
    private string _view = "", _storage = "";
    private int _minimum = DEFAULT_MIN, _total;
    private Guid _left, _right;
    private bool _duel, _ascending;
    private ClientOrder _order;
    private Metric? _sort;
    private Dictionary<DateOnly, CheckCounts> _days = [];
    private Dictionary<string, int> _groups = [];
    private List<int> _hours = [];
    private List<TaskReport> _tasks = [];
    private ReviewerReport Current => Report.Reviewers.First(r => r.Id == _left);
    private ReviewerReport Rival => Report.Reviewers.First(r => r.Id == _right);
    private static int Checks(ReviewerReport r) => r.Accepted + r.Rejected;
    private static double? Percent(int n, int total) => total == 0 ? null : 100d * n / total;
    private static string Format(double? n, string unit = "") => n.HasValue ? n.Value.ToString("0.#") + unit : "—";
    private static string Width(double value, double max) => FormattableString.Invariant($"width:{100 * value / Math.Max(1, max):0.##}%");
    private static string Tint(ReviewerReport r) => r.Color is { Length: 7 } color && color[0] == '#' && color.Skip(1).All(Uri.IsHexDigit)
        ? $"--ink:{color}" : "";
    private static string Last(ReviewerReport r) => r.LastUtc?.AddHours(MOSCOW_OFFSET).ToString("dd.MM.yyyy HH:mm") ?? "—";
    private static int Passed(TaskReport t) => t.Funnel.Values.Sum();
    private static double? FirstRate(TaskReport t) => Percent(t.Funnel.GetValueOrDefault(1), Passed(t));
    private static double? Average(TaskReport t) => Passed(t) == 0 ? null : t.Funnel.Sum(x => (double)x.Key * x.Value) / Passed(t);
    private static string Heat(double value, double max) => FormattableString.Invariant($"--heat:{100 * value / Math.Max(1, max):0.#}%");
    private IEnumerable<Prize> Wins(ReviewerReport r) => _prizes.Where(p => p.Scores.Count > 0 &&
        p.Scores.Any(x => x.Person.Id == r.Id && x.Result == p.Scores[0].Result));
    private static int ClientValue(StudentChecks c, ClientOrder order) => order switch
    {
        ClientOrder.Checks => c.Checks, ClientOrder.Tasks => c.Tasks, _ => c.Days
    };

    private IEnumerable<StudentChecks> Clients => Current.Students.OrderByDescending(c => ClientValue(c, _order))
        .ThenBy(c => c.Name).Take(TOP);

    protected override async Task OnInitializedAsync()
    {
        _view = Panel;
        _left = Report.Reviewers.FirstOrDefault()?.Id ?? Guid.Empty;
        _right = Report.Reviewers.Skip(1).FirstOrDefault()?.Id ?? Guid.Empty;
        _total = Report.Reviewers.Sum(Checks);
        _days = Report.Reviewers.SelectMany(r => r.Days).GroupBy(x => x.Key)
            .ToDictionary(g => g.Key, g => new CheckCounts(g.Sum(x => x.Value.Checks), g.Sum(x => x.Value.Accepted)));
        _hours = Enumerable.Range(0, HOURS).Select(h => Report.Reviewers.Sum(r => r.Hours[h])).ToList();
        _groups = Report.Reviewers.SelectMany(r => r.Groups).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Sum(x => x.Value));
        _tasks = Report.Tasks.Where(t => t.Checks > 0).OrderByDescending(t => Average(t)).ThenBy(FirstRate).ToList();
        _metrics =
        [
            new("Si_Checks", r => Checks(r)),
            new("Si_Accepted", r => r.Accepted),
            new("Si_Rejected", r => r.Rejected),
            new("Si_Rate", r => Percent(r.Accepted, Checks(r)), "%"),
            new("Si_Students", r => r.Students.Count),
            new("Si_Average", r => r.Students.Count == 0 ? null : r.Students.Average(s => s.Tasks)),
            new("Si_Share", r => Percent(Checks(r), _total), "%"),
            new("Si_Days", r => r.Days.Count),
            new("Si_PerDay", r => r.Days.Count == 0 ? null : (double)Checks(r) / r.Days.Count),
            new("Si_Queue", r => r.Queue),
            new("Si_Slots", r => r.Slots),
            new("Si_Visitors", r => r.Visitors),
            new("Si_Grades", r => r.Grades),
            new("Si_Sessions", r => r.Sessions),
            new("Si_Marks", r => r.Marks),
            new("Si_Variants", r => r.Variants),
            new("Si_Awards", r => r.Awards),
            new("Si_Total", r => Checks(r) + r.Queue + r.Slots + r.Grades + r.Sessions + r.Marks + r.Variants + (r.Awards ?? 0)),
            new("Si_Wins", r => Wins(r).Count()),
        ];
        string? user = (await Auth.GetAuthenticationStateAsync()).User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        _storage = $"fc-stats-min-{user}";
        try
        {
            if (int.TryParse(await JS.InvokeAsync<string?>("localStorage.getItem", _storage), out int saved) && saved > 0)
            {
                _minimum = saved;
            }
        }
        catch (JSException) { }
        Recalculate();
    }

    private async Task MinimumAsync(ChangeEventArgs args)
    {
        if (!int.TryParse(args.Value?.ToString(), out int value) || value < 1)
        {
            return;
        }
        _minimum = value;
        Recalculate();
        try { await JS.InvokeVoidAsync("localStorage.setItem", _storage, value); }
        catch (JSException) { }
    }

    private void Recalculate()
    {
        _prizes.Clear();
        void Add(string icon, string key, Func<ReviewerReport, Score> evaluate)
        {
            List<Score> scores = Report.Reviewers.Select(evaluate).ToList();
            _prizes.Add(new(icon, key, scores.Where(x => x.Base.HasValue ? x.Base >= _minimum : x.Value > 0)
                .OrderByDescending(x => x.Result).ThenBy(x => x.Person.Name).ToList(), scores.Max(x => x.Base)));
        }
        Add("👑", "Si_Title0", r => new(r, r.Accepted));
        Add("💀", "Si_Title1", r => new(r, r.Rejected, Checks(r)));
        Add("😇", "Si_Title2", r => new(r, r.Accepted, Checks(r)));
        Add("🔨", "Si_Title3", r => new(r, r.Rejected));
        Add("🌙", "Si_Title4", r => new(r, r.Hours.Take(NIGHT_END).Sum() + r.Hours.Skip(NIGHT_START).Sum()));
        Add("🐓", "Si_Title5", r => new(r, r.Hours[NIGHT_END..MORNING_END].Sum()));
        Add("📚", "Si_Title6", r => new(r, r.Characters));
        Add("🤐", "Si_Title7", r => new(r, r.Rejected - r.CommentedReturns, r.Rejected));
        Add("⚡", "Si_Title8", r => new(r, r.Days.Values.Select(d => d.Checks).DefaultIfEmpty().Max()));
        Add("🔥", "Si_Title9", r => new(r, r.Streak));
        Add("🫂", "Si_Title10", r => new(r, r.Students.Count));
        Add("🔁", "Si_Title11", r => new(r, r.RepeatRecord));
        Add("🚑", "Si_Title12", r => new(r, r.Rescues));
        Add("🏭", "Si_Title13", r => new(r, r.Queue + r.Slots));
        Add("🗓", "Si_Title14", r => new(r, r.Weekend));
        Add("🎯", "Si_Title15", r => new(r, r.FirstAccepted, r.FirstChecks));
        Add("🌍", "Si_Title16", r => new(r, r.Groups.Keys.Count(g => g != "—")));
    }

    private void SelectPerson(Guid id)
    {
        if (_right == id)
        {
            _right = _left;
        }
        _left = id;
        _view = PEOPLE;
    }

    private void Sort(Metric metric)
    {
        _ascending = _sort == metric && !_ascending;
        _sort = metric;
    }

    private IEnumerable<ReviewerReport> Ordered => _sort == null ? Report.Reviewers :
        _ascending ? Report.Reviewers.OrderBy(_sort.Read) : Report.Reviewers.OrderByDescending(_sort.Read);
}

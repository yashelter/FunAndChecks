using Frontend.Shared.Models;

namespace Frontend.Shared.UI;

/// <summary>Чем закончился переход к строке студента в таблице результатов.</summary>
public enum ResultsRowJump
{
    /// <summary>Строка видна в текущем фильтре, таблица прокручена к ней.</summary>
    Shown,
    /// <summary>Студент есть в снимке, но его строку скрывает фильтр таблицы.</summary>
    HiddenByFilter,
    /// <summary>Студента нет в снимке предмета.</summary>
    Missing,
}

/// <summary>
/// Что пользователь настроил в таблице результатов: поиск по ФИО, группа, сортировка по одной колонке
/// и режим уникальных мест. Запоминается на время перехода в профиль (<see cref="Frontend.Shared.Services.ResultsNavigationState"/>).
/// </summary>
public sealed record ResultsViewState(string Search = "", string? Group = null, string? SortKey = null, bool Descending = false,
    bool UniqueRanks = false)
{
    public const string SortRank = "rank", SortName = "name", SortTotal = "total", SortGroup = "group";

    public static readonly ResultsViewState Default = new();

    public bool HasFilter => !string.IsNullOrWhiteSpace(Search) || !string.IsNullOrEmpty(Group);

    public ResultsViewState WithoutFilter() => this with { Search = "", Group = null };

    /// <summary>Клик по шапке: по возрастанию → по убыванию → порядок сервера.</summary>
    public ResultsViewState ToggleSort(string key) =>
        SortKey != key ? this with { SortKey = key, Descending = false }
        : !Descending ? this with { Descending = true }
        : this with { SortKey = null, Descending = false };
}

/// <summary>
/// Строки таблицы в том порядке, в каком их видит пользователь: после поиска, фильтра по группе и сортировки.
/// Строки виртуализированы — в DOM есть только видимые, поэтому прокрутить к студенту можно лишь по номеру строки.
/// </summary>
public static class ResultsRowLocator
{
    /// <param name="extraSort">Ключ сортировки дополнительной колонки (варианты) по её <c>SortKey</c>.</param>
    /// <returns>Тот же список, если ни фильтра, ни сортировки нет.</returns>
    public static List<StudentResultRowDto> Apply(List<StudentResultRowDto> rows, ResultsViewState state,
        Func<string, Func<StudentResultRowDto, IComparable>?>? extraSort = null)
    {
        IEnumerable<StudentResultRowDto> view = rows;
        string search = state.Search.Trim();
        if (search.Length > 0)
        {
            view = view.Where(r => r.FullName.Contains(search, StringComparison.CurrentCultureIgnoreCase));
        }
        if (!string.IsNullOrEmpty(state.Group))
        {
            view = view.Where(r => r.GroupName == state.Group);
        }

        List<StudentResultRowDto> visible = rows;
        if (state.HasFilter)
        {
            visible = view.ToList();
        }

        if (state.UniqueRanks)
        {
            // Порядок строк с сервера уже учитывает (Σ desc, кто раньше достиг, ФИО),
            // поэтому уникальные места идут подряд в этом порядке.
            if (ReferenceEquals(visible, rows))
                visible = visible.ToList();
            // На случай, если переданные строки не были отсортированы по Σ, используем устойчивую сортировку.
            visible = visible.OrderByDescending(row => row.TotalPoints).ToList();
            for (int i = 0; i < visible.Count; i++)
            {
                visible[i] = visible[i] with { Rank = i + 1 };
            }
        }
        else if (state.HasFilter)
        {
            Dictionary<int, int> ranks = [];
            int nextRank = 1;
            foreach ((int points, int count) in visible.CountBy(row => row.TotalPoints).OrderByDescending(pair => pair.Key))
            {
                ranks[points] = nextRank;
                nextRank += count;
            }

            for (int i = 0; i < visible.Count; i++)
            {
                StudentResultRowDto row = visible[i];
                visible[i] = row with { Rank = ranks[row.TotalPoints] };
            }
        }

        // OrderBy устойчив: при равных ключах остаётся порядок сервера.
        IOrderedEnumerable<StudentResultRowDto>? sorted = state.SortKey switch
        {
            null => null,
            ResultsViewState.SortRank => Order(visible, r => r.Rank, state.Descending),
            ResultsViewState.SortTotal => Order(visible, r => r.TotalPoints, state.Descending),
            ResultsViewState.SortName => state.Descending
                ? visible.OrderByDescending(r => r.FullName, StringComparer.CurrentCultureIgnoreCase)
                : visible.OrderBy(r => r.FullName, StringComparer.CurrentCultureIgnoreCase),
            ResultsViewState.SortGroup => state.Descending
                ? visible.OrderByDescending(r => r.GroupName, StringComparer.CurrentCultureIgnoreCase)
                : visible.OrderBy(r => r.GroupName, StringComparer.CurrentCultureIgnoreCase),
            var key => extraSort?.Invoke(key) is { } selector ? Order(visible, selector, state.Descending) : null,
        };
        return sorted?.ToList() ?? visible;
    }

    private static IOrderedEnumerable<StudentResultRowDto> Order<TKey>(IEnumerable<StudentResultRowDto> rows,
        Func<StudentResultRowDto, TKey> key, bool descending) =>
        descending ? rows.OrderByDescending(key) : rows.OrderBy(key);

    /// <summary>Индекс строки студента среди видимых строк или -1, если фильтр её скрывает.</summary>
    public static int VisibleIndex(IReadOnlyList<StudentResultRowDto> visible, Guid studentId)
    {
        for (var i = 0; i < visible.Count; i++)
            if (visible[i].StudentId == studentId) return i;
        return -1;
    }
}

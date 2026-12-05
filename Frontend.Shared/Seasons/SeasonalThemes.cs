using Frontend.Shared.Services;

namespace Frontend.Shared.Seasons;

/// <summary>Какие сезонные темы идут сейчас и какие из них пользователь оставил включёнными.</summary>
public sealed class SeasonalThemes(IEnumerable<ISeasonalTheme> themes, DashboardAppearanceService appearance, TimeProvider clock)
{
    public IReadOnlyList<ISeasonalTheme> All { get; } = themes.ToList();

    /// <summary>Темы, чьё окно включает сегодняшнюю дату (сначала праздничные, затем фоновый сезон).</summary>
    public IReadOnlyList<ISeasonalTheme> InSeason =>
        All.Where(t => t.Window.Contains(Today))
           .OrderByDescending(t => t.IsHoliday)
           .ThenBy(t => t.Id, StringComparer.Ordinal)
           .ToList();

    /// <summary>Идут сейчас и не выключены пользователем (упорядочены по приоритету: праздник выше сезона).</summary>
    public IReadOnlyList<ISeasonalTheme> Enabled =>
        InSeason.Where(t => appearance.IsSeasonEnabled(t.Id)).ToList();

    /// <summary>Единственная активная тема для отрисовки (если включён праздник — он перекрывает фоновый сезон).</summary>
    public ISeasonalTheme? Primary => Enabled.FirstOrDefault();

    public string? PrimaryId => Primary?.Id;

    public string? PrimaryPhase => Primary?.Phase(Today);

    public SeasonalButtonStyle? PrimaryButton => Primary?.GetPrimaryButton(Today);

    public event Action<SeasonalCelebration>? Celebrated;

    public bool IsOn(string id) => Primary?.Id == id;

    public string? GetText(SeasonalTextSlot slot) => Primary?.GetText(slot, Today);

    /// <summary>Запускает короткий сезонный эффект (например, конфетти при успехе), если хоть одна тема включена.</summary>
    public void Celebrate(SeasonalCelebration kind = SeasonalCelebration.Success)
    {
        if (Primary is null) return;
        Celebrated?.Invoke(kind);
    }

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
}

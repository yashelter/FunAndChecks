using Frontend.Shared.Services;

namespace Frontend.Shared.Seasons;

/// <summary>Какие сезонные темы идут сейчас и какие из них пользователь оставил включёнными.</summary>
public sealed class SeasonalThemes(IEnumerable<ISeasonalTheme> themes, DashboardAppearanceService appearance, TimeProvider clock)
{
    public IReadOnlyList<ISeasonalTheme> All { get; } = themes.ToList();

    /// <summary>Темы, чьё окно включает сегодняшнюю дату (по часам браузера).</summary>
    public IReadOnlyList<ISeasonalTheme> InSeason => All.Where(t => t.Window.Contains(Today)).ToList();

    /// <summary>Идут сейчас и не выключены пользователем.</summary>
    public IReadOnlyList<ISeasonalTheme> Enabled => InSeason.Where(t => appearance.IsSeasonEnabled(t.Id)).ToList();

    /// <summary>Первая активная и включённая тема — задаёт общий атрибут оформления на оболочке.</summary>
    public ISeasonalTheme? Primary => Enabled.FirstOrDefault();

    public string? PrimaryId => Primary?.Id;

    public string? PrimaryPhase => Primary?.Phase(Today);

    public SeasonalButtonStyle? PrimaryButton => Enabled.Select(t => t.GetPrimaryButton(Today)).FirstOrDefault(b => b is not null);

    public event Action<SeasonalCelebration>? Celebrated;

    public bool IsOn(string id) => Enabled.Any(t => t.Id == id);

    public string? GetText(SeasonalTextSlot slot) =>
        Enabled.Select(t => t.GetText(slot, Today)).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

    /// <summary>Запускает короткий сезонный эффект (например, конфетти при успехе), если хоть одна тема включена.</summary>
    public void Celebrate(SeasonalCelebration kind = SeasonalCelebration.Success)
    {
        if (Enabled.Count == 0) return;
        Celebrated?.Invoke(kind);
    }

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
}

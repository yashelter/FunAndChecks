using Frontend.Shared.Community;
using Frontend.Shared.UI;

namespace Frontend.Shared.Seasons;

/// <summary>
/// Зима и Новый год: снегопад, гирлянда вдоль верхнего края, иней, сугробы, снеговик с метелью и ёлка с салютом;
/// снежинка в колпаке вместо значка и праздничное оформление кнопок.
/// </summary>
public sealed class WinterTheme : ISeasonalTheme
{
    public const string Key = "winter";
    public const string NewYearPhase = "new-year";

    private static readonly SeasonalWindow NewYearWindow = new(12, 1, 1, 14);
    private static readonly SeasonalWindow NewYearEveWindow = new(12, 30, 1, 3);

    public string Id => Key;
    public string Title => CommunityText.T("Зима и Новый год", "Winter & New Year");
    public string Description => CommunityText.T(
        "Снег, гирлянда, ёлка, снеговик, салют и новогодние мелочи с 1 декабря по конец февраля.",
        "Snow, garland, tree, snowman, confetti bursts and holiday touches from December 1 through February.");
    public SeasonalWindow Window { get; } = new(12, 1, 2, 29);
    public Type? Decorations => typeof(WinterAnimations);
    public Type? BrandMark => typeof(WinterBrandMark);

    public string? Phase(DateOnly today) => NewYearWindow.Contains(today) ? NewYearPhase : null;

    public SeasonalButtonStyle? GetPrimaryButton(DateOnly today) =>
        new("fc-winter-btn", typeof(WinterButtonIcon));

    public string? GetText(SeasonalTextSlot slot, DateOnly today) => slot switch
    {
        SeasonalTextSlot.BrandCaption when NewYearEveWindow.Contains(today) =>
            CommunityText.T("С Новым годом! ✨", "Happy New Year! ✨"),
        SeasonalTextSlot.EmptyAvailableQueues when NewYearWindow.Contains(today) =>
            CommunityText.T(
                "Сейчас открытых очередей нет — самое время за мандаринами!",
                "No open queues right now — time for tangerines!"),
        SeasonalTextSlot.EmptyMyQueues when NewYearWindow.Contains(today) =>
            CommunityText.T(
                "Вы пока не записаны ни в одну очередь — предновогоднее спокойствие.",
                "You are not in any queue yet — calm holiday vibes."),
        _ => null
    };
}

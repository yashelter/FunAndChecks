using Frontend.Shared.Community;
using Frontend.Shared.UI;

namespace Frontend.Shared.Seasons;

/// <summary>
/// 8 Марта (1–15 марта): мимоза, летящие лепестки и букет тюльпанов; тюльпан вместо значка.
/// </summary>
public sealed class March8Theme : ISeasonalTheme
{
    public const string Key = "march8";
    private static readonly SeasonalWindow PeakDay = new(3, 7, 3, 9);

    public string Id => Key;
    public string Title => CommunityText.T("8 Марта", "March 8");
    public string Description => CommunityText.T(
        "Тюльпаны, мимоза, нежные лепестки и праздничный салют с 1 по 15 марта (перекрывает весну).",
        "Tulips, mimosa, floating petals and festive confetti from March 1 to March 15 (overrides Spring).");
    public SeasonalWindow Window { get; } = new(3, 1, 3, 15);
    public bool IsHoliday => true;
    public Type? Decorations => typeof(March8Animations);
    public Type? BrandMark => typeof(March8BrandMark);

    public SeasonalButtonStyle? GetPrimaryButton(DateOnly today) =>
        new("fc-march8-btn", typeof(March8ButtonIcon));

    public string? GetText(SeasonalTextSlot slot, DateOnly today) => slot switch
    {
        SeasonalTextSlot.BrandCaption when PeakDay.Contains(today) =>
            CommunityText.T("С 8 Марта! 🌷", "Happy Women's Day! 🌷"),
        SeasonalTextSlot.EmptyAvailableQueues => CommunityText.T(
            "Очередей пока нет — отличный повод подарить себе весеннее настроение!",
            "No open queues right now — enjoy the festive spring mood!"),
        SeasonalTextSlot.EmptyMyQueues => CommunityText.T(
            "Вы пока не записаны ни в одну очередь — праздничная передышка.",
            "You are not in any queue yet — a lovely festive break."),
        _ => null
    };
}

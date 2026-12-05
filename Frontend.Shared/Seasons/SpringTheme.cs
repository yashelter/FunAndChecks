using Frontend.Shared.Community;
using Frontend.Shared.UI;

namespace Frontend.Shared.Seasons;

/// <summary>
/// Весна: лепестки цветения, цветущая веточка в углу, росток-цветок и бабочка; цветок вместо значка.
/// </summary>
public sealed class SpringTheme : ISeasonalTheme
{
    public const string Key = "spring";

    public string Id => Key;
    public string Title => CommunityText.T("Весна", "Spring");
    public string Description => CommunityText.T(
        "Лепестки сакуры, распускающийся цветок, бабочка и весенние краски с 1 марта по 31 мая.",
        "Cherry petals, a blooming flower, a butterfly and fresh spring accents from March 1 to May 31.");
    public SeasonalWindow Window { get; } = new(3, 1, 5, 31);
    public Type? Decorations => typeof(SpringAnimations);
    public Type? BrandMark => typeof(SpringBrandMark);

    public SeasonalButtonStyle? GetPrimaryButton(DateOnly today) =>
        new("fc-spring-btn", typeof(SpringButtonIcon));

    public string? GetText(SeasonalTextSlot slot, DateOnly today) => slot switch
    {
        SeasonalTextSlot.EmptyAvailableQueues => CommunityText.T(
            "Свободных очередей пока нет — самое время подышать весенним воздухом!",
            "No open queues right now — enjoy the spring breeze!"),
        SeasonalTextSlot.EmptyMyQueues => CommunityText.T(
            "Вы пока не записаны ни в одну очередь — весеннее спокойствие.",
            "You are not in any queue yet — calm spring vibes."),
        _ => null
    };
}

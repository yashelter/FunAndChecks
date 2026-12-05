using Frontend.Shared.Community;
using Frontend.Shared.UI;

namespace Frontend.Shared.Seasons;

/// <summary>
/// Лето: тёплое солнце в углу, светлячки/пыльца, мыльные пузыри и бумажный кораблик на волне; солнце вместо значка.
/// </summary>
public sealed class SummerTheme : ISeasonalTheme
{
    public const string Key = "summer";

    public string Id => Key;
    public string Title => CommunityText.T("Лето", "Summer");
    public string Description => CommunityText.T(
        "Солнечные лучи, мыльные пузыри, бумажный кораблик и летнее тепло с 1 июня по 31 августа.",
        "Sunbeams, soap bubbles, a paper sailboat and summer warmth from June 1 to August 31.");
    public SeasonalWindow Window { get; } = new(6, 1, 8, 31);
    public Type? Decorations => typeof(SummerAnimations);
    public Type? BrandMark => typeof(SummerBrandMark);

    public SeasonalButtonStyle? GetPrimaryButton(DateOnly today) =>
        new("fc-summer-btn", typeof(SummerButtonIcon));

    public string? GetText(SeasonalTextSlot slot, DateOnly today) => slot switch
    {
        SeasonalTextSlot.EmptyAvailableQueues => CommunityText.T(
            "Очередей пока нет — можно немного погреться на летнем солнце!",
            "No open queues right now — time to soak up some summer sun!"),
        SeasonalTextSlot.EmptyMyQueues => CommunityText.T(
            "Вы пока не записаны ни в одну очередь — лёгкое летнее затишье.",
            "You are not in any queue yet — easy summer calm."),
        _ => null
    };
}

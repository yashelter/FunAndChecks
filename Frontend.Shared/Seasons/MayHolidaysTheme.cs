using Frontend.Shared.Community;
using Frontend.Shared.UI;

namespace Frontend.Shared.Seasons;

/// <summary>
/// Майские каникулы (20 апреля – 15 мая): флажки вдоль шапки, воздушный змей, костёр и пушинки одуванчика.
/// </summary>
public sealed class MayHolidaysTheme : ISeasonalTheme
{
    public const string Key = "may-holidays";
    private static readonly SeasonalWindow PeakWeek = new(5, 1, 5, 10);

    public string Id => Key;
    public string Title => CommunityText.T("Майские каникулы", "May Holidays");
    public string Description => CommunityText.T(
        "Праздничные флажки, воздушный змей, костёр и пушинки с 20 апреля по 15 мая (перекрывает весну).",
        "Festive bunting, a kite, a campfire and dandelion seeds from April 20 to May 15 (overrides Spring).");
    public SeasonalWindow Window { get; } = new(4, 20, 5, 15);
    public bool IsHoliday => true;
    public Type? Decorations => typeof(MayHolidaysAnimations);
    public Type? BrandMark => typeof(MayHolidaysBrandMark);

    public SeasonalButtonStyle? GetPrimaryButton(DateOnly today) =>
        new("fc-may-btn", typeof(MayHolidaysButtonIcon));

    public string? GetText(SeasonalTextSlot slot, DateOnly today) => slot switch
    {
        SeasonalTextSlot.BrandCaption when PeakWeek.Contains(today) =>
            CommunityText.T("Майские каникулы! ☀️", "May Holidays! ☀️"),
        SeasonalTextSlot.EmptyAvailableQueues => CommunityText.T(
            "Очередей сейчас нет — время вылазки на природу и шашлыков!",
            "No open queues right now — time for a May picnic!"),
        SeasonalTextSlot.EmptyMyQueues => CommunityText.T(
            "Вы пока не записаны ни в одну очередь — майский отдых.",
            "You are not in any queue yet — May holiday chill."),
        _ => null
    };
}

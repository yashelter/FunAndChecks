using Frontend.Shared.Community;
using Frontend.Shared.UI;

namespace Frontend.Shared.Seasons;

/// <summary>
/// Осень: кленовый листопад, куча листьев с ёжиком (по клику — вихрь листьев) и кружка тёплого чая; лист вместо значка.
/// </summary>
public sealed class AutumnTheme : ISeasonalTheme
{
    public const string Key = "autumn";

    public string Id => Key;
    public string Title => CommunityText.T("Осень", "Autumn");
    public string Description => CommunityText.T(
        "Листопад, ёжик в листьях, горячий чай и осенний уют с 1 сентября по 30 ноября.",
        "Falling leaves, a cozy hedgehog, warm tea and autumn hues from September 1 to November 30.");
    public SeasonalWindow Window { get; } = new(9, 1, 11, 30);
    public Type? Decorations => typeof(AutumnAnimations);
    public Type? BrandMark => typeof(AutumnBrandMark);

    public SeasonalButtonStyle? GetPrimaryButton(DateOnly today) =>
        new("fc-autumn-btn", typeof(AutumnButtonIcon));

    public string? GetText(SeasonalTextSlot slot, DateOnly today) => slot switch
    {
        SeasonalTextSlot.EmptyAvailableQueues => CommunityText.T(
            "Очередей пока нет — самое время налить тёплого чая и доделать лабы.",
            "No open queues right now — grab a warm cup of tea!"),
        SeasonalTextSlot.EmptyMyQueues => CommunityText.T(
            "Вы пока не записаны ни в одну очередь — уютная осенняя пауза.",
            "You are not in any queue yet — a cozy autumn pause."),
        _ => null
    };
}

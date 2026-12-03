namespace Frontend.Shared.Seasons;

/// <summary>
/// Сезонное оформление. Реализации находятся и регистрируются автоматически (<see cref="SeasonalThemeRegistration"/>):
/// чтобы добавить тему, достаточно класса с этим интерфейсом и, при желании, компонентов для украшений и значка.
/// Тема показывается в своё окно по дате, если пользователь не выключил её в настройках внешнего вида.
/// </summary>
public interface ISeasonalTheme
{
    /// <summary>Постоянный ключ: по нему хранится выбор пользователя и проверяется тема в разметке.</summary>
    string Id { get; }

    /// <summary>Название в настройках внешнего вида (на языке интерфейса).</summary>
    string Title { get; }

    /// <summary>Пояснение под переключателем в настройках.</summary>
    string Description { get; }

    /// <summary>Когда тема активна — каждый год в эти даты.</summary>
    SeasonalWindow Window { get; }

    /// <summary>Компонент поверх страницы (кабинеты и экран входа); null — без украшений.</summary>
    Type? Decorations { get; }

    /// <summary>Компонент вместо значка FunAndChecks в шапке; null — обычный значок.</summary>
    Type? BrandMark { get; }

    /// <summary>Праздничная тема перекрывает фоновый сезон (например, 8 Марта или Хэллоуин поверх весны/осени).</summary>
    bool IsHoliday => false;

    /// <summary>Необязательная внутренняя фаза внутри окна темы (например, <c>new-year</c> внутри зимы).</summary>
    string? Phase(DateOnly today) => null;

    /// <summary>Сезонное оформление главной кнопки действия (например, записи в очередь); null — обычная кнопка.</summary>
    SeasonalButtonStyle? GetPrimaryButton(DateOnly today) => null;

    /// <summary>Необязательная замена текстового слота на праздничный вариант; null — стандартный текст.</summary>
    string? GetText(SeasonalTextSlot slot, DateOnly today) => null;
}

/// <summary>Оформление сезонной кнопки действия: CSS-класс и необязательный компонент иконки вместо стандартной.</summary>
public sealed record SeasonalButtonStyle(string CssClass, Type? Icon = null);

/// <summary>Текстовые места интерфейса, которые сезонная тема может мягко перекрасить.</summary>
public enum SeasonalTextSlot
{
    BrandCaption,
    EmptyMyQueues,
    EmptyAvailableQueues,
}

/// <summary>Повод для короткого праздничного эффекта, на который откликаются активные декорации.</summary>
public enum SeasonalCelebration
{
    Success,
    Milestone,
}

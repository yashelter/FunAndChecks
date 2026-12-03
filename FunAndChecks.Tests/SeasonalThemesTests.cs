using FluentAssertions;
using Frontend.Shared.Seasons;
using Frontend.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace FunAndChecks.Tests;

/// <summary>
/// Сезонные темы: окно по дате, автоматическая регистрация реализаций в DI и выбор пользователя,
/// который хранится в браузере. Флагов развёртывания нет — тема живёт только своим окном.
/// </summary>
public class SeasonalThemesTests
{
    [Theory]
    [InlineData(10, 19, false)]
    [InlineData(10, 20, true)]
    [InlineData(10, 31, true)]
    [InlineData(11, 2, true)]
    [InlineData(11, 3, false)]
    [InlineData(6, 1, false)]
    public void Window_ContainsItsDaysInclusive(int month, int day, bool expected) =>
        new SeasonalWindow(10, 20, 11, 2).Contains(new DateOnly(2026, month, day)).Should().Be(expected);

    [Theory]
    [InlineData(12, 20, true)]
    [InlineData(1, 1, true)]
    [InlineData(1, 10, true)]
    [InlineData(1, 11, false)]
    [InlineData(12, 19, false)]
    public void Window_CanCrossNewYear(int month, int day, bool expected) =>
        new SeasonalWindow(12, 20, 1, 10).Contains(new DateOnly(2027, month, day)).Should().Be(expected);

    [Fact]
    public void AddSeasonalThemes_RegistersEveryImplementationAsAList()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IJSRuntime>(new AppearanceJsRuntime([]));
        services.AddScoped<DashboardAppearanceService>();

        services.AddSeasonalThemes();
        services.AddSeasonalThemes(); // повторный вызов не дублирует темы
        using var provider = services.BuildServiceProvider();

        var themes = provider.GetServices<ISeasonalTheme>().ToList();
        themes.Should().ContainSingle(t => t is HalloweenTheme);
        themes.Should().ContainSingle(t => t is WinterTheme);
        themes.Should().ContainSingle(t => t is SpringTheme);
        themes.Should().ContainSingle(t => t is SummerTheme);
        themes.Should().ContainSingle(t => t is AutumnTheme);
        themes.Should().ContainSingle(t => t is March8Theme);
        themes.Should().ContainSingle(t => t is MayHolidaysTheme);
        themes.Select(t => t.Id).Should().OnlyHaveUniqueItems();
        themes.Select(t => t.BrandMark).Should().OnlyHaveUniqueItems();
        themes.Select(t => t.Decorations).Should().OnlyHaveUniqueItems();
        provider.CreateScope().ServiceProvider.GetRequiredService<SeasonalThemes>().All.Should().HaveCount(themes.Count);
    }

    [Fact]
    public async Task Halloween_IsOnlyActiveInsideItsWindow()
    {
        var appearance = await AppearanceAsync([]);

        Themes(appearance, new DateOnly(2026, 10, 24)).IsOn(HalloweenTheme.Key).Should().BeTrue();
        Themes(appearance, new DateOnly(2026, 11, 3)).IsOn(HalloweenTheme.Key).Should().BeFalse();
        Themes(appearance, new DateOnly(2026, 11, 3)).InSeason.Should().BeEmpty();
    }

    [Theory]
    [InlineData(11, 30, false)]
    [InlineData(12, 1, true)]
    [InlineData(12, 31, true)]
    [InlineData(1, 31, true)]
    [InlineData(2, 28, true)]
    [InlineData(3, 1, false)]
    public async Task Winter_RunsAcrossDecemberJanuaryAndFebruary(int month, int day, bool expected)
    {
        var appearance = await AppearanceAsync([]);
        var themes = new SeasonalThemes([new HalloweenTheme(), new WinterTheme()], appearance, new FixedClock(new DateOnly(2027, month, day)));

        themes.IsOn(WinterTheme.Key).Should().Be(expected);
    }

    [Fact]
    public void BaseSeasonsCoverEveryDayOfYear_AndHolidaysDoNotOverlapEachOther()
    {
        // На каждый день года приходится ровно один базовый сезон и не больше одного праздника,
        // поэтому две однотипные темы никогда не спорят за значок и украшения.
        using var provider = new ServiceCollection().AddSeasonalThemes().BuildServiceProvider();
        var all = provider.GetServices<ISeasonalTheme>().ToList();
        for (var day = new DateOnly(2028, 1, 1); day.Year == 2028; day = day.AddDays(1))
        {
            all.Count(t => !t.IsHoliday && t.Window.Contains(day))
                .Should().Be(1, $"{day:dd.MM} must belong to exactly one base season");
            all.Count(t => t.IsHoliday && t.Window.Contains(day))
                .Should().BeLessThanOrEqualTo(1, $"{day:dd.MM} can have at most one holiday");
        }
    }

    [Theory]
    [InlineData(2028, 2, 29, WinterTheme.Key)]
    [InlineData(2028, 3, 8, March8Theme.Key)]
    [InlineData(2028, 3, 20, SpringTheme.Key)]
    [InlineData(2028, 4, 20, MayHolidaysTheme.Key)]
    [InlineData(2028, 5, 15, MayHolidaysTheme.Key)]
    [InlineData(2028, 5, 16, SpringTheme.Key)]
    [InlineData(2028, 7, 15, SummerTheme.Key)]
    [InlineData(2028, 9, 15, AutumnTheme.Key)]
    [InlineData(2028, 10, 25, HalloweenTheme.Key)]
    [InlineData(2028, 11, 10, AutumnTheme.Key)]
    public async Task PrimaryTheme_SelectsHolidayOverSeason_AndEveryDateHasTheme(int year, int month, int day, string expectedId)
    {
        var all = new ISeasonalTheme[]
        {
            new WinterTheme(), new SpringTheme(), new SummerTheme(), new AutumnTheme(),
            new March8Theme(), new MayHolidaysTheme(), new HalloweenTheme()
        };
        var themes = new SeasonalThemes(all, await AppearanceAsync([]), new FixedClock(new DateOnly(year, month, day)));

        themes.PrimaryId.Should().Be(expectedId);
        themes.IsOn(expectedId).Should().BeTrue();
    }

    [Fact]
    public async Task DisablingHoliday_RevealsUnderlyingSeason_AndBothAreToggleable()
    {
        var all = new ISeasonalTheme[] { new SpringTheme(), new MayHolidaysTheme() };
        var appearance = await AppearanceAsync([MayHolidaysTheme.Key]);
        var themes = new SeasonalThemes(all, appearance, new FixedClock(new DateOnly(2028, 5, 1)));

        themes.InSeason.Select(t => t.Id).Should().Equal(MayHolidaysTheme.Key, SpringTheme.Key);
        themes.PrimaryId.Should().Be(SpringTheme.Key);
        themes.IsOn(MayHolidaysTheme.Key).Should().BeFalse();
        themes.IsOn(SpringTheme.Key).Should().BeTrue();
    }

    [Fact]
    public async Task TurnedOffTheme_StaysInSettingsButIsNotShown()
    {
        var appearance = await AppearanceAsync([HalloweenTheme.Key]);
        var themes = Themes(appearance, new DateOnly(2026, 10, 24));

        themes.InSeason.Should().ContainSingle(t => t.Id == HalloweenTheme.Key);
        themes.Enabled.Should().BeEmpty();
        themes.IsOn(HalloweenTheme.Key).Should().BeFalse();
    }

    [Fact]
    public async Task SwitchingThemeOff_SavesItToBrowserStorage()
    {
        var js = new AppearanceJsRuntime([]);
        var appearance = new DashboardAppearanceService(js);
        await appearance.InitializeAsync();

        await appearance.SetSeasonEnabledAsync(HalloweenTheme.Key, false);

        appearance.IsSeasonEnabled(HalloweenTheme.Key).Should().BeFalse();
        var apply = js.Calls.Last(call => call.Identifier == "dashboardAppearance.apply");
        apply.Args[5].Should().BeEquivalentTo(new[] { HalloweenTheme.Key });
        apply.Args[6].Should().Be(true); // сохранить в localStorage

        await appearance.SetSeasonEnabledAsync(HalloweenTheme.Key, true);
        js.Calls.Last(call => call.Identifier == "dashboardAppearance.apply").Args[5].Should().BeEquivalentTo(Array.Empty<string>());
    }

    [Theory]
    [InlineData(12, 1, "new-year")]
    [InlineData(12, 31, "new-year")]
    [InlineData(1, 14, "new-year")]
    [InlineData(1, 15, null)]
    [InlineData(1, 30, null)]
    public async Task Winter_ExposesNewYearPhase_UntilMidJanuary(int month, int day, string? expectedPhase)
    {
        var appearance = await AppearanceAsync([]);
        var themes = new SeasonalThemes([new WinterTheme()], appearance, new FixedClock(new DateOnly(2027, month, day)));

        themes.PrimaryId.Should().Be(WinterTheme.Key);
        themes.PrimaryPhase.Should().Be(expectedPhase);
    }

    [Fact]
    public async Task Themes_ProvidePrimaryButtonAndSeasonalTexts()
    {
        var appearance = await AppearanceAsync([]);

        var halloween = Themes(appearance, new DateOnly(2026, 10, 31));
        halloween.PrimaryButton.Should().NotBeNull();
        halloween.PrimaryButton!.CssClass.Should().Be("fc-halloween-btn");

        var newYearEve = new SeasonalThemes([new WinterTheme()], appearance, new FixedClock(new DateOnly(2026, 12, 31)));
        newYearEve.PrimaryButton.Should().NotBeNull();
        newYearEve.PrimaryButton!.CssClass.Should().Be("fc-winter-btn");
        newYearEve.GetText(SeasonalTextSlot.EmptyAvailableQueues).Should().NotBeNullOrWhiteSpace();
        newYearEve.GetText(SeasonalTextSlot.BrandCaption).Should().NotBeNullOrWhiteSpace();

        var lateWinter = new SeasonalThemes([new WinterTheme()], appearance, new FixedClock(new DateOnly(2027, 1, 20)));
        lateWinter.GetText(SeasonalTextSlot.EmptyAvailableQueues).Should().BeNull();
        lateWinter.GetText(SeasonalTextSlot.BrandCaption).Should().BeNull();
    }

    [Fact]
    public async Task Celebrate_FiresOnlyWhenAnyThemeIsEnabled()
    {
        var on = new SeasonalThemes([new WinterTheme()], await AppearanceAsync([]), new FixedClock(new DateOnly(2026, 12, 15)));
        var received = new List<SeasonalCelebration>();
        on.Celebrated += received.Add;
        on.Celebrate(SeasonalCelebration.Milestone);
        received.Should().Equal(SeasonalCelebration.Milestone);

        var disabled = new SeasonalThemes([new WinterTheme()], await AppearanceAsync([WinterTheme.Key]), new FixedClock(new DateOnly(2026, 12, 15)));
        var muted = new List<SeasonalCelebration>();
        disabled.Celebrated += muted.Add;
        disabled.Celebrate(SeasonalCelebration.Success);
        muted.Should().BeEmpty();

        var offSeason = new SeasonalThemes([new WinterTheme()], await AppearanceAsync([]), new FixedClock(new DateOnly(2026, 6, 1)));
        offSeason.Celebrated += muted.Add;
        offSeason.Celebrate(SeasonalCelebration.Success);
        muted.Should().BeEmpty();
    }

    private static SeasonalThemes Themes(DashboardAppearanceService appearance, DateOnly today) =>
        new([new HalloweenTheme()], appearance, new FixedClock(today));

    private static async Task<DashboardAppearanceService> AppearanceAsync(string[] disabled)
    {
        var appearance = new DashboardAppearanceService(new AppearanceJsRuntime(disabled));
        await appearance.InitializeAsync();
        return appearance;
    }

    private sealed class FixedClock(DateOnly today) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(today.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    /// <summary>Записывает вызовы JS-интеропа и отдаёт сохранённые настройки по ключу load.</summary>
    private sealed class AppearanceJsRuntime(string[] disabledSeasons) : IJSRuntime
    {
        public List<(string Identifier, object?[] Args)> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (identifier == "dashboardAppearance.load")
                return ValueTask.FromResult((TValue)(object)new DashboardAppearanceService.Preferences(true, false, "#66e4c1", disabledSeasons));
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}

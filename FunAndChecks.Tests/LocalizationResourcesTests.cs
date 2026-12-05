using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using FluentAssertions;
using Frontend.Shared.Resources;
using FunAndChecks.Application;
using FunAndChecks.Application.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FunAndChecks.Tests;

public partial class LocalizationResourcesTests
{
    [Fact]
    public void FrontendResources_HaveMatchingKeysAndPlaceholders()
    {
        var resources = new ResourceManager("Frontend.Shared.Resources.AppStrings", typeof(AppStrings).Assembly);
        AssertResourceParity(resources);
    }

    [Fact]
    public void EmailResources_HaveMatchingKeysAndPlaceholders()
    {
        var resources = new ResourceManager(
            "FunAndChecks.Application.Auth.EmailTemplateResources", typeof(IEmailTemplateRenderer).Assembly);
        AssertResourceParity(resources);
    }

    [Fact]
    public void EmailRenderer_UsesRequestedCulture_AndPreservesSecurityCode()
    {
        using var services = new ServiceCollection().AddApplication().BuildServiceProvider();
        var renderer = services.GetRequiredService<IEmailTemplateRenderer>();

        var english = renderer.Render(EmailTemplateKind.PasswordReset, "en-US", "123456");
        var russian = renderer.Render(EmailTemplateKind.PasswordReset, "ru-RU", "123456");

        english.Subject.Should().NotBe(russian.Subject);
        english.HtmlBody.Should().Contain("123456");
        russian.HtmlBody.Should().Contain("123456");
    }

    [Theory]
    [InlineData(EmailTemplateKind.Confirmation, "/confirm-email")]
    [InlineData(EmailTemplateKind.PasswordReset, "/reset-password")]
    public void EmailRenderer_IncludesEncodedLinkAndManualCode(EmailTemplateKind kind, string route)
    {
        const string CODE = "7b6dcf42-6a1e-4e31-8c75-3f21d4e5a907";
        const string ORIGIN = "https://funandchecks.example";
        const string EMAIL = "student+test@example.com";
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Email:PublicUrl"] = ORIGIN }).Build();
        using ServiceProvider services = new ServiceCollection()
            .AddSingleton(configuration).AddApplication().BuildServiceProvider();
        IEmailTemplateRenderer renderer = services.GetRequiredService<IEmailTemplateRenderer>();

        EmailTemplate message = renderer.Render(kind, "ru-RU", CODE, EMAIL);

        message.HtmlBody.Should().Contain($"href=\"{ORIGIN}{route}#code={CODE}&amp;email=student%2Btest%40example.com\"");
        message.HtmlBody.Should().Contain($">{CODE}</p>");
    }

    private static void AssertResourceParity(ResourceManager manager)
    {
        // Нейтральный (en) набор читаем как есть; ru — строго без родительского fallback
        // (спутник компилируется под культуру "ru", не "ru-RU"), чтобы ключ, забытый
        // в ru-файле, не подменился молча нейтральным значением.
        var english = ReadNeutral(manager);
        var russian = ReadExact(manager, "ru");

        russian.Keys.Should().BeEquivalentTo(english.Keys);
        foreach (var key in english.Keys)
        {
            var englishPlaceholders = PlaceholderRegex().Matches(english[key]).Select(m => m.Value);
            var russianPlaceholders = PlaceholderRegex().Matches(russian[key]).Select(m => m.Value);
            russianPlaceholders.Should().Equal(englishPlaceholders, $"resource '{key}' must accept the same arguments");
        }
    }

    private static Dictionary<string, string> ReadNeutral(ResourceManager manager) =>
        manager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);

    private static Dictionary<string, string> ReadExact(ResourceManager manager, string cultureName) =>
        manager.GetResourceSet(CultureInfo.GetCultureInfo(cultureName), createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);

    [GeneratedRegex(@"\{\d+(?:[^}]*)\}")]
    private static partial Regex PlaceholderRegex();
}

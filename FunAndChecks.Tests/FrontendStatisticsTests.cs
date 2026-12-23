using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Frontend.Admin.UI;
using Frontend.Shared.Models;
using Frontend.Shared.Profiles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor.Services;
using NSubstitute;
using Xunit;

namespace FunAndChecks.Tests;

public sealed class FrontendStatisticsTests
{
    [Theory]
    [InlineData("Si_Overview", "si-kpis")]
    [InlineData("Si_People", "si-calendar")]
    [InlineData("Si_Tasks", "si-heat")]
    [InlineData("Si_Titles", "si-winner")]
    public async Task RendersReportAsync(string panel, string marker)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddLocalization();
        services.AddMudServices();
        services.AddSingleton(Substitute.For<IJSRuntime>());
        services.AddSingleton(Substitute.For<NavigationManager>());
        AuthenticationStateProvider auth = Substitute.For<AuthenticationStateProvider>();
        auth.GetAuthenticationStateAsync().Returns(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
        services.AddSingleton(auth);
        services.AddAuthorizationCore();
        services.AddCascadingAuthenticationState();
        services.AddSingleton(new HttpClient(new EmptyLooks()) { BaseAddress = new Uri("https://localhost") });
        services.AddSingleton<ProfileApi>();
        services.AddSingleton<AvatarDirectory>();
        services.AddSingleton<ProfileMediaCache>();
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());
        Guid id = Guid.NewGuid();
        CheckCounts counts = new(2, 1);
        ReviewerReport reviewer = new(id, "Reviewer", null, 1, 1, 0, 0, 0, 0, 0, 0, 0, null, null,
            [new StudentChecks(Guid.NewGuid(), "Student", 1, 2, 1)], new() { [new DateOnly(2026, 12, 1)] = counts },
            new int[24].ToList(), new() { ["A"] = 2 }, 0, 0, 1, 0, 0, 2, 0, 1);
        TaskReport task = new(1, "Task", 2, 1, 2, 1, new() { [2] = 1 }, new() { ["A"] = counts }, new() { [id] = counts });
        ParameterView parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(StatisticsView.Report)] = new StatisticsReport([reviewer], [task], 1, 0),
            [nameof(StatisticsView.Panel)] = panel
        });
        string html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<StatisticsView>(parameters)).ToHtmlString());
        html.Should().Contain(marker).And.Contain("Reviewer").And.NotContain("Si_");
        if (panel == "Si_Titles")
        {
            html.Should().Contain("1/20");
        }
    }

    private sealed class EmptyLooks : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }
}

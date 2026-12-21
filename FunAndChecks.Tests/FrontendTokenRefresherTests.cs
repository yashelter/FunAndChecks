using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Frontend.Shared.Models;
using Frontend.Shared.Services;
using Microsoft.JSInterop;
using NSubstitute;
using Xunit;

namespace FunAndChecks.Tests;

/// <summary>FE-01: временный отказ refresh не должен выходить из аккаунта.</summary>
public class FrontendTokenRefresherTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TransientRefreshFailure_KeepsTokens(HttpStatusCode status)
    {
        var storage = new StorageJsRuntime();
        storage.Local["access_token"] = "old-access";
        storage.Local["refresh_token"] = "old-refresh";
        var sut = new TokenRefresher(Factory(status), new TokenStore(storage));

        (await sut.RefreshAsync()).Should().BeNull();

        storage.Local.Should().Contain("refresh_token", "old-refresh").And.Contain("access_token", "old-access");
    }

    [Fact]
    public async Task RejectedRefreshToken_ClearsTokens()
    {
        var storage = new StorageJsRuntime();
        storage.Local["access_token"] = "old-access";
        storage.Local["refresh_token"] = "old-refresh";
        var sut = new TokenRefresher(Factory(HttpStatusCode.Forbidden), new TokenStore(storage));

        (await sut.RefreshAsync()).Should().BeNull();

        storage.Local.Should().NotContainKey("refresh_token");
    }

    [Fact]
    public async Task AuthHeaderHandler_RetriesGetOnce_AfterRefreshingOnUnauthorized()
    {
        var storage = new StorageJsRuntime();
        storage.Local["access_token"] = "stale-access";
        storage.Local["refresh_token"] = "valid-refresh";
        var tokenStore = new TokenStore(storage);

        var refreshFactory = Substitute.For<IHttpClientFactory>();
        refreshFactory.CreateClient(Arg.Any<string>()).Returns(_ =>
            new HttpClient(new DelegateHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new AuthResponse("fresh-access", "fresh-refresh"))
                }))
            { BaseAddress = new Uri("https://localhost/") });

        var calls = 0;
        var seenAuth = new List<string?>();
        var inner = new DelegateHandler(req =>
        {
            calls++;
            seenAuth.Add(req.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(calls == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        });

        var handler = new AuthHeaderHandler(tokenStore, new TokenRefresher(refreshFactory, tokenStore))
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://localhost/") };

        var response = await client.GetAsync("api/me/queues");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        calls.Should().Be(2);
        seenAuth.Should().Equal("stale-access", "fresh-access");
    }

    [Fact]
    public async Task LateRefreshDoesNotReplaceNewLogin()
    {
        StorageJsRuntime storage = new();
        TokenStore store = new(storage);
        await store.SetTokensAsync("old", "first", true);
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new DelegateHandler(_ =>
        {
            storage.Local["refresh_token"] = "second";
            storage.Session.Clear();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AuthResponse("late", "obsolete"))
            };
        })) { BaseAddress = new Uri("https://localhost/") });

        TokenRefresher refresher = new(factory, store);
        (await refresher.RefreshAsync()).Should().BeNull();
        (await store.GetRefreshTokenAsync()).Should().Be("second");
    }

    [Fact]
    public async Task AuthHeaderHandler_PublicAchievementMedia_OmitsAuthorizationHeader()
    {
        var storage = new StorageJsRuntime();
        storage.Local["access_token"] = "signed-in-token";
        var tokenStore = new TokenStore(storage);
        var refreshFactory = Substitute.For<IHttpClientFactory>();
        string? seenAuthorization = "not-called";
        var handler = new AuthHeaderHandler(tokenStore, new TokenRefresher(refreshFactory, tokenStore))
        {
            InnerHandler = new DelegateHandler(req =>
            {
                seenAuthorization = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK);
            })
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://localhost/") };

        var response = await client.GetAsync($"api/achievements/media/{Guid.NewGuid()}?poster=False");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        seenAuthorization.Should().BeNull();
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static IHttpClientFactory Factory(HttpStatusCode status)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ =>
            new HttpClient(new StatusHandler(status)) { BaseAddress = new Uri("https://localhost/") });
        return factory;
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    /// <summary>localStorage/sessionStorage в памяти: TokenStore работает через JS-вызовы getItem/setItem/removeItem.</summary>
    private sealed class StorageJsRuntime : IJSRuntime
    {
        public Dictionary<string, string> Local { get; } = [];
        public Dictionary<string, string> Session { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Dictionary<string, string> store = identifier.StartsWith("sessionStorage", StringComparison.Ordinal) ? Session : Local;
            var key = args?.FirstOrDefault() as string ?? "";
            switch (identifier.Split('.').Last())
            {
                case "getItem":
                    return new((TValue)(object?)store.GetValueOrDefault(key)!);
                case "setItem":
                    store[key] = (string)args![1]!;
                    break;
                case "removeItem":
                    store.Remove(key);
                    break;
            }
            return default;
        }
    }
}

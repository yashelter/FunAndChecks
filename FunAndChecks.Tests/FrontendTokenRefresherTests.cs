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
    [Fact]
    public async Task TemporaryOutage_DistinguishesPendingSessionFromSignedOutUser()
    {
        StorageJsRuntime storage = new();
        TokenStore store = new(storage);
        const string VALID_TOKEN = "e30.eyJleHAiOjQxMDI0NDQ4MDB9.sig";
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        int calls = 0;
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new DelegateHandler(_ =>
            ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new AuthResponse(VALID_TOKEN, "new-refresh"))
                })) { BaseAddress = new Uri("https://localhost/") });
        JwtAuthenticationStateProvider provider = new(store, new TokenRefresher(factory, store));
        JwtAuthenticationStateProvider.IsRefreshPending((await provider.GetAuthenticationStateAsync()).User).Should().BeFalse();
        await store.SetTokensAsync("e30.eyJleHAiOjF9.sig", "refresh");

        System.Security.Claims.ClaimsPrincipal pending = (await provider.GetAuthenticationStateAsync()).User;
        pending.Identity!.IsAuthenticated.Should().BeFalse();
        JwtAuthenticationStateProvider.IsRefreshPending(pending).Should().BeTrue();
        (await provider.GetAuthenticationStateAsync()).User.Identity!.IsAuthenticated.Should().BeTrue();
        (await store.GetRefreshTokenAsync()).Should().Be("new-refresh");
    }

    [Fact]
    public async Task LegacyPair_LostResponse_RetriesOnceWithSameSecret()
    {
        StorageJsRuntime storage = new();
        storage.Local["access_token"] = "old";
        storage.Local["refresh_token"] = "original";
        TokenStore store = new(storage);
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        List<RefreshRequest> requests = [];
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new LostResponseHandler(requests))
            { BaseAddress = new Uri("https://localhost/") });
        TokenRefresher refresher = new(factory, store);
        (await refresher.RefreshAsync()).Should().Be("new");
        requests.Should().HaveCount(2);
        requests[0].RetrySecret.Should().HaveLength(64);
        requests[1].Should().Be(requests[0]);
        (await store.GetRefreshTokenAsync()).Should().Be("rotated");
    }

    private sealed class LostResponseHandler(List<RefreshRequest> requests) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add((await request.Content!.ReadFromJsonAsync<RefreshRequest>(cancellationToken))!);
            if (requests.Count == 1)
            {
                throw new HttpRequestException("Response lost");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AuthResponse("new", "rotated"))
            };
        }
    }

    [Fact]
    public async Task MissingLegacyAccess_UsesRemainingRefresh()
    {
        StorageJsRuntime storage = new();
        storage.Local["refresh_token"] = "original";
        TokenStore store = new(storage);
        JwtAuthenticationStateProvider provider = new(store, new TokenRefresher(Factory(HttpStatusCode.ServiceUnavailable), store));
        JwtAuthenticationStateProvider.IsRefreshPending((await provider.GetAuthenticationStateAsync()).User).Should().BeTrue();
        (await store.GetRefreshTokenAsync()).Should().Be("original");
    }

    [Fact]
    public async Task CorruptSession_DoesNotLoopOnRetry()
    {
        StorageJsRuntime storage = new();
        storage.Local["fc_session"] = "{";
        TokenStore store = new(storage);
        (await store.GetTokenAsync()).Should().BeNull();
        storage.Local.Should().NotContainKey("fc_session");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TransientRefreshFailure_KeepsTokens(HttpStatusCode status)
    {
        var storage = new StorageJsRuntime();
        storage.Local["access_token"] = "old-access";
        storage.Local["refresh_token"] = "old-refresh";
        TokenStore store = new(storage);
        TokenRefresher sut = new(Factory(status), store);

        (await sut.RefreshAsync()).Should().BeNull();

        (await store.GetRefreshTokenAsync()).Should().Be("old-refresh");
        (await store.GetTokenAsync()).Should().Be("old-access");
        storage.Local.Should().ContainKey("fc_session");
    }

    [Fact]
    public async Task RateLimitedRefresh_RespectsRetryAfterAcrossCalls()
    {
        StorageJsRuntime storage = new();
        TokenStore store = new(storage);
        await store.SetTokensAsync("old-access", "old-refresh");
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(1)) }
            })) { BaseAddress = new Uri("https://localhost/") });
        TokenRefresher refresher = new(factory, store);
        (await refresher.RefreshAsync()).Should().BeNull();
        (await refresher.RefreshAsync()).Should().BeNull();
        factory.Received(1).CreateClient(Arg.Any<string>());
        (await store.GetRefreshTokenAsync()).Should().Be("old-refresh");
    }

    [Fact]
    public async Task RejectedRefreshToken_ClearsTokens()
    {
        var storage = new StorageJsRuntime();
        storage.Local["access_token"] = "old-access";
        storage.Local["refresh_token"] = "old-refresh";
        TokenStore store = new(storage);
        TokenRefresher sut = new(Factory(HttpStatusCode.Forbidden), store);
        JwtAuthenticationStateProvider provider = new(store, sut);

        System.Security.Claims.ClaimsPrincipal user = (await provider.GetAuthenticationStateAsync()).User;
        user.Identity!.IsAuthenticated.Should().BeFalse();
        JwtAuthenticationStateProvider.IsRefreshPending(user).Should().BeFalse();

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

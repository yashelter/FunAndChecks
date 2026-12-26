using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using NSubstitute;
using Xunit;

namespace FunAndChecks.Tests;

/// <summary>
/// Регрессия LoginAsync: успешный вход обязан разбирать пару токенов из ответа
/// и сохранять её в TokenStore — иначе пользователь остаётся анонимом.
/// </summary>
public class FrontendAuthServiceTests
{
    [Fact]
    public async Task LoginAsync_Success_PersistsBothTokens()
    {
        var js = new RecordingJsRuntime();
        var sut = CreateSut(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"accessToken":"at-123","refreshToken":"rt-456"}""",
                Encoding.UTF8,
                "application/json"),
        }, js);

        var result = await sut.LoginAsync(new LoginRequest("a@b.c", "pwd"));

        result.Success.Should().BeTrue();
        object?[] args = js.Calls.Single(c => c.Identifier == "localStorage.setItem").Args;
        args[0].Should().Be("fc_session");
        using JsonDocument pair = JsonDocument.Parse((string)args[1]!);
        pair.RootElement.GetProperty("Access").GetString().Should().Be("at-123");
        pair.RootElement.GetProperty("Refresh").GetString().Should().Be("rt-456");
        pair.RootElement.GetProperty("Secret").GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task LoginAsync_SharedComputer_KeepsTokensOnlyForTheTab()
    {
        var js = new RecordingJsRuntime();
        var sut = CreateSut(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"accessToken":"at-1","refreshToken":"rt-1"}""", Encoding.UTF8, "application/json"),
        }, js);

        var result = await sut.LoginAsync(new LoginRequest("a@b.c", "pwd"), sharedComputer: true);

        result.Success.Should().BeTrue();
        object?[] args = js.Calls.Single(c => c.Identifier == "sessionStorage.setItem").Args;
        args[0].Should().Be("fc_session");
        using JsonDocument pair = JsonDocument.Parse((string)args[1]!);
        pair.RootElement.GetProperty("Access").GetString().Should().Be("at-1");
        pair.RootElement.GetProperty("Refresh").GetString().Should().Be("rt-1");
        pair.RootElement.GetProperty("Secret").GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task LoginAsync_EmptyTokensInResponse_FailsWithoutPersisting()
    {
        var js = new RecordingJsRuntime();
        var loc = Substitute.For<IStringLocalizer<AppStrings>>();
        loc["Auth_EmptyTokensError"].Returns(new LocalizedString("Auth_EmptyTokensError", "empty"));
        var sut = CreateSut(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"accessToken":null,"refreshToken":null}""", Encoding.UTF8, "application/json"),
        }, js, loc);

        var result = await sut.LoginAsync(new LoginRequest("a@b.c", "pwd"));

        result.Success.Should().BeFalse();
        result.Error.Should().Be("empty");
        js.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task LoginAsync_Failure_ReturnsErrorWithCode_WithoutPersisting()
    {
        var js = new RecordingJsRuntime();
        var loc = Substitute.For<IStringLocalizer<AppStrings>>();
        loc["Error_EmailNotConfirmed"].Returns(new LocalizedString("Error_EmailNotConfirmed", "подтвердите email"));
        var sut = CreateSut(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(
                """{"detail":"Email is not confirmed.","code":"auth.email_not_confirmed"}""",
                Encoding.UTF8,
                "application/problem+json"),
        }, js, loc);

        var result = await sut.LoginAsync(new LoginRequest("a@b.c", "pwd"));

        result.Success.Should().BeFalse();
        result.Code.Should().Be("auth.email_not_confirmed");
        result.Error.Should().Be("подтвердите email");
        js.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Logout_RequestsServerCookieRemovalWithoutRefreshTokenAndAlwaysClearsLocalTokens(HttpStatusCode status)
    {
        var js = new RecordingJsRuntime();
        var handler = new LogoutHandler(status);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var sut = new AuthService(http, new TokenStore(js), Substitute.For<IStringLocalizer<AppStrings>>());

        await sut.LogoutAsync();

        handler.Calls.Should().Be(1);
        handler.Path.Should().Be("/api/auth/logout");
        js.Calls.Where(call => call.Identifier == "localStorage.removeItem").Select(call => call.Args.Single())
            .Should().BeEquivalentTo(new object[] { "access_token", "refresh_token", "fc_session" });
    }

    [Theory]
    [InlineData("nameid")]
    [InlineData("sub")]
    public void ClientIdentity_ExposesServerUserIdAsNameIdentifier(string claimType)
    {
        var id = Guid.NewGuid().ToString();
        var identity = JwtAuthenticationStateProvider.CreateIdentity([
            new System.Security.Claims.Claim(claimType, id),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Student"),
        ]);

        identity.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value.Should().Be(id);
        new System.Security.Claims.ClaimsPrincipal(identity).IsInRole("Student").Should().BeTrue();
    }

    [Fact]
    public async Task LoginAsync_WithHasher_V1_SendsOnlyDerivedVerifier()
    {
        var js = new RecordingJsRuntime();
        var salt = Convert.ToBase64String(new byte[16]);
        var hasher = new ManagedTestHasher(salt);
        var handler = new SequenceHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/login-scheme")
                return JsonResponse($$"""{"version":1,"salt":"{{salt}}"}""");
            return JsonResponse("""{"accessToken":"at","refreshToken":"rt"}""");
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var sut = new AuthService(http, new TokenStore(js), Substitute.For<IStringLocalizer<AppStrings>>(), hasher: hasher);

        var result = await sut.LoginAsync(new LoginRequest("user@example.com", "PlaintextSecret123!"));

        result.Success.Should().BeTrue();
        handler.Requests.Should().HaveCount(2);
        handler.Requests[1].Path.Should().Be("/api/auth/login");
        handler.Requests[1].Body.Should().NotContain("PlaintextSecret123!");
        handler.Requests[1].Body.Should().Contain(ClientPasswordHasher.DeriveManaged("PlaintextSecret123!", salt));
    }

    [Fact]
    public async Task LoginAsync_WithHasher_V0_SendsMigratedVerifierAndSalt()
    {
        var js = new RecordingJsRuntime();
        var salt = Convert.ToBase64String(Enumerable.Range(1, 16).Select(i => (byte)i).ToArray());
        var hasher = new ManagedTestHasher(salt);
        var handler = new SequenceHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/login-scheme")
                return JsonResponse($$"""{"version":0,"salt":"{{salt}}"}""");
            return JsonResponse("""{"accessToken":"at","refreshToken":"rt"}""");
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var sut = new AuthService(http, new TokenStore(js), Substitute.For<IStringLocalizer<AppStrings>>(), hasher: hasher);

        var result = await sut.LoginAsync(new LoginRequest("legacy@example.com", "LegacySecret123!"));

        result.Success.Should().BeTrue();
        handler.Requests[1].Path.Should().Be("/api/auth/login");
        handler.Requests[1].Body.Should().Contain("LegacySecret123!");
        handler.Requests[1].Body.Should().Contain(ClientPasswordHasher.DeriveManaged("LegacySecret123!", salt));
        handler.Requests[1].Body.Should().Contain(salt);
    }

    [Fact]
    public async Task RegisterAndReset_WithHasher_NeverSendRawPassword()
    {
        var js = new RecordingJsRuntime();
        var salt = Convert.ToBase64String(Enumerable.Range(10, 16).Select(i => (byte)i).ToArray());
        var hasher = new ManagedTestHasher(salt);
        var handler = new SequenceHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };
        var sut = new AuthService(http, new TokenStore(js), Substitute.For<IStringLocalizer<AppStrings>>(), hasher: hasher);

        await sut.RegisterAsync(new RegisterStudentRequest("A", "B", "a@b.c", "RawPass123!", 1, true, true));
        await sut.ResetPasswordAsync(new ResetPasswordRequest("a@b.c", "123456", "NewRawPass123!"));

        handler.Requests.Should().HaveCount(2);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var regPayload = JsonSerializer.Deserialize<RegisterStudentRequest>(handler.Requests[0].Body, jsonOptions)!;
        regPayload.Password.Should().Be(ClientPasswordHasher.DeriveManaged("RawPass123!", salt));
        regPayload.ClientSalt.Should().Be(salt);

        var resetPayload = JsonSerializer.Deserialize<ResetPasswordRequest>(handler.Requests[1].Body, jsonOptions)!;
        resetPayload.NewPassword.Should().Be(ClientPasswordHasher.DeriveManaged("NewRawPass123!", salt));
        resetPayload.ClientSalt.Should().Be(salt);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class ManagedTestHasher(string fixedSalt) : IClientPasswordHasher
    {
        public string GenerateSalt() => fixedSalt;
        public Task<string> DeriveVerifierAsync(string rawPassword, string saltBase64, CancellationToken cancellationToken = default) =>
            Task.FromResult(ClientPasswordHasher.DeriveManaged(rawPassword, saltBase64));
    }

    private sealed class SequenceHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsolutePath, body));
            return respond(request);
        }
    }

    private static AuthService CreateSut(HttpResponseMessage response, RecordingJsRuntime js, IStringLocalizer<AppStrings>? loc = null)
    {
        var http = new HttpClient(new StubHandler(response)) { BaseAddress = new Uri("https://localhost") };
        return new AuthService(http, new TokenStore(js), loc ?? Substitute.For<IStringLocalizer<AppStrings>>());
    }

    /// <summary>Записывает вызовы JS-интеропа (identifier + аргументы) вместо матчинга generic-моков.</summary>
    private sealed class RecordingJsRuntime : IJSRuntime
    {
        public List<(string Identifier, object?[] Args)> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            return default;
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            return default;
        }
    }

    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response);
    }

    private sealed class LogoutHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Path { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}

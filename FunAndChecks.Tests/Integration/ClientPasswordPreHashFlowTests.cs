using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Frontend.Shared.Services;
using FunAndChecks.Application.Account;
using FunAndChecks.Application.Auth;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FunAndChecks.Tests.Integration;

public partial class ClientPasswordPreHashFlowTests(TestWebAppFactory factory) : IClassFixture<TestWebAppFactory>
{
    private static int _nextIp = 10;

    private HttpClient CreateClientWithUniqueIp()
    {
        var client = factory.CreateClient();
        var octet = Interlocked.Increment(ref _nextIp);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.10.0.{octet}");
        return client;
    }

    [Fact]
    public async Task DeriveVerifier_WorksAndIsDocumentedInOpenApi()
    {
        using var client = CreateClientWithUniqueIp();

        var first = await client.PostAsJsonAsync("api/auth/derive-verifier", new DerivePasswordVerifierRequest("MySecretPass123!"));
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto1 = await first.Content.ReadFromJsonAsync<DerivePasswordVerifierResponse>();
        dto1.Should().NotBeNull();
        dto1!.Algorithm.Should().Be(PasswordPreHash.AlgorithmName);
        dto1.DomainPrefix.Should().Be(PasswordPreHash.DomainPrefix);
        dto1.Iterations.Should().Be(PasswordPreHash.Iterations);
        dto1.KeyBytes.Should().Be(PasswordPreHash.KeyBytes);
        PasswordPreHash.IsValidSalt(dto1.Salt).Should().BeTrue();
        PasswordPreHash.IsValidVerifier(dto1.Verifier).Should().BeTrue();
        dto1.Verifier.Should().Be(ClientPasswordHasher.DeriveManaged("MySecretPass123!", dto1.Salt));

        var second = await client.PostAsJsonAsync("api/auth/derive-verifier", new DerivePasswordVerifierRequest("MySecretPass123!", dto1.Salt));
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto2 = await second.Content.ReadFromJsonAsync<DerivePasswordVerifierResponse>();
        dto2!.Verifier.Should().Be(dto1.Verifier);

        var invalidSalt = await client.PostAsJsonAsync("api/auth/derive-verifier", new DerivePasswordVerifierRequest("MySecretPass123!", "not-base64"));
        invalidSalt.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var openapi = await client.GetStringAsync("openapi/v1.json");
        openapi.Should().Contain("/api/auth/derive-verifier");
        openapi.Should().Contain("/api/auth/login-scheme");
        openapi.Should().Contain("FunAndChecks:v1:");
    }

    [Fact]
    public async Task RegisterAndLogin_V1Flow_RejectsRawPasswordAndSurvivesEmailChange()
    {
        var groupId = await EnsureGroupAsync();
        using var client = CreateClientWithUniqueIp();
        var email = $"v1-{Guid.NewGuid():N}@example.com";
        const string rawPassword = "SharedSitePassword!99";

        var derived = await (await client.PostAsJsonAsync("api/auth/derive-verifier",
            new DerivePasswordVerifierRequest(rawPassword))).Content.ReadFromJsonAsync<DerivePasswordVerifierResponse>();

        var register = await client.PostAsJsonAsync("api/auth/register", new RegisterStudentRequest(
            "Alice", "Prehash", email, derived!.Verifier, groupId, true, true, derived.Salt));
        register.StatusCode.Should().Be(HttpStatusCode.Created);

        var confirmCode = LastCodeFor(email);
        var confirm = await client.PostAsJsonAsync("api/auth/confirm-email", new ConfirmEmailRequest(email, confirmCode));
        confirm.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var scheme = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(email)))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();
        scheme!.Version.Should().Be(1);
        scheme.Salt.Should().Be(derived.Salt);

        // Сырой пароль на сервер для v1 не подходит.
        var rawLogin = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(email, rawPassword));
        rawLogin.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var v1Login = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(email, derived.Verifier));
        v1Login.StatusCode.Should().Be(HttpStatusCode.OK);
        var tokens = await v1Login.Content.ReadFromJsonAsync<AuthResponse>();

        // Смена почты сохраняет ту же ClientSalt и продолжает принимать v1-verifier.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens!.AccessToken);
        var meScheme = await client.GetFromJsonAsync<LoginSchemeResponse>("api/me/account/password-scheme");
        meScheme!.Version.Should().Be(1);
        meScheme.Salt.Should().Be(derived.Salt);

        var newEmail = $"v1-new-{Guid.NewGuid():N}@example.com";
        var changeReq = await client.PostAsJsonAsync("api/me/account/email/change",
            new RequestEmailChangeRequest(newEmail, derived.Verifier));
        changeReq.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var emailChangeCode = LastCodeFor(newEmail);
        var changeConfirm = await client.PostAsJsonAsync("api/me/account/email/confirm",
            new ConfirmEmailChangeRequest(newEmail, emailChangeCode));
        changeConfirm.StatusCode.Should().Be(HttpStatusCode.NoContent);

        client.DefaultRequestHeaders.Authorization = null;
        var schemeAfter = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(newEmail)))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();
        schemeAfter!.Version.Should().Be(1);
        schemeAfter.Salt.Should().Be(derived.Salt);

        var loginAfter = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(newEmail, derived.Verifier));
        loginAfter.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LegacyV0User_LazyMigratesOnlyOnValidPassword()
    {
        var email = $"legacy-{Guid.NewGuid():N}@example.com";
        const string rawPassword = "LegacyPassword123!";
        await SeedLegacyUserAsync(email, rawPassword);

        using var client = CreateClientWithUniqueIp();
        var scheme = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(email)))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();
        scheme!.Version.Should().Be(0);
        PasswordPreHash.IsValidSalt(scheme.Salt).Should().BeTrue();

        var migratedVerifier = PasswordPreHash.DeriveVerifier(rawPassword, scheme.Salt);

        // Неверный пароль не должен переводить аккаунт на v1.
        var badLogin = await client.PostAsJsonAsync("api/auth/login",
            new LoginRequest(email, "WrongPassword!", migratedVerifier, scheme.Salt));
        badLogin.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var stillV0 = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(email)))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();
        stillV0!.Version.Should().Be(0);

        // Верный вход один раз мигрирует аккаунт на v1.
        var goodLogin = await client.PostAsJsonAsync("api/auth/login",
            new LoginRequest(email, rawPassword, migratedVerifier, scheme.Salt));
        goodLogin.StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(email)))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();
        after!.Version.Should().Be(1);
        after.Salt.Should().Be(scheme.Salt);

        // После миграции исходный пароль больше не принимается.
        var rawAgain = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(email, rawPassword));
        rawAgain.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var v1Login = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(email, migratedVerifier));
        v1Login.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LoginScheme_UnknownEmail_ReturnsDeterministicV1Salt()
    {
        using var client = CreateClientWithUniqueIp();
        var missing = $"unknown-{Guid.NewGuid():N}@example.com";

        var first = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(missing)))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();
        var second = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(missing.ToUpperInvariant())))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();

        first!.Version.Should().Be(1);
        PasswordPreHash.IsValidSalt(first.Salt).Should().BeTrue();
        second!.Should().Be(first);
    }

    [Fact]
    public async Task ResetPassword_WithClientSalt_UpgradesLegacyAccountToV1()
    {
        var email = $"reset-v0-{Guid.NewGuid():N}@example.com";
        await SeedLegacyUserAsync(email, "OldPass123!");

        using var client = CreateClientWithUniqueIp();
        var forgot = await client.PostAsJsonAsync("api/auth/forgot-password", new ForgotPasswordRequest(email));
        forgot.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var code = LastCodeFor(email);

        var newSalt = PasswordPreHash.GenerateSalt();
        var newVerifier = PasswordPreHash.DeriveVerifier("BrandNewPass123!", newSalt);
        var reset = await client.PostAsJsonAsync("api/auth/reset-password",
            new ResetPasswordRequest(email, code, newVerifier, newSalt));
        reset.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var scheme = await (await client.PostAsJsonAsync("api/auth/login-scheme", new LoginSchemeRequest(email)))
            .Content.ReadFromJsonAsync<LoginSchemeResponse>();
        scheme!.Version.Should().Be(1);
        scheme.Salt.Should().Be(newSalt);

        var login = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(email, newVerifier));
        login.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<int> EnsureGroupAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var group = new FunAndChecks.Domain.Entities.Group { Name = "PreHash-" + Guid.NewGuid().ToString("N")[..6] };
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        return group.Id;
    }

    private async Task SeedLegacyUserAsync(string email, string password)
    {
        using var scope = factory.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<IIdentityService>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var groupId = await EnsureGroupAsync();
        var id = Guid.NewGuid();
        await identity.CreateAccountAsync(id, email, password, [FunAndChecks.Domain.Constants.Roles.Student], true);
        db.Students.Add(new Student
        {
            Id = id,
            FirstName = "Legacy",
            LastName = "User",
            GroupId = groupId,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private string LastCodeFor(string email)
    {
        var sent = factory.Email.Sent.Last(m => string.Equals(m.To, email, StringComparison.OrdinalIgnoreCase));
        var match = GuidCode().Match(sent.Body);
        match.Success.Should().BeTrue($"expected GUID code in email body: {sent.Body}");
        return match.Value;
    }

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidCode();
}

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FunAndChecks.Tests.Integration;

[Collection("Integration")]
public class AuthFlowTests
{
    private readonly TestWebAppFactory _factory;
    private readonly HttpClient _client;

    public AuthFlowTests(TestWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task FullFlow_Register_ConfirmEmail_Login()
    {
        // Группа нужна для регистрации — создаём напрямую в БД через сервисы хоста.
        int groupId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.ApplicationDbContext>();
            var group = new Domain.Entities.Group { Name = "M8O-201" };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            groupId = group.Id;
        }

        var email = "newstudent@example.com";
        var register = await _client.PostAsJsonAsync("/api/auth/register", new
        {
            firstName = "New",
            lastName = "Student",
            email,
            password = "secret1",
            groupId,
            acceptedPrivacyPolicy = true,
            acceptedTerms = true,
            gitHubUrl = (string?)null,
            color = "#abcdef",
        });
        register.StatusCode.Should().Be(HttpStatusCode.Created);

        // До подтверждения вход запрещён.
        var earlyLogin = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = "secret1" });
        earlyLogin.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Достаём код из перехваченного письма и подтверждаем.
        var code = _factory.Email.LastCodeFor(email);
        code.Should().NotBeNull();

        var confirm = await _client.PostAsJsonAsync("/api/auth/confirm-email", new { email, code });
        confirm.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // После подтверждения вход выдаёт пару токенов.
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = "secret1" });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await login.Content.ReadFromJsonAsync<AuthResponsePayload>();
        payload!.AccessToken.Should().NotBeNullOrEmpty();
        payload.RefreshToken.Should().NotBeNullOrEmpty();

        HttpResponseMessage secondLogin = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = "secret1" });
        AuthResponsePayload? otherDevice = await secondLogin.Content.ReadFromJsonAsync<AuthResponsePayload>();

        // Refresh обменивает refresh на новую пару (с ротацией).
        string retrySecret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        using HttpResponseMessage refresh = await _client.PostAsJsonAsync("/api/auth/refresh", new { payload.RefreshToken, retrySecret });
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshed = await refresh.Content.ReadFromJsonAsync<AuthResponsePayload>();
        refreshed!.AccessToken.Should().NotBeNullOrEmpty();
        refreshed.RefreshToken.Should().NotBe(payload.RefreshToken);

        using HttpResponseMessage recovered = await _client.PostAsJsonAsync("/api/auth/refresh", new { payload.RefreshToken, retrySecret });
        recovered.StatusCode.Should().Be(HttpStatusCode.OK);
        (await recovered.Content.ReadFromJsonAsync<AuthResponsePayload>())!.RefreshToken.Should().Be(refreshed.RefreshToken);
        using HttpResponseMessage reuse = await _client.PostAsJsonAsync("/api/auth/refresh", new { payload.RefreshToken, retrySecret });
        reuse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        HttpResponseMessage compromised = await _client.PostAsJsonAsync("/api/auth/refresh", new { refreshed.RefreshToken });
        compromised.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        HttpResponseMessage independent = await _client.PostAsJsonAsync("/api/auth/refresh", new { otherDevice!.RefreshToken });
        independent.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Register_RecipientRejectedBySmtp_Returns400_AndLeavesNoAccount()
    {
        int groupId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.ApplicationDbContext>();
            var group = new Domain.Entities.Group { Name = "M8O-nullmx" };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            groupId = group.Id;
        }

        var email = "typo@nullmx.example";
        _factory.Email.RejectedRecipients[email] = true;

        var register = await _client.PostAsJsonAsync("/api/auth/register", new
        {
            firstName = "Typo",
            lastName = "Student",
            email,
            password = "secret1",
            groupId,
            acceptedPrivacyPolicy = true,
            acceptedTerms = true,
            gitHubUrl = (string?)null,
            color = "#abcdef",
        });

        register.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await register.Content.ReadAsStringAsync()).Should().Contain("email.recipient_rejected");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Infrastructure.Persistence.ApplicationDbContext>();
            (await db.Users.AnyAsync(u => u.Email == email)).Should().BeFalse();
            (await db.Students.AnyAsync(s => s.GroupId == groupId)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Login_WrongPassword_IsForbidden()
    {
        var login = await _client.PostAsJsonAsync("/api/auth/login", new { email = "ghost@example.com", password = "nope" });
        login.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private record AuthResponsePayload(string AccessToken, string RefreshToken);
}

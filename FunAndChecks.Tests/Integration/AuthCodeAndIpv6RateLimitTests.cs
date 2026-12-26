using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using FunAndChecks.Application.Auth;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Domain.Constants;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FunAndChecks.Tests.Integration;

/// <summary>
/// Интеграционные проверки защиты от перебора кодов (GUID + 3 попытки + троттлинг повторной отправки)
/// и ограничения частоты запросов по IPv6-подсетям (/64 и /48).
/// </summary>
[Collection("Integration")]
public class AuthCodeAndIpv6RateLimitTests : IDisposable
{
    private readonly TestWebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ResetPassword_InvalidatesGuidCodeAfterThreeFailedAttempts_AndEnforcesEmailTimeout()
    {
        var email = $"reset-limit-{Guid.NewGuid():N}@example.com";
        await SeedUserAsync(email, confirmed: true);

        using var client = CreateClient("10.20.1.1");
        (await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest(email)))
            .StatusCode.Should().Be(HttpStatusCode.Accepted);

        var realCode = _factory.Email.LastCodeFor(email);
        realCode.Should().NotBeNull();
        Guid.TryParseExact(realCode, "D", out _).Should().BeTrue();

        // 3 неверных ввода — на 3-й ошибке код аннулируется.
        for (var i = 0; i < 3; i++)
        {
            var wrong = await client.PostAsJsonAsync("/api/auth/reset-password",
                new ResetPasswordRequest(email, Guid.NewGuid().ToString("D"), "NewSecret123!"));
            wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // 4-я попытка даже с настоящим кодом отклоняется.
        var afterBurn = await client.PostAsJsonAsync("/api/auth/reset-password",
            new ResetPasswordRequest(email, realCode!, "NewSecret123!"));
        afterBurn.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await afterBurn.Content.ReadAsStringAsync()).Should().Contain("auth.invalid_reset_code");

        // Повторный запрос нового кода сразу же ограничен таймаутом EmailThrottle (429).
        var resend = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest(email));
        resend.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await resend.Content.ReadAsStringAsync()).Should().Contain("email.rate_limited");
        resend.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task ConfirmEmail_InvalidatesGuidCodeAfterThreeFailedAttempts_AndEnforcesEmailTimeout()
    {
        var email = $"confirm-limit-{Guid.NewGuid():N}@example.com";
        var groupId = await SeedGroupAsync();

        using var client = CreateClient("10.20.1.2");
        var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            firstName = "Brute",
            lastName = "Guard",
            email,
            password = "secret1",
            groupId,
            acceptedPrivacyPolicy = true,
            acceptedTerms = true,
        });
        register.StatusCode.Should().Be(HttpStatusCode.Created);

        var realCode = _factory.Email.LastCodeFor(email);
        realCode.Should().NotBeNull();
        Guid.TryParseExact(realCode, "D", out _).Should().BeTrue();

        for (var i = 0; i < 3; i++)
        {
            var wrong = await client.PostAsJsonAsync("/api/auth/confirm-email",
                new ConfirmEmailRequest(email, Guid.NewGuid().ToString("D")));
            wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var afterBurn = await client.PostAsJsonAsync("/api/auth/confirm-email",
            new ConfirmEmailRequest(email, realCode!));
        afterBurn.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await afterBurn.Content.ReadAsStringAsync()).Should().Contain("auth.invalid_confirmation_code");

        var resend = await client.PostAsJsonAsync("/api/auth/resend-confirmation", new ResendConfirmationRequest(email));
        resend.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await resend.Content.ReadAsStringAsync()).Should().Contain("email.rate_limited");
    }

    [Fact]
    public async Task RefreshTraffic_DoesNotConsumeLoginBudget()
    {
        using HttpClient client = CreateClient("10.55.1.1");
        const int CLASS_SIZE = 25;
        for (int i = 0; i < CLASS_SIZE; i++)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync("/api/auth/refresh", new RefreshRequest("invalid"));
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        using HttpResponseMessage login = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong"));
        login.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task AuthRateLimit_GroupsRequestsByIpv6Slash64Subnet()
    {
        // Разные IPv6-адреса внутри одной /64 подсети делят один бакет (20 req/min).
        for (var i = 1; i <= 20; i++)
        {
            using var client = CreateClient($"2001:db8:cafe:1::{i:x}");
            var resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong"));
            resp.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        using var blockedClient = CreateClient("2001:db8:cafe:1:dead:beef::42");
        var blocked = await blockedClient.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong"));
        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await blocked.Content.ReadAsStringAsync()).Should().Contain("rate_limit.exceeded");

        // Другая подсеть (/48 и /64) не затронута.
        using var otherSubnet = CreateClient("2001:db8:beef:1::1");
        var allowed = await otherSubnet.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong"));
        allowed.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task AuthRateLimit_CapsIpv6RotationAcrossSlash64SubnetsWithinSameSlash48()
    {
        // Даже если атакующий перебирает разные /64 внутри одного /48, на 101-м запросе срабатывает потолок /48.
        for (var subnet = 1; subnet <= 100; subnet++)
        {
            using var client = CreateClient($"2001:db8:aaaa:{subnet:x}::1");
            var resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong"));
            resp.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        using var blockedClient = CreateClient("2001:db8:aaaa:65::1");
        var blocked = await blockedClient.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong"));
        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task AuthRateLimit_Ipv4MappedIpv6_UsesIpv4Bucket_NotCollapsedWithOtherIpv4()
    {
        for (var i = 0; i < 20; i++)
        {
            using var mappedClient = CreateClient("::ffff:10.30.1.1");
            var resp = await mappedClient.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong"));
            resp.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        // Обычный IPv4 10.30.1.1 разделяет бакет с ::ffff:10.30.1.1.
        using var ipv4Same = CreateClient("10.30.1.1");
        (await ipv4Same.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong")))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // Но другой IPv4-mapped адрес ::ffff:10.30.1.2 не должен попасть в тот же бакет.
        using var mappedOther = CreateClient("::ffff:10.30.1.2");
        (await mappedOther.PostAsJsonAsync("/api/auth/login", new LoginRequest("nobody@example.com", "wrong")))
            .StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    private HttpClient CreateClient(string forwardedIp)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedIp);
        return client;
    }

    private async Task<int> SeedGroupAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var group = new Group { Name = "Sec-" + Guid.NewGuid().ToString("N")[..6] };
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        return group.Id;
    }

    private async Task SeedUserAsync(string email, bool confirmed)
    {
        var groupId = await SeedGroupAsync();
        using var scope = _factory.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<IIdentityService>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = Guid.NewGuid();
        await identity.CreateAccountAsync(id, email, "OldPassword123!", [Roles.Student], confirmed);
        db.Students.Add(new Student
        {
            Id = id,
            FirstName = "Sec",
            LastName = "User",
            GroupId = groupId,
            IsActive = confirmed,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }
}

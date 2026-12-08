using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Frontend.Shared.Services;
using Xunit;

namespace FunAndChecks.Tests;

public class FrontendJwtPayloadParserTests
{
    [Fact]
    public void Parse_ValidJwt_ExtractsTypedClaimsAndValidTo()
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        var userId = Guid.NewGuid().ToString();
        var token = BuildJwt(new
        {
            nameid = userId,
            email = "ivanov@example.com",
            exp,
            iat = 1700000000,
            score = 42.5,
            is_verified = true,
            is_locked = false,
            display_name = "Иван Петров",
        });

        var payload = JwtPayloadParser.Parse(token);

        payload.ValidTo.Should().Be(DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime);
        payload.ValidTo.Kind.Should().Be(DateTimeKind.Utc);
        payload.Claims.Should().Contain(c => c.Type == "nameid" && c.Value == userId);
        payload.Claims.Should().Contain(c => c.Type == "email" && c.Value == "ivanov@example.com");
        payload.Claims.Should().Contain(c => c.Type == "iat" && c.Value == "1700000000");
        payload.Claims.Should().Contain(c => c.Type == "score" && c.Value == "42.5");
        payload.Claims.Should().Contain(c => c.Type == "is_verified" && c.Value == "true");
        payload.Claims.Should().Contain(c => c.Type == "is_locked" && c.Value == "false");
        payload.Claims.Should().Contain(c => c.Type == "display_name" && c.Value == "Иван Петров");

        var principal = new ClaimsPrincipal(JwtAuthenticationStateProvider.CreateIdentity(payload.Claims));
        principal.FindFirst(ClaimTypes.NameIdentifier)!.Value.Should().Be(userId);
    }

    [Fact]
    public void Parse_ExpiredJwt_ReturnsPastValidTo()
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        var token = BuildJwt(new { nameid = "u-1", exp });

        var payload = JwtPayloadParser.Parse(token);

        payload.ValidTo.Should().BeBefore(DateTime.UtcNow);
        payload.ValidTo.Should().Be(DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime);
    }

    [Fact]
    public void Parse_ArrayClaims_ExtractsMultipleRoles()
    {
        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["nameid"] = "admin-1",
            [ClaimTypes.Role] = new[] { "Admin", "SuperAdmin" },
            ["groups"] = new[] { 101, 102 },
            ["exp"] = exp,
        });
        var token = BuildRawJwt(payloadJson);

        var payload = JwtPayloadParser.Parse(token);

        var roleClaims = payload.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value).ToList();
        roleClaims.Should().BeEquivalentTo(["Admin", "SuperAdmin"]);
        payload.Claims.Where(c => c.Type == "groups").Select(c => c.Value).Should().BeEquivalentTo(["101", "102"]);

        var principal = new ClaimsPrincipal(JwtAuthenticationStateProvider.CreateIdentity(payload.Claims));
        principal.IsInRole("Admin").Should().BeTrue();
        principal.IsInRole("SuperAdmin").Should().BeTrue();
    }

    [Fact]
    public void Parse_MissingExp_ReturnsMinValueValidTo()
    {
        var token = BuildJwt(new { sub = "user-42", email = "u@example.com" });

        var payload = JwtPayloadParser.Parse(token);

        payload.ValidTo.Should().Be(DateTime.MinValue);
        payload.Claims.Should().Contain(c => c.Type == "sub" && c.Value == "user-42");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-jwt")]
    [InlineData("header.payload")]
    [InlineData("a.b.c.d")]
    [InlineData(".eyJzdWIiOiIxIn0.sig")]
    [InlineData("eyJhbGciOiJub25lIn0..sig")]
    [InlineData("eyJhbGciOiJub25lIn0.!!!.sig")]
    [InlineData("eyJhbGciOiJub25lIn0.abc+def.sig")]
    public void TryParse_MalformedTokens_ReturnsFalse(string? token)
    {
        JwtPayloadParser.TryParse(token, out var payload).Should().BeFalse();
        payload.Should().BeNull();
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"just a string\"")]
    public void Parse_NonObjectPayload_ThrowsAndTryParseReturnsFalse(string rawPayload)
    {
        var token = BuildRawJwt(rawPayload);

        var act = () => JwtPayloadParser.Parse(token);
        act.Should().Throw<Exception>();

        JwtPayloadParser.TryParse(token, out var payload).Should().BeFalse();
        payload.Should().BeNull();
    }

    private static string BuildJwt(object payload) => BuildRawJwt(JsonSerializer.Serialize(payload));

    private static string BuildRawJwt(string payloadJson)
    {
        var header = Base64UrlEncode("""{"alg":"HS512","typ":"JWT"}""");
        var payload = Base64UrlEncode(payloadJson);
        return $"{header}.{payload}.signature";
    }

    private static string Base64UrlEncode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}

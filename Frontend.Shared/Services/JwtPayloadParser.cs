using System.Security.Claims;
using System.Text.Json;

namespace Frontend.Shared.Services;

/// <summary>Разобранный payload JWT-токена без зависимости от System.IdentityModel.Tokens.Jwt.</summary>
public sealed record JwtPayload(IReadOnlyList<Claim> Claims, DateTime ValidTo);

/// <summary>
/// Лёгкий разборщик payload JWT (только декодирование Base64Url + JSON; подпись проверяет сервер).
/// </summary>
public static class JwtPayloadParser
{
    public static JwtPayload Parse(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new FormatException("JWT token is empty.");

        var parts = token.Split('.');
        if (parts.Length != 3 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1]))
            throw new FormatException("JWT token must consist of three dot-separated segments.");

        var payloadBytes = DecodeBase64Url(parts[1]);
        using var doc = JsonDocument.Parse(payloadBytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("JWT payload must be a JSON object.");

        var claims = new List<Claim>();
        var validTo = DateTime.MinValue;

        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (property.Name == "exp")
                validTo = ParseUnixTimestamp(property.Value);

            AddClaims(claims, property.Name, property.Value);
        }

        return new JwtPayload(claims, validTo);
    }

    public static bool TryParse(string? token, out JwtPayload? payload)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            payload = null;
            return false;
        }

        try
        {
            payload = Parse(token);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            payload = null;
            return false;
        }
    }

    private static byte[] DecodeBase64Url(string segment)
    {
        if (segment.AsSpan().ContainsAny('+', '/'))
            throw new FormatException("Invalid Base64Url character.");

        var unpadded = segment.TrimEnd('=');
        var padded = unpadded.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 0:
                break;
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            default:
                throw new FormatException("Invalid Base64Url segment length.");
        }

        return Convert.FromBase64String(padded);
    }

    private static DateTime ParseUnixTimestamp(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number)
            return DateTime.MinValue;

        if (value.TryGetInt64(out var seconds))
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTime.MinValue;
            }
        }

        if (value.TryGetDouble(out var fractionalSeconds) && double.IsFinite(fractionalSeconds))
        {
            try
            {
                return DateTime.UnixEpoch.AddSeconds(fractionalSeconds);
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTime.MinValue;
            }
        }

        return DateTime.MinValue;
    }

    private static void AddClaims(List<Claim> claims, string type, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                AddSingleClaim(claims, type, item);
            return;
        }

        AddSingleClaim(claims, type, value);
    }

    private static void AddSingleClaim(List<Claim> claims, string type, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                claims.Add(new Claim(type, value.GetString()!, ClaimValueTypes.String));
                break;
            case JsonValueKind.Number:
                var numberType = value.TryGetInt64(out _) ? ClaimValueTypes.Integer64 : ClaimValueTypes.Double;
                claims.Add(new Claim(type, value.GetRawText(), numberType));
                break;
            case JsonValueKind.True:
                claims.Add(new Claim(type, "true", ClaimValueTypes.Boolean));
                break;
            case JsonValueKind.False:
                claims.Add(new Claim(type, "false", ClaimValueTypes.Boolean));
                break;
            case JsonValueKind.Object:
            case JsonValueKind.Array:
                claims.Add(new Claim(type, value.GetRawText(), ClaimValueTypes.String));
                break;
        }
    }
}

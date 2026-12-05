using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.RateLimiting;

namespace FunAndChecks.Common;

/// <summary>
/// Нормализация IP-адреса клиента для rate-limiting.
/// IPv4-mapped IPv6 адреса сводятся к IPv4, а чистые IPv6 группируются по префиксу подсети
/// (по умолчанию /64), чтобы перебор адресов внутри одной подсети не обходил лимит запросов.
/// </summary>
public static class ClientIpAddress
{
    public const int DefaultIpv6PrefixLength = 64;
    public const int WideIpv6PrefixLength = 48;

    public static string NormalizeForRateLimit(IPAddress? address, int ipv6PrefixLength = DefaultIpv6PrefixLength)
    {
        if (address is null)
            return "unknown";

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
            return address.ToString();

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return FormatIpv6Prefix(address, ipv6PrefixLength);

        return address.ToString();
    }

    public static bool TryGetIpv6PrefixKey(IPAddress? address, int prefixLength, out string key)
    {
        if (address is null || address.IsIPv4MappedToIPv6 || address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            key = string.Empty;
            return false;
        }

        key = FormatIpv6Prefix(address, prefixLength);
        return true;
    }

    private static string FormatIpv6Prefix(IPAddress address, int prefixLength)
    {
        if (prefixLength is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(prefixLength), "IPv6 prefix length must be between 1 and 128.");

        var bytes = address.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;

        if (remainingBits > 0 && fullBytes < bytes.Length)
        {
            bytes[fullBytes] &= (byte)(0xFF << (8 - remainingBits));
            fullBytes++;
        }

        for (var i = fullBytes; i < bytes.Length; i++)
            bytes[i] = 0;

        return $"{new IPAddress(bytes)}/{prefixLength}";
    }

    /// <summary>
    /// Проверяет, активна ли политика <see cref="RateLimitPolicies.Auth"/> на конечной точке с учётом
    /// локального <see cref="DisableRateLimitingAttribute"/>.
    /// </summary>
    public static bool IsAuthRateLimitedEndpoint(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint is null)
            return false;

        string? activePolicy = null;
        foreach (var item in endpoint.Metadata)
        {
            if (item is EnableRateLimitingAttribute enable)
                activePolicy = enable.PolicyName;
            else if (item is DisableRateLimitingAttribute)
                activePolicy = null;
        }

        return string.Equals(activePolicy, RateLimitPolicies.Auth, StringComparison.Ordinal);
    }
}

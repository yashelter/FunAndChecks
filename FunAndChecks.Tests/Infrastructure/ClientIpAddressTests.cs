using System.Net;
using FluentAssertions;
using FunAndChecks.Common;
using Xunit;

namespace FunAndChecks.Tests;

public class ClientIpAddressTests
{
    [Fact]
    public void NormalizeForRateLimit_Null_ReturnsUnknown()
    {
        ClientIpAddress.NormalizeForRateLimit(null).Should().Be("unknown");
    }

    [Fact]
    public void NormalizeForRateLimit_Ipv4AndIpv4MappedIpv6_ShareSameIpv4Key()
    {
        var ipv4 = IPAddress.Parse("203.0.113.42");
        var mapped = ipv4.MapToIPv6();

        ClientIpAddress.NormalizeForRateLimit(ipv4).Should().Be("203.0.113.42");
        ClientIpAddress.NormalizeForRateLimit(mapped).Should().Be("203.0.113.42");
        ClientIpAddress.TryGetIpv6PrefixKey(mapped, 48, out _).Should().BeFalse();
    }

    [Fact]
    public void NormalizeForRateLimit_Ipv6InSameSlash64_ProduceIdenticalKey()
    {
        var a = IPAddress.Parse("2001:db8:abcd:0012::1");
        var b = IPAddress.Parse("2001:db8:abcd:0012:ffff:1234:5678:9abc");
        var c = IPAddress.Parse("2001:db8:abcd:0013::1");

        var keyA = ClientIpAddress.NormalizeForRateLimit(a);
        var keyB = ClientIpAddress.NormalizeForRateLimit(b);
        var keyC = ClientIpAddress.NormalizeForRateLimit(c);

        keyA.Should().Be("2001:db8:abcd:12::/64");
        keyB.Should().Be(keyA);
        keyC.Should().Be("2001:db8:abcd:13::/64");
        keyC.Should().NotBe(keyA);
    }

    [Fact]
    public void TryGetIpv6PrefixKey_MasksSlash48AndNonByteAlignedPrefixes()
    {
        var a = IPAddress.Parse("2001:db8:abcd:1111::1");
        var b = IPAddress.Parse("2001:db8:abcd:2222::99");

        ClientIpAddress.TryGetIpv6PrefixKey(a, 48, out var keyA).Should().BeTrue();
        ClientIpAddress.TryGetIpv6PrefixKey(b, 48, out var keyB).Should().BeTrue();
        keyA.Should().Be("2001:db8:abcd::/48");
        keyB.Should().Be(keyA);

        var nonAligned = IPAddress.Parse("2001:db8:abcd:ff::1");
        ClientIpAddress.TryGetIpv6PrefixKey(nonAligned, 52, out var key52).Should().BeTrue();
        key52.Should().Be("2001:db8:abcd::/52");
    }
}

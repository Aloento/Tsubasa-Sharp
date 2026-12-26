using System.Net;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class Ipv6AddressTests
{
    [Fact]
    public void Parse_CanonicalizesTextAndExposesBothHalves()
    {
        Ipv6Address address = Ipv6Address.Parse("2001:0db8:0000:0000:0000:0000:0000:0001");
        Assert.Equal("2001:db8::1", address.ToString());
        Assert.Equal(0x20010DB800000000ul, address.High);
        Assert.Equal(1ul, address.Low);
        Assert.Equal(address, Ipv6Address.Parse("2001:db8::1"));
        Assert.Equal(address.GetHashCode(), Ipv6Address.Parse("2001:DB8::1").GetHashCode());
        Assert.True(address == Ipv6Address.Parse("2001:db8::1"));
        Assert.True(address != Ipv6Address.Parse("2001:db8::2"));

        Ipv6Address loopback = Ipv6Address.Parse("::1");
        Assert.Equal(IPAddress.IPv6Loopback, loopback.ToIPAddress());
        Assert.Equal(0ul, loopback.High);
        Assert.Equal(1ul, loopback.Low);
        Assert.Equal(Ipv6Address.FromIPAddress(IPAddress.IPv6Loopback), loopback);
        Assert.Equal(IPAddress.IPv6Any, Ipv6Address.Parse("::").ToIPAddress());
    }

    [Fact]
    public void Parse_RejectsIpv4ScopedAndMalformedInputs()
    {
        foreach (string text in new[] { "", "127.0.0.1", "::ffff:192.0.2.1:80", "gggg::1", "2001:db8::1%", "fe80::1%12", "fe80::1%lo" })
            Assert.False(Ipv6Address.TryParse(text, out _), text);
        Assert.Throws<FormatException>(() => Ipv6Address.Parse("not-an-address"));
        Assert.Throws<ArgumentNullException>(() => Ipv6Address.Parse(null!));

        Span<byte> bytes = stackalloc byte[16];
        new IPAddress(bytes, 3).TryWriteBytes(bytes, out _);
        IPAddress scoped = new IPAddress(bytes, 3);
        Assert.Throws<ArgumentException>(() => Ipv6Address.FromIPAddress(scoped));
        Assert.Throws<ArgumentException>(() => Ipv6Address.FromIPAddress(IPAddress.Loopback));
        Assert.Throws<ArgumentNullException>(() => Ipv6Address.FromIPAddress(null!));
    }

    [Fact]
    public void Bytes_RoundTripAndRejectWrongLengths()
    {
        Ipv6Address address = Ipv6Address.Parse("fe80::1234:5678:9abc:def0");
        byte[] bytes = new byte[18];
        address.WriteTo(bytes.AsSpan(1, 16));
        Assert.Equal(0, bytes[0]);
        Assert.Equal(0, bytes[17]);
        Assert.Equal(0xFE, bytes[1]);
        Assert.Equal(0x80, bytes[2]);
        Assert.Equal(0xDE, bytes[15]);
        Assert.Equal(0xF0, bytes[16]);
        Assert.Equal(address, Ipv6Address.FromBytes(bytes.AsSpan(1, 16)));
        Assert.Equal(address.ToIPAddress().GetAddressBytes(), bytes.AsSpan(1, 16).ToArray());

        byte[] shortBytes = new byte[15];
        Assert.Throws<ArgumentException>(() => address.WriteTo(shortBytes));
        Assert.Throws<ArgumentException>(() => Ipv6Address.FromBytes(shortBytes));
        Assert.Throws<ArgumentException>(() => Ipv6Address.FromBytes(new byte[17]));
        Assert.False(address.Equals("fe80::1234:5678:9abc:def0"));
    }

    [Fact]
    public void MappedAddresses_AreRecognizedButNotTreatedAsIpv4()
    {
        Ipv6Address mapped = Ipv6Address.Parse("::ffff:192.0.2.1");
        Assert.True(mapped.IsIPv4MappedToIPv6);
        Assert.True(mapped.ToIPAddress().IsIPv4MappedToIPv6);
        Assert.False(Ipv6Address.Parse("2001:db8::1").IsIPv4MappedToIPv6);
        Assert.False(Ipv6Address.Parse("::1").IsIPv4MappedToIPv6);
    }

    [Fact]
    public void EndPoint_ParsesBracketedTextAndConvertsToIPEndPoint()
    {
        Ipv6EndPoint endpoint = Ipv6EndPoint.Parse("[2001:db8::1]:443");
        Assert.Equal(Ipv6Address.Parse("2001:db8::1"), endpoint.Address);
        Assert.Equal((ushort)443, endpoint.Port);
        Assert.Equal("[2001:db8::1]:443", endpoint.ToString());
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2001:db8::1"), 443), endpoint.ToIPEndPoint());
        Assert.Equal(new Ipv6EndPoint(Ipv6Address.Parse("2001:db8::1"), 443), endpoint);
        Assert.Equal(0, Ipv6EndPoint.Parse("[::]:0").Port);

        foreach (string text in new[] { "", "2001:db8::1:443", "2001:db8::1", "[2001:db8::1]", "[]:443", "[::1]443", "[::1]:", "[::1]:65536", "[::1]:+1", "[::1]:-1", "[::ffff:192.0.2.1]:80x", " [::1]:443", "[::1]: 443", "[fe80::1%3]:443" })
            Assert.Throws<FormatException>(() => Ipv6EndPoint.Parse(text));
        Assert.Throws<ArgumentNullException>(() => Ipv6EndPoint.Parse(null!));
    }
}

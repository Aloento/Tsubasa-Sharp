namespace TsubasaSharp.Client.Net.Tests;

public class IpAddressTests
{
    [Theory]
    [InlineData("192.0.2.10", "192.0.2.10")]
    [InlineData("0.0.0.0", "0.0.0.0")]
    [InlineData("255.255.255.255", "255.255.255.255")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("2001:db8:0:0:0:0:0:1", "2001:db8::1")]
    [InlineData("::1", "::1")]
    [InlineData("::", "::")]
    [InlineData("fe80::1", "fe80::1")]
    public void ParseAndFormatRoundtrip(string input, string canonical)
    {
        IpAddress address = IpAddress.Parse(input);
        Assert.Equal(canonical, address.ToString());
        Assert.True(IpAddress.TryParse(input, out IpAddress parsed));
        Assert.Equal(address, parsed);
        Assert.Equal(address.GetHashCode(), parsed.GetHashCode());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-ip")]
    [InlineData("256.1.1.1")]
    [InlineData("2001:db8:::1")]
    [InlineData("192.0.2.1/24")]
    [InlineData("192.0.2.1:80")]
    public void TryParseRejectsGarbage(string input)
    {
        Assert.False(IpAddress.TryParse(input, out IpAddress address));
        Assert.Equal(default, address);
        Assert.Throws<FormatException>(() => IpAddress.Parse(input));
    }

    [Fact]
    public void DefaultIsIPv4Unspecified()
    {
        IpAddress address = default;
        Assert.True(address.IsIPv4);
        Assert.False(address.IsIPv6);
        Assert.True(address.IsUnspecified);
        Assert.Equal(AddressFamily.InterNetwork, address.Family);
        Assert.Equal("0.0.0.0", address.ToString());
    }

    [Fact]
    public void AddressBytesRoundtrip()
    {
        IpAddress v4 = IpAddress.Parse("192.0.2.10");
        Assert.Equal(new byte[] { 192, 0, 2, 10 }, v4.GetAddressBytes());
        Assert.Equal(4, v4.GetAddressBytes().Length);
        Assert.Equal(AddressFamily.InterNetwork, v4.Family);
        Assert.True(IpAddress.TryRead(new byte[] { 192, 0, 2, 10 }, AddressFamily.InterNetwork, out IpAddress read4));
        Assert.Equal(v4, read4);

        IpAddress v6 = IpAddress.Parse("2001:db8::1");
        byte[] expected6 = { 0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 };
        Assert.Equal(expected6, v6.GetAddressBytes());
        Assert.Equal(16, v6.GetAddressBytes().Length);
        Assert.Equal(AddressFamily.InterNetworkV6, v6.Family);
        Assert.True(IpAddress.TryRead(expected6, AddressFamily.InterNetworkV6, out IpAddress read6));
        Assert.Equal(v6, read6);
        Assert.Equal("2001:db8::1", read6.ToString());

        Assert.False(IpAddress.TryRead(new byte[3], AddressFamily.InterNetwork, out _));
        Assert.False(IpAddress.TryRead(new byte[15], AddressFamily.InterNetworkV6, out _));
        Assert.False(IpAddress.TryRead(new byte[4], AddressFamily.Unknown, out _));
        Assert.Throws<ArgumentException>(() => IpAddress.Read(new byte[3], AddressFamily.InterNetwork));

        Span<byte> small = stackalloc byte[3];
        Assert.False(v4.TryWriteTo(small, out int written));
        Assert.Equal(0, written);
        Span<byte> tooSmall6 = stackalloc byte[8];
        Assert.False(v6.TryWriteTo(tooSmall6, out written));
        Assert.Equal(0, written);
        Span<byte> buffer = stackalloc byte[16];
        Assert.True(v6.TryWriteTo(buffer, out written));
        Assert.Equal(16, written);
        Assert.True(v4.TryWriteTo(buffer, out written));
        Assert.Equal(4, written);
    }

    [Fact]
    public void EqualityIncludesAddressFamily()
    {
        IpAddress v4 = IpAddress.Parse("192.0.2.1");
        IpAddress mapped = IpAddress.Parse("::ffff:192.0.2.1");
        Assert.NotEqual(v4, mapped);
        Assert.NotEqual(v4.GetHashCode(), mapped.GetHashCode());
        Assert.Equal(v4, v4.MapToIPv6().MapToIPv4());
        Assert.Equal(v4, IpAddress.Parse("192.0.2.1"));
        Assert.True(v4 == IpAddress.Parse("192.0.2.1"));
        Assert.True(v4 != mapped);
        Assert.Equal<object>(v4, IpAddress.Parse("192.0.2.1"));
    }

    [Fact]
    public void IPv4MappedHelpers()
    {
        IpAddress mapped = IpAddress.Parse("::ffff:192.0.2.1");
        Assert.True(mapped.IsIPv6);
        Assert.True(mapped.IsIPv4MappedToIPv6);
        Assert.False(IpAddress.Parse("192.0.2.1").IsIPv4MappedToIPv6);
        Assert.False(IpAddress.Parse("2001:db8::1").IsIPv4MappedToIPv6);
        Assert.Equal(IpAddress.Parse("192.0.2.1"), mapped.MapToIPv4());
        Assert.Equal(IpAddress.Parse("0.0.0.0"), IpAddress.Parse("::ffff:0.0.0.0").MapToIPv4());

        IpAddress v6 = IpAddress.Parse("192.0.2.1").MapToIPv6();
        Assert.True(v6.IsIPv6);
        Assert.True(v6.IsIPv4MappedToIPv6);
        Assert.Equal(IpAddress.Parse("192.0.2.1"), v6.MapToIPv4());
        Assert.Equal(v6, v6.MapToIPv6());
        Assert.Throws<InvalidOperationException>(() => IpAddress.Parse("2001:db8::1").MapToIPv4());
    }
}

public class ProtectedDestinationTests
{
    [Theory]
    [InlineData("127.0.0.1", DestinationClass.Loopback)]
    [InlineData("127.255.255.254", DestinationClass.Loopback)]
    [InlineData("::1", DestinationClass.Loopback)]
    [InlineData("169.254.0.1", DestinationClass.LinkLocal)]
    [InlineData("169.254.255.254", DestinationClass.LinkLocal)]
    [InlineData("fe80::1", DestinationClass.LinkLocal)]
    [InlineData("febf:ffff:ffff:ffff:ffff:ffff:ffff:ffff", DestinationClass.LinkLocal)]
    [InlineData("224.0.0.1", DestinationClass.Multicast)]
    [InlineData("239.255.255.250", DestinationClass.Multicast)]
    [InlineData("ff02::1", DestinationClass.Multicast)]
    [InlineData("ff00::", DestinationClass.Multicast)]
    [InlineData("255.255.255.255", DestinationClass.Broadcast)]
    [InlineData("0.0.0.0", DestinationClass.Unspecified)]
    [InlineData("0.0.0.1", DestinationClass.Unspecified)]
    [InlineData("0.255.255.255", DestinationClass.Unspecified)]
    [InlineData("::", DestinationClass.Unspecified)]
    [InlineData("::ffff:127.0.0.1", DestinationClass.Loopback)]
    [InlineData("::ffff:127.255.255.254", DestinationClass.Loopback)]
    [InlineData("::ffff:169.254.1.1", DestinationClass.LinkLocal)]
    [InlineData("::ffff:224.0.0.251", DestinationClass.Multicast)]
    [InlineData("::ffff:255.255.255.255", DestinationClass.Broadcast)]
    [InlineData("::ffff:0.0.0.0", DestinationClass.Unspecified)]
    [InlineData("::ffff:0.0.0.1", DestinationClass.Unspecified)]
    public void ProtectedDestinationsAreClassified(string address, DestinationClass expected)
    {
        IpAddress ip = IpAddress.Parse(address);
        Assert.Equal(expected, ProtectedDestination.Classify(ip));
        Assert.True(ProtectedDestination.IsProtected(ip));
        Assert.NotEqual(DestinationClass.Public, expected);
    }

    [Theory]
    [InlineData("192.0.2.1")]
    [InlineData("198.51.100.7")]
    [InlineData("203.0.113.10")]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("2001:db8::1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:192.0.2.1")]
    [InlineData("::ffff:8.8.8.8")]
    public void PublicDestinationsAreNotProtected(string address)
    {
        IpAddress ip = IpAddress.Parse(address);
        Assert.Equal(DestinationClass.Public, ProtectedDestination.Classify(ip));
        Assert.False(ProtectedDestination.IsProtected(ip));
    }

    [Fact]
    public void MappedIPv6ProtectionUsesEmbeddedIPv4()
    {
        Assert.Equal(DestinationClass.LinkLocal, ProtectedDestination.Classify(IpAddress.Parse("::ffff:169.254.1.1")));
        Assert.Equal(DestinationClass.Public, ProtectedDestination.Classify(IpAddress.Parse("::ffff:203.0.113.10")));
        // Native IPv6 loopback and link-local stay protected as well.
        Assert.True(ProtectedDestination.IsProtected(IpAddress.Parse("::1")));
        Assert.True(ProtectedDestination.IsProtected(IpAddress.Parse("fe80::abcd")));
    }
}

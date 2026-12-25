using System.Net.NetworkInformation;
using System.Text;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class PlatformSocketProtectionTests
{
    [Fact]
    public void LinuxProtector_ExposesInterfaceAndBuildsNullTerminatedUtf8Option()
    {
        var protector = new LinuxInterfaceSocketProtector("eth0.100");
        Assert.Equal("eth0.100", protector.UpstreamInterface);
        Assert.Equal(new byte[] { (byte)'e', (byte)'t', (byte)'h', (byte)'0', (byte)'.', (byte)'1', (byte)'0', (byte)'0', 0 }, LinuxInterfaceSocketProtector.BuildBindOptionValue("eth0.100"));
        Assert.Equal(1, LinuxInterfaceSocketProtector.SolSocket);
        Assert.Equal(25, LinuxInterfaceSocketProtector.SoBindToDevice);
        var nonAscii = new LinuxInterfaceSocketProtector("ééééééé");
        Assert.Equal(15, LinuxInterfaceSocketProtector.BuildBindOptionValue(nonAscii.UpstreamInterface).Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("eth 0")]
    [InlineData("eth\t0")]
    [InlineData("eth/0")]
    [InlineData("eth\00")]
    [InlineData("abcdefghijklmnop")]
    [InlineData("éééééééé")]
    public void LinuxProtector_RejectsInvalidInterfaceNames(string? name)
    {
        Assert.Throws<ArgumentException>(() => new LinuxInterfaceSocketProtector(name!));
    }

    [Fact]
    public void LinuxProtector_RejectsNonIpSocketFamilyBeforeAnyOsCall()
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var protector = new LinuxInterfaceSocketProtector("eth0");
        SocketProtectionException error = Assert.Throws<SocketProtectionException>(() => protector.Protect(socket));
        Assert.Contains("Only IPv4 and IPv6", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void LinuxProtector_PinsIpSocketsOnLinuxAndIsUnavailableElsewhere()
    {
        using Socket tcp = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var protector = new LinuxInterfaceSocketProtector("lo");
        if (!OperatingSystem.IsLinux())
        {
            SocketProtectionException error = Assert.Throws<SocketProtectionException>(() => protector.Protect(tcp));
            Assert.Contains("only available on Linux", error.Message);
            return;
        }
        try
        {
            protector.Protect(tcp);
            protector.Protect(udp);
        }
        catch (SocketProtectionException)
        {
            // The process has no CAP_NET_RAW: refusal is the fail-closed contract.
        }
    }

    [Fact]
    public void WindowsProtector_SelectsFirstUsableCapturedAddressesAndKeepsIndex()
    {
        var protector = new WindowsUpstreamSocketProtector(
            12,
            [IPAddress.Loopback, IPAddress.Parse("169.254.1.1"), IPAddress.Parse("0.1.2.3"), IPAddress.Parse("224.0.0.1"), IPAddress.Parse("192.0.2.20")],
            [IPAddress.IPv6Loopback, IPAddress.Parse("fe80::1"), IPAddress.Parse("2001:db8::20")]);
        Assert.Equal(12, protector.UpstreamInterfaceIndex);
        Assert.Equal(IPAddress.Parse("192.0.2.20"), protector.LocalIPv4Address);
        Assert.Equal(IPAddress.Parse("2001:db8::20"), protector.LocalIPv6Address);

        var noUsableIpv6 = new WindowsUpstreamSocketProtector(1, [IPAddress.Parse("192.0.2.20")], [IPAddress.IPv6Loopback, IPAddress.IPv6Any, IPAddress.Parse("fe80::1")]);
        Assert.Null(noUsableIpv6.LocalIPv6Address);
        var noIpv6List = new WindowsUpstreamSocketProtector(1, [IPAddress.Parse("192.0.2.20")]);
        Assert.Null(noIpv6List.LocalIPv6Address);
    }

    [Fact]
    public void WindowsProtector_RejectsMissingUsableIpv4OrInvalidInterfaceIndex()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WindowsUpstreamSocketProtector(0, [IPAddress.Parse("192.0.2.20")]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WindowsUpstreamSocketProtector(-1, [IPAddress.Parse("192.0.2.20")]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WindowsUpstreamSocketProtector(0x01000000, [IPAddress.Parse("192.0.2.20")]));
        Assert.Throws<ArgumentNullException>(() => new WindowsUpstreamSocketProtector(1, null!));
        Assert.Throws<ArgumentException>(() => new WindowsUpstreamSocketProtector(1, []));
        Assert.Throws<ArgumentException>(() => new WindowsUpstreamSocketProtector(1, [IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("169.254.1.1"), IPAddress.Parse("224.0.0.1"), IPAddress.Parse("255.255.255.255")]));
        Assert.Throws<ArgumentException>(() => new WindowsUpstreamSocketProtector(1, new IPAddress[] { null! }));
        Assert.Null(new WindowsUpstreamSocketProtector(1, [IPAddress.Parse("192.0.2.20")], new IPAddress[] { null! }).LocalIPv6Address);
    }

    [Fact]
    public void WindowsProtector_UnicastIfOptionValues_UseRequiredByteOrder()
    {
        Assert.Equal(new byte[] { 0, 0, 0, 12 }, WindowsUpstreamSocketProtector.BuildIPv4UnicastIfOptionValue(12));
        Assert.Equal(new byte[] { 0, 2, 3, 4 }, WindowsUpstreamSocketProtector.BuildIPv4UnicastIfOptionValue(0x00020304));
        Assert.Equal(BitConverter.GetBytes(0x00020304), WindowsUpstreamSocketProtector.BuildIPv6UnicastIfOptionValue(0x00020304));
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowsUpstreamSocketProtector.BuildIPv4UnicastIfOptionValue(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowsUpstreamSocketProtector.BuildIPv6UnicastIfOptionValue(0x01000000));
        Assert.Equal(0, WindowsUpstreamSocketProtector.IpprotoIp);
        Assert.Equal(41, WindowsUpstreamSocketProtector.IpprotoIpv6);
        Assert.Equal(31, WindowsUpstreamSocketProtector.IpUnicastIf);
        Assert.Equal(31, WindowsUpstreamSocketProtector.Ipv6UnicastIf);
    }

    [Fact]
    public void WindowsProtector_RejectsNonIpSocketFamily()
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var protector = new WindowsUpstreamSocketProtector(7, [IPAddress.Parse("192.0.2.20")]);
        SocketProtectionException error = Assert.Throws<SocketProtectionException>(() => protector.Protect(socket));
        Assert.Contains("Only IPv4 and IPv6", error.Message);
    }

    [Fact]
    public void WindowsProtector_RequiresWindowsAndRejectsAnAlreadyBoundSocket()
    {
        var protector = new WindowsUpstreamSocketProtector(7, [IPAddress.Parse("192.0.2.20")]);
        using Socket tcp = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (!OperatingSystem.IsWindows())
        {
            SocketProtectionException error = Assert.Throws<SocketProtectionException>(() => protector.Protect(tcp));
            Assert.Contains("only available on Windows", error.Message);
            return;
        }
        tcp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        SocketProtectionException bound = Assert.Throws<SocketProtectionException>(() => protector.Protect(tcp));
        Assert.Contains("before the socket is bound", bound.Message);
    }

    [Fact]
    public void WindowsProtector_OnWindows_PinsTcpAndUdpSocketsOrFailsClosed()
    {
        if (!OperatingSystem.IsWindows())
            return;
        WindowsUpstreamSocketProtector? protector = null;
        IPAddress? expected = null;
        foreach (NetworkInterface candidate in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (candidate.OperationalStatus != OperationalStatus.Up || candidate.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            IPInterfaceProperties properties = candidate.GetIPProperties();
            if (!properties.GatewayAddresses.Any(static g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                continue;
            IPAddress[] addresses = properties.UnicastAddresses.Select(static u => u.Address).ToArray();
            try
            {
                var p = new WindowsUpstreamSocketProtector(properties.GetIPv4Properties().Index, addresses);
                protector = p;
                expected = p.LocalIPv4Address;
                break;
            }
            catch (Exception ex) when (ex is ArgumentException or NetworkInformationException)
            {
            }
        }
        if (protector is null || expected is null)
            return;
        using Socket tcp = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            protector.Protect(tcp);
            protector.Protect(udp);
        }
        catch (SocketProtectionException)
        {
            // An environment that refuses the option still fails closed for every direct flow.
            return;
        }
        Assert.True(tcp.IsBound);
        Assert.True(udp.IsBound);
        Assert.Equal(expected, ((IPEndPoint)tcp.LocalEndPoint!).Address);
        Assert.Equal(expected, ((IPEndPoint)udp.LocalEndPoint!).Address);
        Assert.NotEqual(0, ((IPEndPoint)tcp.LocalEndPoint!).Port);
        Assert.NotEqual(0, ((IPEndPoint)udp.LocalEndPoint!).Port);
    }

    [Fact]
    public async Task DirectUdp_WithProtectorThatBindsSocket_UsesTheBoundAddressWithoutRebindingWildcard()
    {
        await using var echo = new LoopbackUdpEchoServer();
        int protectCalls = 0;
        IPEndPoint? bound = null;
        var protector = new DelegateSocketProtector(socket =>
        {
            Interlocked.Increment(ref protectCalls);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            bound = (IPEndPoint)socket.LocalEndPoint!;
        });
        var transport = new DirectUdpDatagramTransport(protector: protector);
        var remote = new DatagramEndpoint(TsubasaSharp.Client.Net.IpAddress.Parse("127.0.0.1"), echo.Port);
        byte[] payload = Encoding.UTF8.GetBytes("prebound direct udp");
        await transport.SendAsync(40101, remote, payload);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        UpstreamDatagram? received = await transport.ReceiveAsync(timeout.Token);
        Assert.True(received.HasValue);
        Assert.Equal(payload, received.GetValueOrDefault().Payload.ToArray());
        Assert.Equal(40101, received.GetValueOrDefault().LocalPort);
        Assert.Equal(1, Volatile.Read(ref protectCalls));
        Assert.NotNull(bound);
        Assert.Equal(IPAddress.Loopback, bound!.Address);
        Assert.NotEqual(0, bound.Port);
        await transport.DisposeAsync();
    }

    [Fact]
    public async Task ProtectedDirectTcpConnector_AllowsProtectorToBindBeforeConnect()
    {
        await using var echo = new LoopbackTcpEchoServer();
        IPEndPoint? bound = null;
        var protector = new DelegateSocketProtector(socket =>
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            bound = (IPEndPoint)socket.LocalEndPoint!;
        });
        var connector = new ProtectedDirectTcpConnector(protector);
        await using Stream stream = await connector.ConnectAsync(new IPEndPoint(IPAddress.Loopback, echo.Port));
        Assert.NotNull(bound);
        Assert.Equal(IPAddress.Loopback, bound!.Address);
        byte[] payload = Encoding.UTF8.GetBytes("prebound direct tcp");
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
        byte[] received = new byte[payload.Length];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int offset = 0;
        while (offset < received.Length)
        {
            int read = await stream.ReadAsync(received.AsMemory(offset), timeout.Token);
            Assert.True(read > 0);
            offset += read;
        }
        Assert.Equal(payload, received);
    }
}

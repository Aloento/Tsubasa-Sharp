using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class UdpDnsTransportTests
{
    private static readonly IPEndPoint Server = new(IPAddress.Parse("127.0.0.1"), 5353);

    private static UdpDnsTransportOptions Options() => new()
    {
        Server = Server,
        Timeout = TimeSpan.FromSeconds(1),
        MaxAttempts = 1,
    };

    [Fact]
    public async Task Udp_AppendsOptAndReturnsValidatedResponse()
    {
        DnsMessage query = DnsTestData.Query("udp.example.test", DnsType.A, 0x2201);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.21");
        var sockets = new List<ScriptedDatagramSocket>();
        var transport = new UdpDnsTransport(Options(), () =>
        {
            var socket = new ScriptedDatagramSocket(ScriptedDatagramSocket.Reply(expected, Server));
            sockets.Add(socket);
            return socket;
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.21")], response.GetAddresses(DnsType.A));
        ScriptedDatagramSocket created = Assert.Single(sockets);
        Assert.Equal(1, created.Disposed);
        var sent = Assert.Single(created.Sent);
        Assert.Equal(Server, sent.Remote);
        DnsMessage sentQuery = DnsCodec.Parse(sent.Data);
        Assert.Equal(0x2201, sentQuery.Id);
        Assert.Equal("udp.example.test.", Assert.Single(sentQuery.Questions).Name);
        DnsResourceRecord opt = Assert.Single(sentQuery.Additionals);
        Assert.Equal(DnsType.OPT, opt.Type);
        Assert.Equal(1232, opt.Edns!.UdpPayloadSize);
        Assert.False(opt.Edns.DnssecOk);
        Assert.Equal("udp", transport.Name);
        Assert.Equal(DnsTransportTier.Direct, transport.Tier);
        Assert.Equal(DnsTransportProtocol.Udp, transport.Protocol);
    }

    [Fact]
    public async Task Udp_PreservesExistingEdnsAndDoesNotAppendSecondOpt()
    {
        DnsMessage query = DnsMessage.CreateQuery("edns.example.test", DnsType.A, DnsClass.IN, 0x2202, recursionDesired: true, ednsUdpSize: 1400, dnssecOk: true);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.22");
        ScriptedDatagramSocket? socket = null;
        var transport = new UdpDnsTransport(Options() with { EdnsUdpSize = 1232 }, () =>
        {
            socket = new ScriptedDatagramSocket(ScriptedDatagramSocket.Reply(expected, Server));
            return socket;
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal(DnsRCode.NoError, response.RCode);
        DnsMessage sentQuery = DnsCodec.Parse(Assert.Single(socket!.Sent).Data);
        DnsResourceRecord opt = Assert.Single(sentQuery.Additionals);
        Assert.Equal(1400, opt.Edns!.UdpPayloadSize);
        Assert.True(opt.Edns.DnssecOk);
    }

    [Fact]
    public async Task Udp_CanDisableAutomaticEdns()
    {
        DnsMessage query = DnsTestData.Query("no-edns.example.test", DnsType.A, 0x2203);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.23");
        ScriptedDatagramSocket? socket = null;
        var transport = new UdpDnsTransport(Options() with { EdnsUdpSize = null }, () =>
        {
            socket = new ScriptedDatagramSocket(ScriptedDatagramSocket.Reply(expected, Server));
            return socket;
        });

        await transport.SendAsync(query);

        DnsMessage sentQuery = DnsCodec.Parse(Assert.Single(socket!.Sent).Data);
        Assert.Empty(sentQuery.Additionals);
    }

    [Fact]
    public async Task Udp_IgnoresDatagramsFromOtherEndpointsThenAcceptsServerReply()
    {
        DnsMessage query = DnsTestData.Query("source.example.test", DnsType.A, 0x2204);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.24");
        var other = new IPEndPoint(IPAddress.Parse("192.0.2.99"), 5353);
        var sockets = new List<ScriptedDatagramSocket>();
        var transport = new UdpDnsTransport(Options(), () =>
        {
            var socket = new ScriptedDatagramSocket(
                ScriptedDatagramSocket.Reply(expected, other),
                ScriptedDatagramSocket.Reply(expected, Server));
            sockets.Add(socket);
            return socket;
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.24")], response.GetAddresses(DnsType.A));
        Assert.Equal(1, Assert.Single(sockets).Disposed);
    }

    [Fact]
    public async Task Udp_OnlyWrongSourceDatagramsExhaustDatagramBudgetAndReportTimeout()
    {
        DnsMessage query = DnsTestData.Query("spoof.example.test", DnsType.A, 0x2205);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.25");
        var other = new IPEndPoint(IPAddress.Parse("192.0.2.99"), 5353);
        var sockets = new List<ScriptedDatagramSocket>();
        var transport = new UdpDnsTransport(Options() with { MaxDatagramsPerAttempt = 2 }, () =>
        {
            var socket = new ScriptedDatagramSocket(
                ScriptedDatagramSocket.Reply(expected, other),
                ScriptedDatagramSocket.Reply(expected, other));
            sockets.Add(socket);
            return socket;
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Timeout, error.Error);
        Assert.Equal(1, Assert.Single(sockets).Disposed);
    }

    [Fact]
    public async Task Udp_MismatchedIdIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("id.example.test", DnsType.A, 0x2206);
        DnsMessage otherQuery = DnsTestData.Query("id.example.test", DnsType.A, 0x2207);
        DnsMessage expected = DnsTestData.AResponse(otherQuery, 60, "203.0.113.26");
        int factoryCalls = 0;
        var transport = new UdpDnsTransport(Options() with { MaxAttempts = 3 }, () =>
        {
            factoryCalls++;
            return new ScriptedDatagramSocket(ScriptedDatagramSocket.Reply(expected, Server));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Equal(1, factoryCalls);
    }

    [Fact]
    public async Task Udp_MalformedDatagramIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("malformed.example.test", DnsType.A, 0x2208);
        byte[][] junk = [[0x00], [0xFF, 0xFF, 0xFF, 0xFF], [0x12, 0x34, 0x81, 0x80, 0x00, 0x01]];
        int factoryCalls = 0;
        var transport = new UdpDnsTransport(Options() with { MaxAttempts = 3 }, () =>
        {
            byte[] payload = junk[factoryCalls++ % junk.Length];
            return new ScriptedDatagramSocket(ScriptedDatagramSocket.Reply(payload, Server));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Equal(1, factoryCalls);
    }

    [Fact]
    public async Task Udp_ReturnsTruncatedResponseAsIs()
    {
        DnsMessage query = DnsTestData.Query("truncated.example.test", DnsType.A, 0x2209);
        DnsMessage expected = DnsTestData.TruncatedResponse(query);
        var transport = new UdpDnsTransport(Options(), () => new ScriptedDatagramSocket(ScriptedDatagramSocket.Reply(expected, Server)));

        DnsMessage response = await transport.SendAsync(query);

        Assert.True(response.Truncated);
        Assert.Equal([IPAddress.Parse("203.0.113.9")], response.GetAddresses(DnsType.A));
    }

    [Fact]
    public async Task Udp_TimeoutsAreRetriedThenReportTimeout()
    {
        DnsMessage query = DnsTestData.Query("timeout.example.test", DnsType.A, 0x2210);
        var sockets = new List<ScriptedDatagramSocket>();
        var transport = new UdpDnsTransport(Options() with { Timeout = TimeSpan.FromMilliseconds(20), MaxAttempts = 2 }, () =>
        {
            var socket = new ScriptedDatagramSocket(ScriptedDatagramSocket.Hanging());
            sockets.Add(socket);
            return socket;
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Timeout, error.Error);
        Assert.Equal(2, sockets.Count);
        Assert.All(sockets, socket => Assert.Equal(1, socket.Disposed));
    }

    [Fact]
    public async Task Udp_SocketFailureIsRetriedThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("retry.example.test", DnsType.A, 0x2211);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.27");
        int factoryCalls = 0;
        var transport = new UdpDnsTransport(Options() with { MaxAttempts = 2 }, () =>
        {
            factoryCalls++;
            return factoryCalls == 1
                ? new ScriptedDatagramSocket
                {
                    OnSend = (_, _, _) => ValueTask.FromException<int>(new SocketException((int)SocketError.ConnectionRefused)),
                }
                : new ScriptedDatagramSocket(ScriptedDatagramSocket.Reply(expected, Server));
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.27")], response.GetAddresses(DnsType.A));
        Assert.Equal(2, factoryCalls);
    }

    [Fact]
    public async Task Udp_ExhaustedSocketFailuresReportConnectionFailed()
    {
        DnsMessage query = DnsTestData.Query("refused.example.test", DnsType.A, 0x2212);
        int factoryCalls = 0;
        var transport = new UdpDnsTransport(Options() with { MaxAttempts = 2 }, () =>
        {
            factoryCalls++;
            return new ScriptedDatagramSocket
            {
                OnSend = (_, _, _) => ValueTask.FromException<int>(new SocketException((int)SocketError.ConnectionRefused)),
            };
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.ConnectionFailed, error.Error);
        Assert.Equal(2, factoryCalls);
    }

    [Fact]
    public async Task Udp_OutOfRangeReportedLengthIsProtocolError()
    {
        DnsMessage query = DnsTestData.Query("length.example.test", DnsType.A, 0x2213);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.28");
        byte[] payload = DnsCodec.Serialize(expected);
        var socket = new ScriptedDatagramSocket((buffer, _) =>
        {
            payload.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(new DnsDatagram(buffer.Length + 1, Server));
        });
        var transport = new UdpDnsTransport(Options(), () => socket);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Equal(1, socket.Disposed);
    }

    [Fact]
    public async Task Udp_CallerCancellationPropagates()
    {
        DnsMessage query = DnsTestData.Query("cancel.example.test", DnsType.A, 0x2214);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var transport = new UdpDnsTransport(Options() with { Timeout = TimeSpan.FromSeconds(10), MaxAttempts = 3 }, () => new ScriptedDatagramSocket(ScriptedDatagramSocket.Hanging()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(query, cts.Token).AsTask());
    }

    [Fact]
    public void Udp_OptionsAreValidatedAndDefaultsDocumented()
    {
        var defaults = new UdpDnsTransportOptions { Server = Server };
        Assert.Equal(TimeSpan.FromSeconds(3), defaults.Timeout);
        Assert.Equal(2, defaults.MaxAttempts);
        Assert.Equal(4096, defaults.MaxResponseBytes);
        Assert.Equal((ushort)1232, defaults.EdnsUdpSize);
        Assert.Equal(8, defaults.MaxDatagramsPerAttempt);
        Assert.Equal(DnsTransportTier.Direct, defaults.Tier);
        Assert.Equal("udp", defaults.Name);
        Assert.Equal(DnsTransportProtocol.Udp, new UdpDnsTransport(defaults).Protocol);

        Assert.Throws<ArgumentNullException>(() => new UdpDnsTransport(null!));
        Assert.Throws<ArgumentNullException>(() => new UdpDnsTransport(defaults with { Server = null! }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpDnsTransport(defaults with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpDnsTransport(defaults with { Timeout = TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpDnsTransport(defaults with { MaxAttempts = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpDnsTransport(defaults with { MaxAttempts = 17 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpDnsTransport(defaults with { MaxResponseBytes = 11 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpDnsTransport(defaults with { MaxDatagramsPerAttempt = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpDnsTransport(defaults with { MaxDatagramsPerAttempt = 65 }));
        Assert.Throws<ArgumentException>(() => new UdpDnsTransport(defaults with { Name = "  " }));
        Assert.Throws<ArgumentException>(() => new UdpDnsTransport(defaults with { Name = null! }));
    }
}

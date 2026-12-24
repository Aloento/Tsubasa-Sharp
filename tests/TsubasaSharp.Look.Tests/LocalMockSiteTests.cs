using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.Look.Tests;

internal enum MockMode
{
    Full,
    ShortScid,
    WrongGroup,
    WrongSuite,
    Retry,
}

/// <summary>A controllable loopback UDP site that answers the probe with real QUIC Initial/Handshake shaped flights.</summary>
internal sealed class LoopbackMockSite : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _completion;

    public LoopbackMockSite(MockMode mode)
    {
        Mode = mode;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        _completion = Task.Run(() => RunAsync(_cts.Token));
    }

    public MockMode Mode { get; }
    public int Port { get; }
    public List<byte[]> ClientDatagrams { get; } = [];
    public List<byte[]> ServerDatagrams { get; } = [];
    public Task Completion => _completion;

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var buffer = new byte[65535];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            while (ClientDatagrams.Count < 2)
            {
                SocketReceiveFromResult result = await _socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, remote, ct);
                remote = result.RemoteEndPoint;
                ClientDatagrams.Add(buffer.AsSpan(0, result.ReceivedBytes).ToArray());
            }

            byte[][] reply = Mode == MockMode.Retry ? [BuildRetry()] : BuildReply(ClientDatagrams[0], ClientDatagrams[1]);
            foreach (byte[] datagram in reply)
            {
                await _socket.SendToAsync(datagram.AsMemory(), SocketFlags.None, remote, ct);
                ServerDatagrams.Add(datagram);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException) when (ct.IsCancellationRequested)
        {
        }
    }

    private byte[][] BuildReply(byte[] first, byte[] second)
    {
        (byte[] dcid, byte[] scid) = ParseClientCids(first);
        byte[] serverScid = Mode == MockMode.ShortScid
            ? new byte[] { 0xa1, 0xa2, 0xa3, 0xa4 }
            : ShapeFactory.ServerScid.ToArray();
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        byte[] hello;
        switch (Mode)
        {
            case MockMode.Full:
                // The real client sends an empty legacy_session_id (RFC 9001 section 8.4),
                // so a realistic ServerHello echoes an empty session ID: 1178 bytes.
                hello = TestTls.ServerHello(0x1301, 0x11ec, 1120, sessionIdLength: 0);
                break;
            case MockMode.ShortScid:
                shape = ShapeFactory.MinimalSample();
                hello = TestTls.ServerHello();
                break;
            case MockMode.WrongGroup:
                hello = TestTls.ServerHello(0x1301, 0x001d, 32);
                break;
            case MockMode.WrongSuite:
                hello = TestTls.ServerHello(0x1304, 0x11ec, 1120);
                break;
            default:
                throw new InvalidOperationException("No server shape for mode " + Mode);
        }

        var material = new LookServerHandshakeMaterial
        {
            ServerHello = hello,
            ReplyBody = ShapeFactory.ReplyBody(64),
            ClientDestinationConnectionId = dcid,
            ClientSourceConnectionId = scid,
            ServerSourceConnectionId = serverScid,
            HandshakeProtectionKey = ShapeFactory.HpKey.ToArray(),
            AcknowledgedPacketNumber = 1,
        };
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(first.Length + second.Length);
        LookServerFlightResult result = new LookServerFlightBuilder().Build(shape, material, ledger);
        if (!result.IsComplete)
            throw new InvalidOperationException("mock server flight was unexpectedly truncated");
        return result.Datagrams.Select(d => d.ToArray()).ToArray();
    }

    private static (byte[] Dcid, byte[] Scid) ParseClientCids(byte[] datagram)
    {
        int p = 5;
        int dcidLength = datagram[p++];
        byte[] dcid = datagram.AsSpan(p, dcidLength).ToArray();
        p += dcidLength;
        int scidLength = datagram[p++];
        byte[] scid = datagram.AsSpan(p, scidLength).ToArray();
        return (dcid, scid);
    }

    private static byte[] BuildRetry()
    {
        byte[] retry = new byte[64];
        retry[0] = 0xf0;
        BinaryPrimitives.WriteUInt32BigEndian(retry.AsSpan(1, 4), 1);
        retry[5] = 0; // DCID length
        retry[6] = 8; // SCID length
        for (int i = 0; i < 8; i++)
            retry[7 + i] = (byte)(0xa1 + i);
        retry[15] = 0; // token length
        return retry;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            await _completion.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            _socket.Dispose();
            _cts.Dispose();
        }
    }
}

public sealed class LocalMockSiteTests
{
    [Fact]
    public async Task FullMockSite_ProbeCalibrates_FromRealLoopbackUdpFlight()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var time = new FixedTimeProvider(now);
        await using var site = new LoopbackMockSite(MockMode.Full);
        var probe = new UdpLookSiteProbe(new LookProbeOptions
        {
            Samples = 1,
            MaxAttempts = 1,
            ReadWait = TimeSpan.FromMilliseconds(200),
            FlightGap = TimeSpan.FromMilliseconds(100),
        }, time);

        LookCalibration calibration = await probe.ProbeAsync("localhost", site.Port, "localhost", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        await site.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("udp-probe", calibration.Source);
        Assert.Equal("localhost", calibration.SiteHost);
        Assert.Equal(site.Port, calibration.SitePort);
        Assert.Equal("localhost", calibration.Sni);
        Assert.Equal(now, calibration.ObservedAt);
        Assert.Single(calibration.Samples);
        LookFirstFlightShape shape = calibration.Samples[0];
        Assert.Equal(new[] { 40, 1250, 1250, 1250, 1250, 1118 }, shape.Datagrams.Select(d => d.Size).ToArray());
        Assert.Equal(6158, shape.TotalBytes);
        Assert.Equal(new[]
        {
            QuicPacketClass.Initial, QuicPacketClass.Initial, QuicPacketClass.Handshake,
            QuicPacketClass.Handshake, QuicPacketClass.ShortHeader, QuicPacketClass.Handshake,
        }, shape.Datagrams.Select(d => d.Packets.Single().Class).ToArray());
        Assert.True(shape.Datagrams[0].Packets[0].Acknowledges);
        Assert.False(shape.Datagrams[1].Packets[0].Acknowledges);
        Assert.Equal(new[] { new CryptoRange(0, 1178) }, shape.Datagrams[1].Packets[0].Crypto);
        for (int i = 0; i < shape.Datagrams.Count; i++)
        {
            Assert.True(shape.Datagrams[i].AfterMs >= 0);
            if (i > 0)
                Assert.True(shape.Datagrams[i].AfterMs >= shape.Datagrams[i - 1].AfterMs);
        }
        Assert.True(shape.Datagrams[5].AfterMs < 5000);
        Assert.True(LookShapeValidator.ValidateSample(shape).IsValid);

        LookShapeComparison expected = LookShapeComparer.Compare(ShapeFactory.BaseServerShape(), shape, clientBytes: 2500);
        Assert.True(expected.ByteLengthsMatch);
        Assert.True(expected.PacketClassesMatch);
        Assert.Equal(0L, expected.QuadraticSizeDeviation);
        Assert.True(expected.WithinThreeTimes);
        Assert.Equal(7500L, expected.ThreeTimesBudget);

        LookShapeCatalog catalog = LookShapeCatalog.FromCalibration(calibration, 4);
        Assert.Equal("udp-probe", catalog.Source);
        Assert.False(catalog.IsExplicitTestFallback);
        Assert.Single(catalog.Samples);
        Assert.Empty(catalog.Rejected);

        Assert.Equal(2, site.ClientDatagrams.Count);
        Assert.All(site.ClientDatagrams, d => Assert.Equal(1250, d.Length));
        Assert.Equal(6, site.ServerDatagrams.Count);
        byte[] clientDcid = site.ClientDatagrams[0].AsSpan(6, site.ClientDatagrams[0][5]).ToArray();
        Assert.Equal(8, clientDcid.Length);
        LookServerFlightInspection inspected = LookServerFlightInspector.Inspect(site.ServerDatagrams, clientDcid);
        Assert.False(inspected.IsRetry);
        Assert.Equal(ShapeFactory.ServerScid, inspected.ServerSourceConnectionId);
        Assert.Equal(1178, inspected.HelloCryptoBytes);
        Assert.NotNull(inspected.ServerHello);
        Assert.Equal((ushort)0x1301, inspected.ServerHello!.Suite);
        Assert.Equal((ushort)0x11ec, inspected.ServerHello.Group);
        Assert.Equal(1120, inspected.ServerHello.KeyShareLength);
        Assert.Equal(1178, inspected.ServerHello.HelloLength);
        Assert.False(inspected.ServerHello.IsHelloRetryRequest);
        Assert.Equal(1178, inspected.ServerHelloStream.Length);
        Assert.Equal(new[] { 40, 1250, 1250, 1250, 1250, 1118 }, inspected.Datagrams.Select(d => d.Size).ToArray());

        string json = LookShapeJson.Write(calibration, indented: true);
        LookShapeCatalog reloaded = LookShapeCatalog.LoadJson(json);
        Assert.Equal("udp-probe", reloaded.Source);
        Assert.Single(reloaded.Samples);
        LookShapeComparison roundTrip = LookShapeComparer.Compare(shape, reloaded.Samples[0], clientBytes: 2500);
        Assert.True(roundTrip.ByteLengthsMatch);
        Assert.True(roundTrip.PacketClassesMatch);
        Assert.Equal(0L, roundTrip.QuadraticSizeDeviation);
        Assert.True(roundTrip.WithinThreeTimes);
        Assert.Equal(6, reloaded.Samples[0].DatagramCount);
        for (int i = 0; i < shape.Datagrams.Count; i++)
            Assert.Equal(shape.Datagrams[i].AfterMs, reloaded.Samples[0].Datagrams[i].AfterMs, precision: 3);
    }

    [Fact]
    public async Task ProbeRejects_ShortServerConnectionId() =>
        await AssertRejected(MockMode.ShortScid, "ShortServerConnectionId", expectedServerDatagrams: 2);

    [Fact]
    public async Task ProbeRejects_NonHybridServerHello() =>
        await AssertRejected(MockMode.WrongGroup, "NotHybridGroup", expectedServerDatagrams: 6);

    [Fact]
    public async Task ProbeRejects_UnsupportedCipherSuite() =>
        await AssertRejected(MockMode.WrongSuite, "UnsupportedCipherSuite", expectedServerDatagrams: 6);

    [Fact]
    public async Task ProbeRejects_RetryWithoutFallingBack() =>
        await AssertRejected(MockMode.Retry, "Retry", expectedServerDatagrams: 1);

    private static async Task AssertRejected(MockMode mode, string fragment, int expectedServerDatagrams)
    {
        await using var site = new LoopbackMockSite(mode);
        var probe = new UdpLookSiteProbe(new LookProbeOptions
        {
            Samples = 1,
            MaxAttempts = 1,
            ReadWait = TimeSpan.FromMilliseconds(100),
            FlightGap = TimeSpan.FromMilliseconds(100),
        });
        LookProbeException error = await Assert.ThrowsAsync<LookProbeException>(async () => await probe.ProbeAsync("localhost", site.Port, "localhost", CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(10));
        await site.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LookProbeError.NoValidSample, error.Error);
        Assert.Contains(fragment, error.Message);
        Assert.DoesNotContain("Explicit fallback", error.Message);
        Assert.Equal(expectedServerDatagrams, site.ServerDatagrams.Count);
        Assert.Equal(2, site.ClientDatagrams.Count);
    }
}

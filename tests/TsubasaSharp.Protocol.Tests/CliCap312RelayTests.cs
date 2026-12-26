using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliCap312RelayTests
{
    private const string SamplePassword = "cap312-relay-test-password-0123456789";

    [Fact]
    public void Parse_Cap312_IsAnExplicitRelayAndLocalProxyOptIn()
    {
        Assert.False(CommandLine.Parse(new[] { "relay", "--listen", "127.0.0.1:42000", "--password", SamplePassword }, _ => null).Cap312);
        Assert.True(CommandLine.Parse(new[] { "relay", "--listen", "127.0.0.1:42000", "--password", SamplePassword, "--cap312" }, _ => null).Cap312);
        Assert.True(CommandLine.Parse(new[] { "socks5", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:42000", "--password", SamplePassword, "--cap312" }, _ => null).Cap312);
        Assert.True(CommandLine.Parse(new[] { "http", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:42000", "--password", SamplePassword, "--cap312" }, _ => null).Cap312);
        Assert.Contains("only supported", Assert.Throws<CommandLineException>(() => CommandLine.Parse(new[] { "client", "--listen", "127.0.0.1:42000", "--server", "127.0.0.1:42001", "--password", SamplePassword, "--cap312" }, _ => null)).Message);
        Assert.Contains("only supported", Assert.Throws<CommandLineException>(() => CommandLine.Parse(new[] { "server", "--listen", "127.0.0.1:42000", "--upstream", "127.0.0.1:42001", "--password", SamplePassword, "--cap312" }, _ => null)).Message);
        Assert.Contains("takes no value", Assert.Throws<CommandLineException>(() => CommandLine.Parse(new[] { "relay", "--listen", "127.0.0.1:42000", "--password", SamplePassword, "--cap312=1" }, _ => null)).Message);
    }

    [Fact]
    public async Task DefaultRelay_DoesNotNegotiateCap312_WhenOptInClientAsks()
    {
        var result = await RoundTripAsync(serverCap312: false, clientCap312: true, useUpstreamStreams: true);
        Assert.False(result.SupportsCap312);
        Assert.Equal(0UL, result.NegotiatedCapabilities & ProtocolV2.Cap312);
        Assert.True(result.UsesUpstreamStreams);
    }

    [Fact]
    public async Task Cap312Relay_OldClientDoesNotSelectShortFormat()
    {
        var result = await RoundTripAsync(serverCap312: true, clientCap312: false, useUpstreamStreams: true);
        Assert.False(result.SupportsCap312);
        Assert.Equal(0UL, result.NegotiatedCapabilities & ProtocolV2.Cap312);
    }

    [Fact]
    public async Task UdpRelay_Cap312UpstreamStreams_RoundTripsWithShortNegotiatedHeaders()
    {
        var result = await RoundTripAsync(serverCap312: true, clientCap312: true, useUpstreamStreams: true);
        Assert.True(result.SupportsCap312);
        Assert.NotEqual(0UL, result.NegotiatedCapabilities & ProtocolV2.CapStream);
        Assert.Equal(0UL, result.NegotiatedCapabilities & ProtocolV2.CapTsm);
    }

    [Fact]
    public async Task UdpRelay_Cap312Tsm_RoundTripsLongMuxFramesUnderShortSessionHeaders()
    {
        var result = await RoundTripAsync(serverCap312: true, clientCap312: true, useUpstreamStreams: false);
        Assert.True(result.SupportsCap312);
        Assert.NotEqual(0UL, result.NegotiatedCapabilities & ProtocolV2.CapTsm);
        Assert.Equal(0UL, result.NegotiatedCapabilities & ProtocolV2.CapStream);
    }

    [Theory]
    [InlineData(ObfsPrefixStyle.Random)]
    [InlineData(ObfsPrefixStyle.TlsRecord)]
    public async Task ObfsRelay_Cap312_SwitchesToShortObfsAfterOldHandshake(ObfsPrefixStyle style)
    {
        var result = await RoundTripAsync(serverCap312: true, clientCap312: true, useUpstreamStreams: true, obfsStyle: style);
        Assert.True(result.SupportsCap312);
        Assert.True(result.UsesUpstreamStreams);
    }

    [Fact]
    public async Task LookRelay_Cap312_SwitchesToShortLookDataAfterLookHandshake()
    {
        var result = await RoundTripAsync(serverCap312: true, clientCap312: true, useUpstreamStreams: true, useLook: true);
        Assert.True(result.SupportsCap312);
        Assert.Equal(CarrierKind.Udp, result.SelectedCarrier);
        Assert.True(result.UsesUpstreamStreams);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ObfsPrefixStyle.Random)]
    [InlineData(ObfsPrefixStyle.TlsRecord)]
    public async Task FakeTcpRelay_Cap312_ShortSessionAndObfsDataRoundTripWhenCarrierAvailable(ObfsPrefixStyle? style)
    {
        if (!FakeTcpCapabilities.Probe().Supported) return;

        var result = await RoundTripAsync(serverCap312: true, clientCap312: true, useUpstreamStreams: true,
            obfsStyle: style, transport: CarrierSelectionMode.FakeTcp);
        Assert.True(result.SupportsCap312);
        Assert.Equal(CarrierKind.FakeTcp, result.SelectedCarrier);
        Assert.True(result.UsesUpstreamStreams);
    }

    private static async Task<RoundTripResult> RoundTripAsync(
        bool serverCap312, bool clientCap312, bool useUpstreamStreams,
        ObfsPrefixStyle? obfsStyle = null, bool useLook = false,
        CarrierSelectionMode transport = CarrierSelectionMode.Udp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = timeout.Token;
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        var relayEndPoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        using ObfsCodec? obfs = obfsStyle is { } style ? new ObfsCodec(psk, style) : null;
        using UdpClient? lookSite = useLook ? new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)) : null;
        IPEndPoint? lookSiteEndPoint = lookSite is null ? null : (IPEndPoint)lookSite.Client.LocalEndPoint!;
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            relayEndPoint, psk, relayCts.Token, obfs: obfs, transport: transport,
            lookSite: lookSiteEndPoint, cap312: serverCap312));
        await using var echo = new Cap312EchoServer();
        RelayStreamClient? client = null;
        RoundTripResult? outcome = null;
        byte[] payload = new byte[32_768];
        new Random(312).NextBytes(payload);
        try
        {
            await Task.Delay(200, ct);
            client = await ConnectWithRetryAsync(relayTask, relayEndPoint, psk, obfs, useUpstreamStreams, clientCap312, useLook, transport, ct);
            Assert.Equal(useUpstreamStreams, client.UsesUpstreamStreams);
            await using (Stream stream = await client.OpenStreamAsync("127.0.0.1", echo.Port, ct))
            {
                await stream.WriteAsync(payload, ct);
                byte[] echoed = new byte[payload.Length];
                await stream.ReadExactlyAsync(echoed, ct);
                Assert.Equal(payload, echoed);
            }
            outcome = new RoundTripResult(client.NegotiatedCapabilities, client.SupportsCap312, client.UsesUpstreamStreams, client.SelectedCarrier);
        }
        finally
        {
            if (client is not null) await client.DisposeAsync();
            relayCts.Cancel();
            await ObserveStoppedAsync(relayTask);
        }
        return outcome!;
    }

    private sealed record RoundTripResult(ulong NegotiatedCapabilities, bool SupportsCap312, bool UsesUpstreamStreams, CarrierKind SelectedCarrier);

    private static async Task<RelayStreamClient> ConnectWithRetryAsync(Task<int> relayTask, IPEndPoint relayEndPoint, byte[] psk,
        ObfsCodec? obfs, bool useUpstreamStreams, bool useCap312, bool useLook, CarrierSelectionMode transport, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (relayTask.IsCompleted) throw new Xunit.Sdk.XunitException($"relay stopped before the client connected: {await relayTask}");
            try
            {
                return await RelayStreamClient.ConnectAsync(
                    relayEndPoint, psk, obfs: obfs,
                    options: new RelayStreamClientOptions
                    {
                        UseUpstreamStreams = useUpstreamStreams,
                        UseCap312 = useCap312,
                        Carrier = transport,
                        LookName = useLook ? "www.example.test" : null,
                        HandshakeTimeout = TimeSpan.FromSeconds(10),
                    }, ct: ct);
            }
            catch (Exception ex) when (ex is TimeoutException or SocketException or IOException or InvalidOperationException)
            {
                last = ex;
                await Task.Delay(100, ct);
            }
        }
        throw new TimeoutException($"could not connect to the relay within 45 seconds: {last?.Message}");
    }

    private static async Task ObserveStoppedAsync(Task<int> task)
    {
        try
        {
            Assert.Equal(0, await task.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException("relay did not stop within 20 seconds after cancellation");
        }
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private sealed class Cap312EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public Cap312EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (Exception) when (_cts.IsCancellationRequested) { return; }
                catch (ObjectDisposedException) { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        byte[] buffer = new byte[16 * 1024];
                        try
                        {
                            while (true)
                            {
                                int read = await stream.ReadAsync(buffer, _cts.Token);
                                if (read == 0) break;
                                await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch (Exception) { }
            _cts.Dispose();
        }
    }
}

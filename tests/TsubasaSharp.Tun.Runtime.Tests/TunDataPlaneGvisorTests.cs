using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;
using TsubasaSharp.TcpStack;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneGvisorTests
{
    private static readonly IpAddress V6Server = IpAddress.Parse("2001:db8::10");
    private static readonly IpAddress V6Client = IpAddress.Parse("fd00::2");

    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        Assert.Empty(result.Diagnostics);
        return result.Engine!;
    }

    private static TunDataPlaneOptions CreateOptions(FakeTunDevice device, IDirectTcpConnector connector, TunPipelineOptions? pipelineOptions = null) => new()
    {
        Device = device,
        RuleEngine = CompileRules("RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve\nRULE IP-CIDR6,2001:db8::/32,DIRECT,no-resolve\nRULE MATCH,REJECT"),
        DirectTcpConnector = connector,
        EnableDirectUdpTransport = false,
        PipelineOptions = pipelineOptions,
        GvisorNetstack = new GvisorNetstackOptions { Mtu = 1400 },
    };

    [Fact]
    public async Task GvisorNetstack_Ipv4TcpRoundTrip_ThroughRealHelper()
    {
        const int clientPort = 41000;
        const int destinationPort = 443;
        byte[] request = Encoding.UTF8.GetBytes("hello through the gVisor netstack helper");
        var device = new FakeTunDevice();
        await using LoopbackTcpEchoServer echo = new();
        var protector = new DelegateSocketProtector(static _ => { });
        var connector = new RedirectingDirectTcpConnector(new ProtectedDirectTcpConnector(protector), echo.Port);
        var options = CreateOptions(device, connector);
        await using var plane = new TunDataPlane(options);
        Assert.Null(GvisorHelperLocator.Resolve(Path.Combine(Path.GetTempPath(), "tsubasa-no-such-dir", "gvisor-helper.exe")));
        await plane.StartAsync();

        (uint clientNext, uint serverNext) = await TestWire.CompleteHandshakeAsync(device, clientPort, Packets.Server, destinationPort);
        await TestWait.UntilAsync(() => plane.TcpHandler.Counters.GetSnapshot().DirectConnected == 1, "the gVisor flow bridge to reach the direct connector");
        Assert.Single(connector.Requested);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.10"), destinationPort), connector.Requested[0]);

        device.Enqueue(Packets.Tcp(Packets.Client, clientPort, Packets.Server, destinationPort, TcpFlags.Psh | TcpFlags.Ack, clientNext, serverNext, request));
        byte[] echoed = await TestWire.ReadTcpPayloadAsync(device, destinationPort, clientPort, request.Length);
        Assert.Equal(request, echoed);
        Assert.True(echo.Accepted >= 1);

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(0, state.CleanupFailures);
        Assert.Null(plane.LastRunError);
        Assert.Equal(1, state.TcpFlow.Handled);
        Assert.Equal(1, state.TcpFlow.DirectConnected);
        Assert.Equal(0, state.TcpFlow.DirectFailed);
        Assert.Equal(0, state.TcpFlow.ProxyAttempts);
        Assert.Equal(0, state.TcpTerminator.AcceptedConnections);
        Assert.True(state.Pipeline.TcpDelegated >= 1);
        Assert.True(state.Pipeline.PacketsOut > 0);

        device.Close();
        await plane.Completion.WithTimeout(what: "gVisor data plane completion after device close");
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(device.Disposed);
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(0, state.CleanupFailures);
    }

    [Fact]
    public async Task GvisorNetstack_Ipv6TcpRoundTrip_WhenIpv6Allowed()
    {
        const int clientPort = 42000;
        const int destinationPort = 8443;
        byte[] request = Encoding.UTF8.GetBytes("ipv6 through gVisor");
        var device = new FakeTunDevice();
        await using LoopbackTcpEchoServer echo = new();
        var protector = new DelegateSocketProtector(static _ => { });
        var connector = new RedirectingDirectTcpConnector(new ProtectedDirectTcpConnector(protector), echo.Port);
        var options = CreateOptions(device, connector, new TunPipelineOptions { AllowIpv6 = true });
        await using var plane = new TunDataPlane(options);
        await plane.StartAsync();

        device.Enqueue(IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, clientPort, V6Server, destinationPort, 1000, 0, TcpFlags.Syn));
        TcpObservation synAck = await TestWire.ReadTcpAsync(device, observation =>
            observation.Ip.Version == IpVersion.IPv6
            && observation.Tcp.SourcePort == destinationPort
            && observation.Tcp.DestinationPort == clientPort
            && (observation.Tcp.Flags & (TcpFlags.Syn | TcpFlags.Ack)) == (TcpFlags.Syn | TcpFlags.Ack));
        Assert.Equal(1001u, synAck.Tcp.AcknowledgmentNumber);
        uint clientNext = 1001;
        uint serverNext = synAck.Tcp.SequenceNumber + 1;
        device.Enqueue(IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, clientPort, V6Server, destinationPort, clientNext, serverNext, TcpFlags.Ack));

        await TestWait.UntilAsync(() => plane.TcpHandler.Counters.GetSnapshot().DirectConnected == 1, "the IPv6 gVisor flow to reach the direct connector");
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2001:db8::10"), destinationPort), Assert.Single(connector.Requested));

        device.Enqueue(IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, clientPort, V6Server, destinationPort, clientNext, serverNext, TcpFlags.Psh | TcpFlags.Ack, payload: request));
        byte[] echoed = await TestWire.ReadTcpPayloadAsync(device, destinationPort, clientPort, request.Length);
        Assert.Equal(request, echoed);

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(0, state.CleanupFailures);
        Assert.Equal(1, state.TcpFlow.DirectConnected);
        Assert.Equal(0, state.TcpFlow.InvalidFlows);
        Assert.Equal(0, state.TcpTerminator.AcceptedConnections);
        Assert.Equal(0, state.Pipeline.Ipv6Disabled);
        Assert.True(state.Pipeline.TcpDelegated >= 1);

        device.Close();
        await plane.Completion.WithTimeout(what: "IPv6 gVisor data plane completion");
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    [Fact]
    public async Task GvisorPath_Ipv6Disabled_DropsIpv6WithoutStartingAFlow()
    {
        var device = new FakeTunDevice();
        await using LoopbackTcpEchoServer echo = new();
        var protector = new DelegateSocketProtector(static _ => { });
        var connector = new RedirectingDirectTcpConnector(new ProtectedDirectTcpConnector(protector), echo.Port);
        await using var plane = new TunDataPlane(CreateOptions(device, connector, new TunPipelineOptions { AllowIpv6 = false }));
        await plane.StartAsync();

        byte[] v6Syn = IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, 43000, V6Server, 443, 7, 0, TcpFlags.Syn);
        Assert.True(plane.Pipeline.TryAcceptExternalTcp(v6Syn));
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.Pipeline.Ipv6Disabled);
        Assert.Equal(0, state.Pipeline.TcpDelegated);
        Assert.Equal(0, state.TcpFlow.Handled);
        Assert.Empty(connector.Requested);

        device.Close();
        await plane.Completion.WithTimeout(what: "gVisor plane completion");
    }

    [Fact]
    public async Task FlowBridge_RejectsWrongToken_AndInvokesHandlerForAuthenticatedFlow()
    {
        var handler = new RecordingTcpHandler();
        await using var bridge = new GvisorTcpBridge(handler);

        using (var wrong = new TcpClient())
        {
            await wrong.ConnectAsync(bridge.EndPoint);
            NetworkStream stream = wrong.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("0000 TCP 10.0.0.2 40000 203.0.113.10 443\n"));
            string? response = await ReadLineAsync(stream);
            Assert.Equal("ERR malformed\n", response);
            Assert.Null(handler.Context);
        }

        using var right = new TcpClient();
        await right.ConnectAsync(bridge.EndPoint);
        NetworkStream accepted = right.GetStream();
        await accepted.WriteAsync(Encoding.UTF8.GetBytes($"{bridge.Token} TCP 10.0.0.2 40000 203.0.113.10 443\n"));
        string? verdict = await ReadLineAsync(accepted);
        Assert.Equal("OK\n", verdict);
        await TestWait.UntilAsync(() => handler.Context is not null, "the flow bridge to invoke the handler");
        TcpFlowContext context = handler.Context!;
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.2"), 40000), context.Source);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.10"), 443), context.Destination);
        Assert.Equal(1, context.FlowId);
    }

    [Fact]
    public void MissingGvisorHelper_FailsWithUnavailableError()
    {
        string missing = Path.Combine(Path.GetTempPath(), "tsubasa-missing-helper", Guid.NewGuid().ToString("N"), "gvisor-helper.exe");
        GvisorHelperUnavailableException error = Assert.Throws<GvisorHelperUnavailableException>(() => GvisorHelperLocator.ResolveRequired(missing));
        Assert.Contains(missing, error.Message);

        var options = new TunDataPlaneOptions
        {
            Device = new FakeTunDevice(),
            RuleEngine = CompileRules("RULE MATCH,DIRECT"),
            EnableDirectUdpTransport = false,
            GvisorNetstack = new GvisorNetstackOptions { HelperPath = missing },
        };
        Assert.Throws<GvisorHelperUnavailableException>(() => new TunDataPlane(options));
    }

    [Fact]
    public void GvisorOptions_ValidateMtuRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunDataPlane(new TunDataPlaneOptions
        {
            Device = new FakeTunDevice(),
            RuleEngine = CompileRules("RULE MATCH,DIRECT"),
            GvisorNetstack = new GvisorNetstackOptions { Mtu = 575 },
        }));
    }

    private static async Task<string?> ReadLineAsync(NetworkStream stream)
    {
        var bytes = new List<byte>();
        byte[] one = new byte[1];
        while (bytes.Count < 256)
        {
            int n = await stream.ReadAsync(one.AsMemory(), new CancellationTokenSource(5000).Token);
            if (n == 0) return null;
            bytes.Add(one[0]);
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(bytes.ToArray());
        }
        return null;
    }

    private sealed class RecordingTcpHandler : ITcpConnectionHandler
    {
        private TcpFlowContext? _context;
        public TcpFlowContext? Context => Volatile.Read(ref _context);

        public ValueTask<Stream> HandleAsync(TcpFlowContext context, CancellationToken cancellationToken)
        {
            Volatile.Write(ref _context, context);
            return ValueTask.FromResult<Stream>(Stream.Null);
        }
    }
}

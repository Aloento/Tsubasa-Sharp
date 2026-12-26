using System.Collections.Concurrent;
using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.TcpStack;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>Configuration for the userspace Layer 3 VPN forwarding adapter.</summary>
public sealed class L3VpnUserspaceForwarderOptions
{
    /// <summary>Explicit destination allowlist. Empty or null options are rejected.</summary>
    public IReadOnlyList<L3VpnCidr> AllowedNetworks { get; init; } = [];
    /// <summary>Maximum accepted IP packet length (576..65575). Defaults to <see cref="L3VpnProtocol.MaxPacketBytes"/>.</summary>
    public int MaxPacketBytes { get; init; } = L3VpnProtocol.MaxPacketBytes;
    public UdpNatOptions Nat { get; init; } = new();
    public DirectUdpTransportOptions Udp { get; init; } = new();
    public VpnHoodTcpTerminatorOptions Tcp { get; init; } = new();

    internal void Validate()
    {
        if (AllowedNetworks is null || AllowedNetworks.Count == 0) throw new ArgumentException("At least one destination network must be allowlisted.", nameof(AllowedNetworks));
        foreach (L3VpnCidr cidr in AllowedNetworks) ArgumentNullException.ThrowIfNull(cidr, nameof(AllowedNetworks));
        if (MaxPacketBytes < L3VpnProtocol.MinPacketBytes || MaxPacketBytes > IpPacketCodec.MaxPacketLength)
            throw new ArgumentOutOfRangeException(nameof(MaxPacketBytes), $"MaxPacketBytes must be in {L3VpnProtocol.MinPacketBytes}..{IpPacketCodec.MaxPacketLength}.");
        ArgumentNullException.ThrowIfNull(Nat);
        ArgumentNullException.ThrowIfNull(Udp);
        ArgumentNullException.ThrowIfNull(Tcp);
    }
}

/// <summary>
/// Userspace packet forwarder for an <see cref="L3VpnGateway"/>: reuses the managed UDP NAT and
/// userspace TCP terminator to reach destinations in an explicit allowlist and routes replies back
/// to the owning session by destination address. It applies the allowlist again at this boundary.
/// <para>
/// Fragmented IP packets are accepted by the gateway framing but are not reassembled here and are
/// dropped by the managed pipeline. ICMP echo requests are answered by the gateway for its local
/// addresses; other ICMP is not translated by this userspace adapter. Both are counted, not crashes.
/// </para>
/// </summary>
public sealed class L3VpnUserspaceForwarder : IL3VpnPacketForwarder, IAsyncDisposable
{
    private readonly L3VpnCidr[] _allowed;
    private readonly ConcurrentDictionary<IPAddress, IL3VpnReturnPath> _returnPaths = new();
    private readonly AllowlistRouter _router;
    private readonly ReturnPathDevice _device;
    private readonly TunTcpFlowHandler _tcpHandler;
    private readonly VpnHoodTcpTerminator _terminator;
    private readonly TunPipeline _pipeline;
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _natTask;
    private int _disposed;
    private long _malformed;
    private long _droppedDisallowed;
    private long _unroutableReplies;
    private long _returnRejected;

    public L3VpnUserspaceForwarder(L3VpnUserspaceForwarderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _allowed = options.AllowedNetworks.ToArray();
        _router = new AllowlistRouter(_allowed);
        _device = new ReturnPathDevice(this);
        var udp = new DirectUdpDatagramTransport(options.Udp);
        _tcpHandler = new TunTcpFlowHandler(
            _router,
            fakeIpLookup: null,
            directConnector: new ProtectedDirectTcpConnector(),
            proxyConnector: null,
            counters: null,
            allowProtectedDestinations: true);
        VpnHoodTcpTerminator? terminator = null;
        TunPipeline? pipeline = null;
        try
        {
            terminator = new VpnHoodTcpTerminator(_tcpHandler, options.Tcp);
            var pipelineOptions = new TunPipelineOptions
            {
                MaxPacketLength = options.MaxPacketBytes,
                AllowIpv6 = true,
                InterceptDns = false,
                AllowProtectedDestinations = true,
                Nat = options.Nat,
            };
            pipeline = new TunPipeline(
                _device,
                _router,
                pipelineOptions,
                dnsInterceptor: null,
                directTransport: udp,
                proxyTransport: null,
                tcpTerminator: terminator);
            terminator.AttachSink(pipeline);
        }
        catch
        {
            if (terminator is not null)
            {
                try { terminator.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
            }
            if (pipeline is not null)
            {
                try { pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
            }
            else
            {
                try { udp.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
            }
            throw;
        }
        _terminator = terminator;
        _pipeline = pipeline;
        _natTask = _pipeline.RunNatAsync(_stop.Token).AsTask();
    }

    /// <summary>Snapshot of the managed pipeline counters (UDP NAT, TCP terminator replies, drops).</summary>
    public PipelineSnapshot GetSnapshot() => _pipeline.Counters.GetSnapshot();

    /// <summary>Snapshot of the userspace TCP flow handler counters.</summary>
    public TunTcpFlowSnapshot GetTcpSnapshot() => _tcpHandler.Counters.GetSnapshot();

    public long MalformedPackets => Interlocked.Read(ref _malformed);
    public long DisallowedPackets => Interlocked.Read(ref _droppedDisallowed);
    public long UnroutableReplies => Interlocked.Read(ref _unroutableReplies);
    public long RejectedReplies => Interlocked.Read(ref _returnRejected);

    public async ValueTask ForwardAsync(ReadOnlyMemory<byte> packet, IL3VpnReturnPath returnPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(returnPath);
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out _))
        {
            Interlocked.Increment(ref _malformed);
            return;
        }
        bool allowed = false;
        foreach (L3VpnCidr cidr in _allowed)
        {
            if (cidr.Contains(parsed.Destination)) { allowed = true; break; }
        }
        if (!allowed)
        {
            Interlocked.Increment(ref _droppedDisallowed);
            return;
        }

        // Closed sessions may otherwise leave address entries behind across reconnects. Prune them
        // when new traffic arrives so the mapping stays bounded by live sessions.
        foreach (KeyValuePair<IPAddress, IL3VpnReturnPath> entry in _returnPaths)
            if (!entry.Value.IsAccepting) _returnPaths.TryRemove(entry);
        _returnPaths[returnPath.IPv4Address] = returnPath;
        if (returnPath.IPv6Address is not null) _returnPaths[returnPath.IPv6Address] = returnPath;

        await _inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            await _pipeline.ProcessPacketAsync(packet, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0) { }
        finally
        {
            _inputGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        using var ignored = _stop;
        try { await _stop.CancelAsync().ConfigureAwait(false); } catch (Exception) { }
        if (_natTask is not null)
        {
            try { await _natTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }
        try { await _terminator.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        try { await _pipeline.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        _returnPaths.Clear();
    }

    private sealed class AllowlistRouter : IFlowRouter
    {
        private readonly L3VpnCidr[] _allowed;

        public AllowlistRouter(L3VpnCidr[] allowed) => _allowed = allowed;

        public FlowDecision Decide(FlowKey flow, string? domain)
        {
            IPAddress address = new(flow.DestinationAddress.GetAddressBytes());
            foreach (L3VpnCidr cidr in _allowed)
                if (cidr.Contains(address)) return FlowDecision.Direct("l3-vpn-allowlist");
            return FlowDecision.Reject("l3-vpn-allowlist");
        }
    }

    private sealed class ReturnPathDevice : ITunDevice
    {
        private readonly L3VpnUserspaceForwarder _owner;

        public ReturnPathDevice(L3VpnUserspaceForwarder owner) => _owner = owner;

        public ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(0);

        public async ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _owner._disposed) != 0) return;
            if (!L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out _))
            {
                Interlocked.Increment(ref _owner._unroutableReplies);
                return;
            }
            if (!_owner._returnPaths.TryGetValue(parsed.Destination, out IL3VpnReturnPath? path))
            {
                Interlocked.Increment(ref _owner._unroutableReplies);
                return;
            }
            if (!await path.TrySendPacketAsync(packet, cancellationToken).ConfigureAwait(false))
            {
                if (!path.IsAccepting && _owner._returnPaths.TryGetValue(parsed.Destination, out IL3VpnReturnPath? current) && ReferenceEquals(current, path))
                    _owner._returnPaths.TryRemove(new KeyValuePair<IPAddress, IL3VpnReturnPath>(parsed.Destination, path));
                Interlocked.Increment(ref _owner._returnRejected);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

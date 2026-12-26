using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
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

    /// <summary>
    /// Client overlay networks. Destinations inside these ranges are never dialed through host sockets,
    /// which prevents a gateway that shares the host with another TUN from looping traffic back into it.
    /// </summary>
    public IReadOnlyList<L3VpnCidr> ClientNetworks { get; init; } = [];

    /// <summary>Gateway-owned local addresses (for example the tunnel peer used as the DNS sink).</summary>
    public IReadOnlyList<IPAddress> LocalAddresses { get; init; } = [];

    /// <summary>
    /// Upstream recursive resolvers for the in-tunnel DNS sink. Null disables the sink (UDP/53 and TCP/53
    /// toward gateway-local addresses then receive ICMP port unreachable). Non-null requires at least one address.
    /// </summary>
    public IReadOnlyList<IPAddress>? DnsUpstream { get; init; }
    public TimeSpan DnsTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Lifetime of incomplete fragment assemblies before they are evicted and counted as dropped.</summary>
    public TimeSpan ReassemblyLifetime { get; init; } = TimeSpan.FromSeconds(L3VpnReassembler.DefaultLifetimeSeconds);
    public int MaxReassemblyDatagrams { get; init; } = L3VpnReassembler.DefaultMaxDatagrams;
    public int MaxFragmentsPerDatagram { get; init; } = L3VpnReassembler.DefaultMaxFragmentsPerDatagram;

    internal void Validate()
    {
        if (AllowedNetworks is null || AllowedNetworks.Count == 0) throw new ArgumentException("At least one destination network must be allowlisted.", nameof(AllowedNetworks));
        foreach (L3VpnCidr cidr in AllowedNetworks) ArgumentNullException.ThrowIfNull(cidr, nameof(AllowedNetworks));
        if (MaxPacketBytes < L3VpnProtocol.MinPacketBytes || MaxPacketBytes > IpPacketCodec.MaxPacketLength)
            throw new ArgumentOutOfRangeException(nameof(MaxPacketBytes), $"MaxPacketBytes must be in {L3VpnProtocol.MinPacketBytes}..{IpPacketCodec.MaxPacketLength}.");
        ArgumentNullException.ThrowIfNull(Nat);
        ArgumentNullException.ThrowIfNull(Udp);
        ArgumentNullException.ThrowIfNull(Tcp);
        if (ClientNetworks is null) throw new ArgumentException("ClientNetworks must not be null.", nameof(ClientNetworks));
        foreach (L3VpnCidr cidr in ClientNetworks) ArgumentNullException.ThrowIfNull(cidr, nameof(ClientNetworks));
        if (LocalAddresses is null) throw new ArgumentException("LocalAddresses must not be null.", nameof(LocalAddresses));
        foreach (IPAddress address in LocalAddresses)
        {
            ArgumentNullException.ThrowIfNull(address, nameof(LocalAddresses));
            if (!L3VpnPacketCodec.IsUnicast(address))
                throw new ArgumentException("LocalAddresses must be unicast IPv4 or IPv6 addresses.", nameof(LocalAddresses));
        }
        if (DnsUpstream is not null)
            new L3VpnDnsSinkOptions { UpstreamServers = DnsUpstream, Timeout = DnsTimeout }.Validate();
        if (ReassemblyLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ReassemblyLifetime));
        if (MaxReassemblyDatagrams < 1) throw new ArgumentOutOfRangeException(nameof(MaxReassemblyDatagrams));
        if (MaxFragmentsPerDatagram < 1) throw new ArgumentOutOfRangeException(nameof(MaxFragmentsPerDatagram));
    }
}

/// <summary>
/// Userspace packet forwarder for an <see cref="L3VpnGateway"/>: reuses the managed UDP NAT and
/// userspace TCP terminator to reach destinations in an explicit allowlist and routes replies back
/// to the owning session by destination address. It applies the allowlist again at this boundary.
/// <para>
/// Bounded IPv4/IPv6 fragment reassembly runs before protocol handling. TCP is terminated by the
/// userspace terminator, UDP is NATed through an upstream socket, and ICMP echo requests for gateway
/// addresses are answered by the gateway. This adapter additionally synthesizes protocol unreachable,
/// port unreachable (gateway-local TCP/UDP), destination unreachable (UDP transport failure) and
/// administratively prohibited (blocked local/overlay destinations) ICMP errors; it never forwards
/// arbitrary ICMP payloads. TCP is never forwarded raw and no kernel IP forwarding is involved.
/// </para>
/// </summary>
public sealed class L3VpnUserspaceForwarder : IL3VpnPacketForwarder, IAsyncDisposable
{
    private static readonly L3VpnCidr[] AlwaysBlocked =
    [
        L3VpnCidr.Parse("127.0.0.0/8"),
        L3VpnCidr.Parse("169.254.0.0/16"),
        L3VpnCidr.Parse("0.0.0.0/8"),
        L3VpnCidr.Parse("240.0.0.0/4"),
        L3VpnCidr.Parse("::1/128"),
        L3VpnCidr.Parse("fe80::/10"),
        L3VpnCidr.Parse("ff00::/8"),
    ];

    private readonly L3VpnCidr[] _allowed;
    private readonly L3VpnCidr[] _clientNetworks;
    private readonly HashSet<IPAddress> _localAddresses;
    private readonly L3VpnDnsSink? _dnsSink;
    private readonly L3VpnReassembler _reassembler;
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
    private long _blockedLocally;
    private long _icmpErrorsSent;
    private long _icmpDropped;
    private long _reassemblyDropped;

    public L3VpnUserspaceForwarder(L3VpnUserspaceForwarderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _allowed = options.AllowedNetworks.ToArray();
        _clientNetworks = options.ClientNetworks.ToArray();
        _localAddresses = new HashSet<IPAddress>(options.LocalAddresses);
        _router = new AllowlistRouter(_allowed);
        _device = new ReturnPathDevice(this);
        _reassembler = new L3VpnReassembler(options.MaxPacketBytes, options.MaxReassemblyDatagrams, options.MaxFragmentsPerDatagram, options.ReassemblyLifetime);
        if (options.DnsUpstream is not null)
            _dnsSink = new L3VpnDnsSink(new L3VpnDnsSinkOptions { UpstreamServers = options.DnsUpstream, Timeout = options.DnsTimeout });
        var udp = new DirectUdpDatagramTransport(options.Udp);
        IDirectTcpConnector directConnector = new ProtectedDirectTcpConnector();
        if (_dnsSink is not null)
            directConnector = new L3VpnDnsTcpConnector(_dnsSink, directConnector);
        _tcpHandler = new TunTcpFlowHandler(
            _router,
            fakeIpLookup: null,
            directConnector: directConnector,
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
                InterceptDns = _dnsSink is not null,
                AllowProtectedDestinations = true,
                Nat = options.Nat,
            };
            pipeline = new TunPipeline(
                _device,
                _router,
                pipelineOptions,
                dnsInterceptor: _dnsSink,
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
            if (_dnsSink is not null)
            {
                try { _dnsSink.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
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

    /// <summary>Snapshot of fragment reassembly counters.</summary>
    public L3VpnReassemblySnapshot GetReassemblySnapshot() => _reassembler.GetSnapshot();

    /// <summary>Snapshot of the in-tunnel DNS sink, or null when no DNS upstream was configured.</summary>
    public L3VpnDnsSinkSnapshot? GetDnsSnapshot() => _dnsSink?.GetSnapshot();

    public long MalformedPackets => Interlocked.Read(ref _malformed);
    public long DisallowedPackets => Interlocked.Read(ref _droppedDisallowed);
    public long UnroutableReplies => Interlocked.Read(ref _unroutableReplies);
    public long RejectedReplies => Interlocked.Read(ref _returnRejected);
    /// <summary>Packets for server-local, link-local or client-overlay destinations refused before any host socket is opened.</summary>
    public long BlockedPackets => Interlocked.Read(ref _blockedLocally);
    /// <summary>ICMP error messages successfully handed to a return path.</summary>
    public long IcmpErrorsSent => Interlocked.Read(ref _icmpErrorsSent);
    /// <summary>ICMP messages that are neither gateway echo requests nor synthesizable errors (dropped).</summary>
    public long IcmpDroppedPackets => Interlocked.Read(ref _icmpDropped);
    public long ReassemblyDroppedPackets => Interlocked.Read(ref _reassemblyDropped);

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

        if (parsed.IsFragmented)
        {
            L3VpnReassemblyResult result = _reassembler.Process(packet, parsed);
            if (result.Status == L3VpnReassemblyStatus.Pending) return;
            if (result.Status != L3VpnReassemblyStatus.Completed || result.Packet is null)
            {
                Interlocked.Increment(ref _reassemblyDropped);
                return;
            }
            packet = result.Packet;
            if (!L3VpnPacketCodec.TryParse(packet.Span, out parsed, out _))
            {
                Interlocked.Increment(ref _malformed);
                return;
            }
        }

        // Closed sessions may otherwise leave address entries behind across reconnects. Prune them
        // when new traffic arrives so the mapping stays bounded by live sessions.
        foreach (KeyValuePair<IPAddress, IL3VpnReturnPath> entry in _returnPaths)
            if (!entry.Value.IsAccepting) _returnPaths.TryRemove(entry);
        _returnPaths[returnPath.IPv4Address] = returnPath;
        if (returnPath.IPv6Address is not null) _returnPaths[returnPath.IPv6Address] = returnPath;

        if (IsBlockedDestination(parsed.Destination))
        {
            Interlocked.Increment(ref _blockedLocally);
            await TrySendIcmpErrorAsync(packet, parsed, L3VpnIcmpErrorKind.AdministrativelyProhibited, returnPath, cancellationToken).ConfigureAwait(false);
            return;
        }

        bool icmp = IsIcmpProtocol(parsed);
        if (!icmp && parsed.Protocol != 6 && parsed.Protocol != 17)
        {
            // No raw protocol forwarding exists in the userspace adapter. Tell the sender instead of
            // silently black-holing the packet; never respond to an ICMP error.
            await TrySendIcmpErrorAsync(packet, parsed, L3VpnIcmpErrorKind.ProtocolUnreachable, returnPath, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (icmp)
        {
            // Gateway-local echo requests never reach the forwarder. All other ICMP (errors, other
            // queries, echo to non-local destinations) is not forwarded raw and is counted as dropped.
            Interlocked.Increment(ref _icmpDropped);
            return;
        }

        if (_localAddresses.Contains(parsed.Destination))
        {
            bool dnsPort = TryGetTransportPort(parsed, packet.Span, out int port) && port == 53;
            if (!(dnsPort && _dnsSink is not null))
            {
                await TrySendIcmpErrorAsync(packet, parsed, L3VpnIcmpErrorKind.PortUnreachable, returnPath, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await _inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            PipelineSnapshot before = _pipeline.Counters.GetSnapshot();
            await _pipeline.ProcessPacketAsync(packet, cancellationToken).ConfigureAwait(false);
            PipelineSnapshot after = _pipeline.Counters.GetSnapshot();
            bool transportFailure = after.TransportFailed > before.TransportFailed || after.NoTransport > before.NoTransport;
            bool rejected = after.RouteRejected > before.RouteRejected || after.Protected > before.Protected;
            if (transportFailure)
                await TrySendIcmpErrorAsync(packet, parsed, L3VpnIcmpErrorKind.DestinationUnreachable, returnPath, cancellationToken).ConfigureAwait(false);
            else if (rejected)
                await TrySendIcmpErrorAsync(packet, parsed, L3VpnIcmpErrorKind.AdministrativelyProhibited, returnPath, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0) { }
        finally
        {
            _inputGate.Release();
        }
    }

    private static bool IsIcmpProtocol(in L3VpnPacket parsed) =>
        parsed.AddressFamily == AddressFamily.InterNetwork ? parsed.Protocol == 1 : parsed.Protocol == 58;

    private static bool TryGetTransportPort(in L3VpnPacket parsed, ReadOnlySpan<byte> packet, out int port)
    {
        port = 0;
        if (parsed.TransportLength < 4) return false;
        int offset = parsed.TransportOffset;
        if (offset + 4 > packet.Length) return false;
        port = (packet[offset + 2] << 8) | packet[offset + 3];
        return true;
    }

    private bool IsBlockedDestination(IPAddress destination)
    {
        foreach (L3VpnCidr cidr in _clientNetworks)
            if (cidr.Contains(destination)) return true;
        // Broad allowlists such as 0.0.0.0/0 or ::/0 (the gateway defaults) must never expose
        // server-local, link-local or overlay destinations. An explicitly narrow allowlist entry
        // for the destination network is treated as administrator intent and is honoured.
        foreach (L3VpnCidr blocked in AlwaysBlocked)
        {
            if (!blocked.Contains(destination)) continue;
            bool explicitlyAllowed = false;
            foreach (L3VpnCidr allowed in _allowed)
            {
                if (allowed.PrefixLength > 0 && allowed.Contains(destination))
                {
                    explicitlyAllowed = true;
                    break;
                }
            }
            if (!explicitlyAllowed) return true;
        }
        return false;
    }

    private async ValueTask TrySendIcmpErrorAsync(
        ReadOnlyMemory<byte> packet,
        L3VpnPacket parsed,
        L3VpnIcmpErrorKind kind,
        IL3VpnReturnPath returnPath,
        CancellationToken cancellationToken)
    {
        if (!L3VpnPacketCodec.TryCreateIcmpError(packet.Span, kind, out byte[] reply)) return;
        try
        {
            if (await returnPath.TrySendPacketAsync(reply, cancellationToken).ConfigureAwait(false))
                Interlocked.Increment(ref _icmpErrorsSent);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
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
        if (_dnsSink is not null)
        {
            try { await _dnsSink.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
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

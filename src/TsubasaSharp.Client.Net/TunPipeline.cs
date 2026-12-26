using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

/// <summary>
/// Platform-independent TUN packet pipeline: parse → IPv6 gate / fragment gate → protected
/// destination gate → UDP DNS interception → UDP NAT/routing or TCP termination boundary.
/// Malformed or unsupported packets are dropped with a counted reason and never escape as
/// exceptions; transport and router failures are likewise caught and counted (fail closed).
/// <para>One packet is processed at a time and replies are serialized by an async write lock.</para>
/// </summary>
public sealed class TunPipeline : ITcpPacketSink
{
    private readonly ITunDevice _device;
    private readonly IFlowRouter _router;
    private readonly TunPipelineOptions _options;
    private readonly IDnsInterceptor? _dns;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _readBuffer;
    private readonly object _lifecycleGate = new();
    private ITcpTerminator? _tcpTerminator;
    private CancellationTokenSource? _runCts;
    private Task? _runCompletion;
    private bool _runStarted;
    private int _disposed;

    /// <param name="device">Platform TUN adapter (the pipeline takes ownership and disposes it).</param>
    /// <param name="router">Flow router deciding Direct / Proxy / Reject for UDP flows.</param>
    /// <param name="options">Pipeline options; defaults are safe (IPv6 off, checksums verified).</param>
    /// <param name="dnsInterceptor">Hook for UDP port 53. If null, DNS is dropped (DnsUnavailable) unless interception is disabled.</param>
    /// <param name="directTransport">Protected direct UDP transport (owned by the pipeline; may be null).</param>
    /// <param name="proxyTransport">Proxy UDP transport (owned by the pipeline; may be null, in which case Proxy flows fail closed).</param>
    /// <param name="tcpTerminator">TCP termination adapter (may be set later via <see cref="TcpTerminator"/>).</param>
    /// <param name="clock">Monotonic clock for NAT expiry; defaults to <see cref="SystemClock"/>.</param>
    public TunPipeline(
        ITunDevice device,
        IFlowRouter router,
        TunPipelineOptions? options = null,
        IDnsInterceptor? dnsInterceptor = null,
        IDatagramTransport? directTransport = null,
        IDatagramTransport? proxyTransport = null,
        ITcpTerminator? tcpTerminator = null,
        IClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(router);
        options ??= new TunPipelineOptions();
        options.Validate();

        _device = device;
        _router = router;
        _options = options;
        _dns = dnsInterceptor;
        _tcpTerminator = tcpTerminator;
        _readBuffer = new byte[options.MaxPacketLength];
        Counters = new TunPipelineCounters();
        Nat = new UdpNat(options.Nat, this, directTransport, proxyTransport, clock);
    }

    public TunPipelineOptions Options => _options;
    public TunPipelineCounters Counters { get; }
    public UdpNat Nat { get; }

    /// <summary>TCP termination adapter. May be assigned before start; null drops TCP as TcpUnavailable.</summary>
    public ITcpTerminator? TcpTerminator
    {
        get => Volatile.Read(ref _tcpTerminator);
        set => Volatile.Write(ref _tcpTerminator, value);
    }

    /// <summary>
    /// Runs the read loop until the device returns 0 (closed) or cancellation is requested.
    /// Runs NAT receive pumps concurrently and stops them before completing. May be called once.
    /// Cancellation completes normally (no exception).
    /// </summary>
    public ValueTask RunAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource linked;
        Task completion;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_runStarted) throw new InvalidOperationException("TunPipeline.RunAsync may only be called once.");
            _runStarted = true;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _runCts = linked;
            completion = RunLoopAsync(linked);
            _runCompletion = completion;
        }
        return new ValueTask(completion);
    }

    private async Task RunLoopAsync(CancellationTokenSource linked)
    {
        CancellationToken cancellationToken = linked.Token;
        Task natTask = Nat.RunAsync(cancellationToken);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int count;
                try
                {
                    count = await _device.ReadPacketAsync(_readBuffer, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    Counters.RecordDeviceReadError();
                    break;
                }

                if (count == 0) break;
                if (count < 0 || count > _readBuffer.Length)
                {
                    Counters.RecordDrop(DropReason.Malformed);
                    continue;
                }

                await ProcessPacketAsync(_readBuffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation is a normal stop condition.
        }
        finally
        {
            linked.Cancel();
            try
            {
                await natTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>
    /// Starts only the UDP NAT reply pumps and waits until cancellation. Used when an embedder
    /// owns device reads (the gVisor sidecar path): feed validated non-TCP packets to
    /// <see cref="ProcessPacketAsync"/> and TCP packets to the external terminator. May be called
    /// once and is mutually exclusive with <see cref="RunAsync"/>.
    /// </summary>
    public async ValueTask RunNatAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource linked;
        Task natTask;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_runStarted) throw new InvalidOperationException("TunPipeline.RunAsync may only be called once.");
            _runStarted = true;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _runCts = linked;
            natTask = Nat.RunAsync(linked.Token);
        }
        try
        {
            await natTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
        {
        }
        finally
        {
            try { linked.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Gatekeeper for the gVisor sidecar path: validates one packet read from the device and
    /// reports whether it is a TCP segment the external terminator must handle. Packets it returns
    /// false for must be passed to <see cref="ProcessPacketAsync"/> (which records the input
    /// counter). Parsing errors, IPv6-disabled, fragmented and protected-destination packets are
    /// consumed here, counted and dropped. Valid TCP segments are counted as delegated and never
    /// reach the in-process terminator.
    /// </summary>
    public bool TryAcceptExternalTcp(ReadOnlyMemory<byte> packet)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IpPacketCodec.TryParse(packet.Span, out var ip, out var error, _options.VerifyIpv4HeaderChecksum))
        {
            Counters.RecordPacketIn(packet.Length);
            Counters.RecordDrop(MapParseError(error));
            return true;
        }

        if (ip.Version == IpVersion.IPv6 && !_options.AllowIpv6)
        {
            Counters.RecordPacketIn(packet.Length);
            Counters.RecordDrop(DropReason.Ipv6Disabled);
            return true;
        }

        if (ip.IsFragmented)
        {
            Counters.RecordPacketIn(packet.Length);
            Counters.RecordDrop(DropReason.Fragmented);
            return true;
        }

        if (!_options.AllowProtectedDestinations && ProtectedDestination.IsProtected(ip.Destination))
        {
            Counters.RecordPacketIn(packet.Length);
            Counters.RecordDrop(DropReason.Protected);
            return true;
        }

        if (ip.Protocol != IpProtocol.Tcp)
            return false;

        Counters.RecordPacketIn(packet.Length);
        if (!TcpCodec.TryParse(packet.Span, ip, out _, out error, _options.VerifyTransportChecksums))
        {
            Counters.RecordDrop(MapParseError(error));
            return true;
        }

        Counters.RecordTcpDelegated();
        return true;
    }

    /// <summary>Records a device read failure for an embedder that drives device reads (gVisor path).</summary>
    public void RecordDeviceReadFailure() => Counters.RecordDeviceReadError();

    /// <summary>Records one malformed input packet for an embedder that drives device reads (gVisor path).</summary>
    public void RecordMalformedInput() => Counters.RecordDrop(DropReason.Malformed);

    /// <summary>
    /// Processes one inbound (from the application's point of view: outbound) IP packet. Intended
    /// for embedders/tests that drive packets themselves; do not call concurrently with
    /// <see cref="RunAsync"/>. Counters and any replies go through the device exactly as in the loop.
    /// </summary>
    public async ValueTask ProcessPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Counters.RecordPacketIn(packet.Length);

        if (!IpPacketCodec.TryParse(packet.Span, out var ip, out var error, _options.VerifyIpv4HeaderChecksum))
        {
            Counters.RecordDrop(MapParseError(error));
            return;
        }

        if (ip.Version == IpVersion.IPv6 && !_options.AllowIpv6)
        {
            Counters.RecordDrop(DropReason.Ipv6Disabled);
            return;
        }

        if (ip.IsFragmented)
        {
            Counters.RecordDrop(DropReason.Fragmented);
            return;
        }

        if (!_options.AllowProtectedDestinations && ProtectedDestination.IsProtected(ip.Destination))
        {
            Counters.RecordDrop(DropReason.Protected);
            return;
        }

        switch (ip.Protocol)
        {
            case IpProtocol.Udp:
                await ProcessUdpAsync(packet, ip, cancellationToken).ConfigureAwait(false);
                break;
            case IpProtocol.Tcp:
                await ProcessTcpAsync(packet, ip, cancellationToken).ConfigureAwait(false);
                break;
            case IpProtocol.Icmp:
            case IpProtocol.IcmpV6:
                Counters.RecordDrop(DropReason.Icmp);
                break;
            default:
                Counters.RecordDrop(DropReason.UnsupportedProtocol);
                break;
        }
    }

    private async ValueTask ProcessUdpAsync(ReadOnlyMemory<byte> packet, ParsedIpPacket ip, CancellationToken cancellationToken)
    {
        if (!UdpCodec.TryParse(packet.Span, ip, out var udp, out var error, _options.VerifyTransportChecksums))
        {
            Counters.RecordDrop(MapParseError(error));
            return;
        }

        if (udp.DestinationPort == 53 && _options.InterceptDns)
        {
            await ProcessDnsAsync(packet, ip, udp, cancellationToken).ConfigureAwait(false);
            return;
        }

        var flow = new FlowKey(ip.AddressFamily, ip.Protocol, ip.Source, udp.SourcePort, ip.Destination, udp.DestinationPort);
        FlowDecision decision;
        try
        {
            decision = _router.Decide(flow, null);
        }
        catch (Exception)
        {
            Counters.RecordDrop(DropReason.RouteRejected);
            return;
        }

        if (decision.Action == FlowAction.Reject)
        {
            Counters.RecordDrop(DropReason.RouteRejected);
            return;
        }

        var payload = packet.Slice(udp.PayloadOffset, udp.PayloadLength);
        var originalPacket = packet.Slice(0, ip.TotalLength);
        UdpNatSendStatus status;
        try
        {
            status = await Nat.SendAsync(flow, decision.Action, payload, originalPacket, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            Counters.RecordDrop(DropReason.TransportFailed);
            return;
        }

        switch (status)
        {
            case UdpNatSendStatus.Sent:
                Counters.RecordUdpForwarded();
                break;
            case UdpNatSendStatus.NoTransport:
                Counters.RecordDrop(DropReason.NoTransport);
                break;
            case UdpNatSendStatus.RouteRejected:
                Counters.RecordDrop(DropReason.RouteRejected);
                break;
            case UdpNatSendStatus.TableFull:
                Counters.RecordDrop(DropReason.NatTableFull);
                break;
            case UdpNatSendStatus.DatagramTooLarge:
                Counters.RecordDrop(DropReason.DatagramTooLarge);
                break;
            case UdpNatSendStatus.TransportFailed:
                Counters.RecordDrop(DropReason.TransportFailed);
                break;
            default:
                Counters.RecordDrop(DropReason.RouteRejected);
                break;
        }
    }

    private async ValueTask ProcessDnsAsync(ReadOnlyMemory<byte> packet, ParsedIpPacket ip, ParsedUdpDatagram udp, CancellationToken cancellationToken)
    {
        IDnsInterceptor? interceptor = _dns;
        if (interceptor is null)
        {
            Counters.RecordDrop(DropReason.DnsUnavailable);
            return;
        }

        var flow = new FlowKey(ip.AddressFamily, ip.Protocol, ip.Source, udp.SourcePort, ip.Destination, udp.DestinationPort);
        var query = new DnsInterceptRequest(flow, packet.Slice(udp.PayloadOffset, udp.PayloadLength));
        Counters.RecordDnsIntercepted();

        ReadOnlyMemory<byte>? response;
        try
        {
            response = await interceptor.InterceptAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            Counters.RecordDrop(DropReason.DnsFailed);
            return;
        }

        if (response is null) return;

        byte[] reply;
        try
        {
            reply = IpPacketWriter.BuildUdp(ip.Version, ip.Destination, udp.DestinationPort, ip.Source, udp.SourcePort, response.Value.Span, _options.ReplyHopLimit);
        }
        catch (Exception)
        {
            Counters.RecordDrop(DropReason.DnsFailed);
            return;
        }

        if (await TryWriteToTunAsync(reply, cancellationToken).ConfigureAwait(false))
        {
            Counters.RecordDnsReplied();
        }
    }

    private async ValueTask ProcessTcpAsync(ReadOnlyMemory<byte> packet, ParsedIpPacket ip, CancellationToken cancellationToken)
    {
        if (!TcpCodec.TryParse(packet.Span, ip, out var tcp, out var error, _options.VerifyTransportChecksums))
        {
            Counters.RecordDrop(MapParseError(error));
            return;
        }

        ITcpTerminator? terminator = TcpTerminator;
        if (terminator is null)
        {
            Counters.RecordDrop(DropReason.TcpUnavailable);
            return;
        }

        var info = new TcpPacketInfo(packet.Slice(0, ip.TotalLength), ip, tcp);
        TcpTerminationResult result;
        try
        {
            result = await terminator.HandlePacketAsync(info, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            Counters.RecordDrop(DropReason.TcpFailed);
            return;
        }

        Counters.RecordTcpDelegated();
        if (result.IsRejected)
        {
            Counters.RecordDrop(DropReason.TcpRejected);
            return;
        }

        for (int i = 0; i < result.Packets.Length; i++)
        {
            ReadOnlyMemory<byte> reply = result.Packets[i];
            if (reply.IsEmpty) continue;
            if (await TryWriteToTunAsync(reply, cancellationToken).ConfigureAwait(false))
            {
                Counters.RecordTcpReplyPacket();
            }
        }
    }

    private static DropReason MapParseError(PacketError error) => error switch
    {
        PacketError.BadHeaderChecksum or PacketError.BadTransportChecksum => DropReason.BadChecksum,
        PacketError.Fragmented => DropReason.Fragmented,
        _ => DropReason.Malformed,
    };

    /// <summary>
    /// Writes one packet to the TUN (ITcpPacketSink). Counts WriteFailed and rethrows when the
    /// device fails, except for caller-requested cancellation. Zero-length packets are passed
    /// through to the device unchanged.
    /// </summary>
    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
        => WriteCoreAsync(packet, cancellationToken);

    private async ValueTask WriteCoreAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await _device.WritePacketAsync(packet, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                Counters.RecordDrop(DropReason.WriteFailed);
                throw;
            }
            Counters.RecordPacketOut(packet.Length);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async ValueTask<bool> TryWriteToTunAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        try
        {
            await WriteCoreAsync(packet, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Stops the loop (if running), waits for it, then disposes the NAT (and its transports) and
    /// the device. Must not be called from inside a packet callback.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? runCts;
        Task? runCompletion;
        lock (_lifecycleGate)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            runCts = _runCts;
            runCompletion = _runCompletion;
        }

        if (runCts is not null)
        {
            try { runCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        try
        {
            if (runCompletion is not null) await runCompletion.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await Nat.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await _device.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    runCts?.Dispose();
                    _writeLock.Dispose();
                }
            }
        }
    }
}

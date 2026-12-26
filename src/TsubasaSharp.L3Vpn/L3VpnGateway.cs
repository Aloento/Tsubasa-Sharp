using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.L3Vpn;

/// <summary>
/// Address-owning Layer 3 VPN gateway over an already authenticated transport. A session performs its
/// TSLV/1 hello/ack on a control stream and exchanges raw IP packets either as stream frames (legacy,
/// test-only binding) or as whole datagrams through an <see cref="IL3VpnDatagramChannel"/>. It enforces
/// the client identity allowlist and uniqueness, destination allowlist, TTL decay, ICMP echo replies for
/// local addresses, and return-path ownership. It never dials or listens itself; an injected
/// <see cref="IL3VpnPacketForwarder"/> owns forwarding and return traffic.
/// </summary>
public sealed class L3VpnGateway : IAsyncDisposable
{
    private readonly L3VpnGatewayOptions _options;
    private readonly IL3VpnPacketForwarder? _forwarder;
    private readonly L3VpnCidr[] _clientNetworks;
    private readonly L3VpnCidr[] _allowedNetworks;
    private readonly bool _supportsIpv6;
    private readonly HashSet<IPAddress> _localAddresses;
    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, L3VpnServerSession> _owners = new();
    private readonly HashSet<L3VpnServerSession> _sessions = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _closed;
    private int _activeSessions;
    private long _totalSessions;
    private long _rejectedSessions;
    private long _packetsIn;
    private long _packetsOut;
    private long _bytesIn;
    private long _bytesOut;
    private long _forwarded;
    private long _echoReplies;
    private long _icmpErrorsSent;
    private long _droppedPackets;
    private long _rejectedPackets;
    private long _protocolErrors;
    private long _returnDrops;
    private long _forwarderErrors;

    public L3VpnGateway(L3VpnGatewayOptions options, IL3VpnPacketForwarder? forwarder = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _forwarder = forwarder;
        _clientNetworks = options.ClientNetworks.ToArray();
        _allowedNetworks = options.AllowedNetworks.ToArray();
        _supportsIpv6 = options.SupportsIpv6;
        _localAddresses = new HashSet<IPAddress>(options.LocalAddresses);
    }

    public L3VpnGatewayOptions Options => _options;

    /// <summary>True when IPv6 is enabled and the allowlists contain both client and destination IPv6 prefixes.</summary>
    public bool SupportsIpv6 => _supportsIpv6;

    /// <summary>
    /// Runs one TSLV/1 session over <paramref name="stream"/>. The caller owns and disposes the stream.
    /// Cancellation and clean EOF, bye, or protocol rejection end this task normally; transport exceptions
    /// from the stream propagate after cleanup.
    /// </summary>
    public Task RunSessionAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return RunSessionCoreAsync(stream, null, cancellationToken);
    }

    /// <summary>
    /// Runs one session whose hello/ack control handshake stays on <paramref name="controlStream"/> and
    /// whose raw IP packets are exchanged as whole datagrams through <paramref name="packets"/>. The
    /// caller owns and disposes both transports. Cancellation, channel closure, clean control-stream EOF,
    /// bye, or protocol rejection end this task normally; transport exceptions propagate after cleanup.
    /// </summary>
    public Task RunSessionAsync(Stream controlStream, IL3VpnDatagramChannel packets, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(controlStream);
        ArgumentNullException.ThrowIfNull(packets);
        return RunSessionCoreAsync(controlStream, packets, cancellationToken);
    }

    private async Task RunSessionCoreAsync(Stream stream, IL3VpnDatagramChannel? packets, CancellationToken cancellationToken)
    {
        L3VpnServerSession? session = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_sessions.Count < _options.MaxSessions)
            {
                session = new L3VpnServerSession(this, stream, packets);
                _sessions.Add(session);
                Interlocked.Increment(ref _totalSessions);
            }
        }
        if (session is null)
        {
            Interlocked.Increment(ref _rejectedSessions);
            try
            {
                await new L3VpnFrameWriter(stream).WriteAsync(
                    L3VpnFrameType.Reject,
                    L3VpnWire.EncodeReject(L3VpnRejectCode.ServerBusy, "The gateway session limit is reached."),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try
        {
            await session.RunAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        finally
        {
            session.SignalCompletion();
            lock (_gate) _sessions.Remove(session);
        }
    }

    /// <summary>Looks up the live return path that owns a destination address (multi-client return routing).</summary>
    public bool TryGetReturnPath(IPAddress destination, out IL3VpnReturnPath? returnPath)
    {
        ArgumentNullException.ThrowIfNull(destination);
        lock (_gate)
        {
            if (_owners.TryGetValue(destination, out L3VpnServerSession? session))
            {
                returnPath = session;
                return true;
            }
        }
        returnPath = null;
        return false;
    }

    public L3VpnGatewaySnapshot GetSnapshot()
    {
        int active;
        lock (_gate) active = _activeSessions;
        return new L3VpnGatewaySnapshot
        {
            ActiveSessions = active,
            TotalSessions = Interlocked.Read(ref _totalSessions),
            RejectedSessions = Interlocked.Read(ref _rejectedSessions),
            PacketsIn = Interlocked.Read(ref _packetsIn),
            PacketsOut = Interlocked.Read(ref _packetsOut),
            BytesIn = Interlocked.Read(ref _bytesIn),
            BytesOut = Interlocked.Read(ref _bytesOut),
            Forwarded = Interlocked.Read(ref _forwarded),
            EchoReplies = Interlocked.Read(ref _echoReplies),
            IcmpErrorsSent = Interlocked.Read(ref _icmpErrorsSent),
            DroppedPackets = Interlocked.Read(ref _droppedPackets),
            RejectedPackets = Interlocked.Read(ref _rejectedPackets),
            ProtocolErrors = Interlocked.Read(ref _protocolErrors),
            ReturnDrops = Interlocked.Read(ref _returnDrops),
            ForwarderErrors = Interlocked.Read(ref _forwarderErrors),
        };
    }

    /// <summary>Cancels and waits for active sessions. It does not dispose the injected forwarder.</summary>
    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            pending = _sessions.Select(static session => session.Completion.Task).ToArray();
        }
        _shutdown.Cancel();
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception) { }
        _shutdown.Dispose();
    }

    internal IL3VpnPacketForwarder? Forwarder => _forwarder;

    internal bool IsClientAddressAllowed(IPAddress address)
    {
        foreach (L3VpnCidr cidr in _clientNetworks)
            if (cidr.Contains(address)) return true;
        return false;
    }

    internal bool IsAllowedDestination(IPAddress address)
    {
        if (_localAddresses.Contains(address)) return true;
        foreach (L3VpnCidr cidr in _allowedNetworks)
            if (cidr.Contains(address)) return true;
        return false;
    }

    internal bool IsLocalAddress(IPAddress address) => _localAddresses.Contains(address);

    internal bool CanGrantIpv6(IPAddress address) => _supportsIpv6 && IsClientAddressAllowed(address);

    internal bool IsAllowedReturnSource(IPAddress address)
    {
        if (IsAllowedDestination(address)) return true;
        lock (_gate) return _owners.ContainsKey(address);
    }

    internal bool TryRegisterSession(L3VpnServerSession session, IPAddress ipv4, IPAddress? ipv6)
    {
        lock (_gate)
        {
            if (_owners.ContainsKey(ipv4) || (ipv6 is not null && _owners.ContainsKey(ipv6))) return false;
            _owners.Add(ipv4, session);
            if (ipv6 is not null) _owners.Add(ipv6, session);
            _activeSessions++;
            return true;
        }
    }

    internal void UnregisterSession(L3VpnServerSession session, IPAddress ipv4, IPAddress? ipv6)
    {
        lock (_gate)
        {
            bool removed = _owners.TryGetValue(ipv4, out L3VpnServerSession? owner) && ReferenceEquals(owner, session) && _owners.Remove(ipv4);
            if (ipv6 is not null && _owners.TryGetValue(ipv6, out owner) && ReferenceEquals(owner, session) && _owners.Remove(ipv6))
                removed = true;
            if (removed) _activeSessions--;
        }
    }

    internal void RecordRejectedSession() => Interlocked.Increment(ref _rejectedSessions);
    internal void RecordPacketIn(int bytes) { Interlocked.Increment(ref _packetsIn); Interlocked.Add(ref _bytesIn, bytes); }
    internal void RecordPacketOut(int bytes) { Interlocked.Increment(ref _packetsOut); Interlocked.Add(ref _bytesOut, bytes); }
    internal void RecordForwarded() => Interlocked.Increment(ref _forwarded);
    internal void RecordEchoReply() => Interlocked.Increment(ref _echoReplies);
    internal void RecordIcmpError() => Interlocked.Increment(ref _icmpErrorsSent);
    internal void RecordDroppedPacket() => Interlocked.Increment(ref _droppedPackets);
    internal void RecordRejectedPacket() => Interlocked.Increment(ref _rejectedPackets);
    internal void RecordProtocolError() => Interlocked.Increment(ref _protocolErrors);
    internal void RecordReturnDrop() => Interlocked.Increment(ref _returnDrops);
    internal void RecordForwarderError() => Interlocked.Increment(ref _forwarderErrors);
}

internal sealed class L3VpnServerSession : IL3VpnReturnPath
{
    private readonly L3VpnGateway _gateway;
    private readonly L3VpnFrameReader _reader;
    private readonly L3VpnFrameWriter _writer;
    private readonly IL3VpnDatagramChannel? _packets;
    private IPAddress? _ipv4;
    private IPAddress? _ipv6;
    private bool _registered;
    private int _accepting = 1;

    public L3VpnServerSession(L3VpnGateway gateway, Stream stream, IL3VpnDatagramChannel? packets = null)
    {
        _gateway = gateway;
        _reader = new L3VpnFrameReader(stream);
        _writer = new L3VpnFrameWriter(stream);
        _packets = packets;
    }

    public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IPAddress IPv4Address => _ipv4 ?? throw new InvalidOperationException("The session has no declared IPv4 address.");
    public IPAddress? IPv6Address => _ipv6;
    public bool IsAccepting => Volatile.Read(ref _accepting) != 0;

    public void SignalCompletion() => Completion.TrySetResult(true);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        bool handshakeCompleted = false;
        try
        {
            L3VpnFrame? first = await _reader.ReadAsync(L3VpnProtocol.MaxPacketBytes, cancellationToken).ConfigureAwait(false);
            if (first is null) return;
            L3VpnFrame helloFrame = first.Value;
            if (helloFrame.Type != L3VpnFrameType.Hello)
            {
                await RejectHandshakeAsync(L3VpnRejectCode.InvalidHandshake, "The first frame must be hello.", cancellationToken).ConfigureAwait(false);
                return;
            }
            if (!L3VpnWire.TryDecodeHello(helloFrame.Payload, out L3VpnHello hello, out string? error))
            {
                await RejectHandshakeAsync(L3VpnRejectCode.InvalidHandshake, error ?? "Invalid hello.", cancellationToken).ConfigureAwait(false);
                return;
            }
            if (!_gateway.IsClientAddressAllowed(hello.IPv4))
            {
                await RejectHandshakeAsync(L3VpnRejectCode.AddressNotAllowed, "A declared client address is not allowlisted.", cancellationToken).ConfigureAwait(false);
                return;
            }
            IPAddress? grantedIpv6 = null;
            if (hello.IPv6 is not null)
            {
                bool canGrant = _gateway.CanGrantIpv6(hello.IPv6);
                if (!canGrant && !hello.Ipv6Optional)
                {
                    await RejectHandshakeAsync(L3VpnRejectCode.AddressNotAllowed, "The gateway does not grant this IPv6 identity.", cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (canGrant) grantedIpv6 = hello.IPv6;
            }
            if (!_gateway.TryRegisterSession(this, hello.IPv4, grantedIpv6))
            {
                // An optional IPv6 offer that conflicts with an existing owner falls back to IPv4-only
                // instead of locking the client out of the tunnel entirely.
                if (hello.Ipv6Optional && grantedIpv6 is not null)
                {
                    grantedIpv6 = null;
                    if (!_gateway.TryRegisterSession(this, hello.IPv4, null))
                    {
                        await RejectHandshakeAsync(L3VpnRejectCode.AddressInUse, "A declared client address is already active.", cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    await RejectHandshakeAsync(L3VpnRejectCode.AddressInUse, "A declared client address is already active.", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            _ipv4 = hello.IPv4;
            _ipv6 = grantedIpv6;
            _registered = true;

            int mtu = Math.Min(hello.Mtu, _gateway.Options.Mtu);
            int maxPacketBytes = _gateway.Options.MaxPacketBytes;
            byte[] ack = L3VpnWire.EncodeHelloAck(hello.IPv4, grantedIpv6, mtu, maxPacketBytes);
            await _writer.WriteAsync(L3VpnFrameType.HelloAck, ack, cancellationToken).ConfigureAwait(false);
            handshakeCompleted = true;

            if (_packets is not null)
            {
                // Datagram mode: the control stream carried only the handshake and then only Bye/EOF.
                // Observe it concurrently so a peer that closes its control stream ends the session even
                // when the datagram transport has not observed peer closure yet. A closed channel also
                // ends the session and stops the control observer.
                using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task controlObserver = ObserveDatagramControlAsync(observation);
                try
                {
                    while (true)
                    {
                        byte[]? payload;
                        try
                        {
                            payload = await _packets.ReceiveAsync(observation.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && observation.IsCancellationRequested)
                        {
                            break;
                        }
                        if (payload is null) break;
                        if (payload.Length == 0 || payload.Length > maxPacketBytes)
                        {
                            _gateway.RecordRejectedPacket();
                            continue;
                        }
                        await ProcessPacketAsync(payload, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    observation.Cancel();
                    try { await controlObserver.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (observation.IsCancellationRequested) { }
                }
            }
            else
            {
                while (true)
                {
                    L3VpnFrame? next = await _reader.ReadAsync(maxPacketBytes, cancellationToken).ConfigureAwait(false);
                    if (next is null) break;
                    L3VpnFrame frame = next.Value;
                    if (frame.Type == L3VpnFrameType.Bye) break;
                    if (frame.Type != L3VpnFrameType.Packet)
                    {
                        _gateway.RecordProtocolError();
                        await SendRejectBestEffortAsync(L3VpnRejectCode.ProtocolError, "Only packet and bye frames are valid after the handshake.", cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    await ProcessPacketAsync(frame.Payload, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (L3VpnProtocolException ex)
        {
            _gateway.RecordProtocolError();
            if (!handshakeCompleted) _gateway.RecordRejectedSession();
            if (!cancellationToken.IsCancellationRequested)
                await SendRejectBestEffortAsync(ex.Code, ex.Message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _accepting, 0);
            if (_registered)
            {
                _gateway.UnregisterSession(this, _ipv4!, _ipv6);
                _registered = false;
            }
            if (_packets is not null)
            {
                // Closing is idempotent and wakes any pending peer receive; the caller still disposes
                // both transports after RunSessionAsync returns.
                try { await _packets.CloseAsync().ConfigureAwait(false); }
                catch (Exception) { }
            }
        }
    }

    private async Task ObserveDatagramControlAsync(CancellationTokenSource observation)
    {
        try
        {
            while (true)
            {
                L3VpnFrame? next = await _reader.ReadAsync(_gateway.Options.MaxPacketBytes, observation.Token).ConfigureAwait(false);
                if (next is null) return;
                L3VpnFrame frame = next.Value;
                if (frame.Type == L3VpnFrameType.Bye) return;
                _gateway.RecordProtocolError();
                await SendRejectBestEffortAsync(
                    L3VpnRejectCode.ProtocolError,
                    "Only bye frames are valid on the control stream after the datagram handshake.",
                    observation.Token).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (observation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The control transport disappeared; the datagram side cannot remain authorized.
        }
        catch (L3VpnProtocolException ex)
        {
            _gateway.RecordProtocolError();
            if (!observation.IsCancellationRequested)
                await SendRejectBestEffortAsync(ex.Code, ex.Message, observation.Token).ConfigureAwait(false);
        }
        finally
        {
            try { observation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public async ValueTask<bool> TrySendPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _accepting) == 0 || packet.Length == 0 || packet.Length > _gateway.Options.MaxPacketBytes)
        {
            _gateway.RecordReturnDrop();
            return false;
        }
        IPAddress? ipv4 = _ipv4;
        IPAddress? ipv6 = _ipv6;
        if (ipv4 is null || !L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out _))
        {
            _gateway.RecordReturnDrop();
            return false;
        }
        bool owned = parsed.Destination.Equals(ipv4) || (ipv6 is not null && parsed.Destination.Equals(ipv6));
        if (!owned || !L3VpnPacketCodec.IsUnicast(parsed.Source) || !_gateway.IsAllowedReturnSource(parsed.Source))
        {
            _gateway.RecordReturnDrop();
            return false;
        }
        try
        {
            if (_packets is not null)
            {
                if (!await _packets.TrySendAsync(packet, cancellationToken).ConfigureAwait(false))
                {
                    _gateway.RecordReturnDrop();
                    return false;
                }
            }
            else
            {
                await _writer.WriteAsync(L3VpnFrameType.Packet, packet, cancellationToken).ConfigureAwait(false);
            }
            _gateway.RecordPacketOut(packet.Length);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _gateway.RecordReturnDrop();
            return false;
        }
    }

    private async Task ProcessPacketAsync(byte[] packet, CancellationToken cancellationToken)
    {
        _gateway.RecordPacketIn(packet.Length);
        if (!L3VpnPacketCodec.TryParse(packet, out L3VpnPacket parsed, out _))
        {
            _gateway.RecordRejectedPacket();
            return;
        }
        IPAddress? expected = parsed.AddressFamily == AddressFamily.InterNetwork ? _ipv4 : _ipv6;
        if (expected is null || !parsed.Source.Equals(expected))
        {
            _gateway.RecordRejectedPacket();
            return;
        }
        if (!L3VpnPacketCodec.IsUnicast(parsed.Destination) || !_gateway.IsAllowedDestination(parsed.Destination))
        {
            _gateway.RecordRejectedPacket();
            return;
        }

        if (_gateway.IsLocalAddress(parsed.Destination) && parsed.IsIcmpEchoRequest)
        {
            if (_gateway.Options.EnableIcmpEcho && L3VpnPacketCodec.TryCreateIcmpEchoReply(packet, out byte[] reply))
            {
                _gateway.RecordEchoReply();
                await TrySendPacketAsync(reply, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _gateway.RecordDroppedPacket();
            }
            return;
        }

        if (parsed.HopLimit <= 1 || !L3VpnPacketCodec.TryDecrementHopLimit(packet, out byte[] forwarded))
        {
            // Report hop-limit expiry to the sender unless the packet itself is an ICMP error or a
            // fragment (the codec refuses to quote those, which prevents error amplification loops).
            if (L3VpnPacketCodec.TryCreateIcmpError(packet, L3VpnIcmpErrorKind.TimeExceeded, out byte[] timeExceeded))
            {
                _gateway.RecordIcmpError();
                _gateway.RecordDroppedPacket();
                await TrySendPacketAsync(timeExceeded, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _gateway.RecordDroppedPacket();
            }
            return;
        }
        IL3VpnPacketForwarder? forwarder = _gateway.Forwarder;
        if (forwarder is null)
        {
            _gateway.RecordDroppedPacket();
            return;
        }
        _gateway.RecordForwarded();
        try
        {
            await forwarder.ForwardAsync(forwarded, this, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _gateway.RecordForwarderError();
        }
    }

    private async Task RejectHandshakeAsync(L3VpnRejectCode code, string message, CancellationToken cancellationToken)
    {
        _gateway.RecordRejectedSession();
        await SendRejectBestEffortAsync(code, message, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendRejectBestEffortAsync(L3VpnRejectCode code, string message, CancellationToken cancellationToken)
    {
        try
        {
            await _writer.WriteAsync(L3VpnFrameType.Reject, L3VpnWire.EncodeReject(code, message), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }
}

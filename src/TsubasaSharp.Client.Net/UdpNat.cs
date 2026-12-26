using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

public sealed class UdpNatOptions
{
    /// <summary>Hard upper bound on concurrent NAT sessions; must fit inside the local port identity range.</summary>
    public int MaxSessions { get; init; } = 1024;
    /// <summary>A session whose last activity is older than this is expired (strictly greater).</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>First NAT-allocated upstream local port identity.</summary>
    public int FirstLocalPort { get; init; } = 40000;
    /// <summary>Last NAT-allocated upstream local port identity (inclusive).</summary>
    public int LastLocalPort { get; init; } = 49999;
    /// <summary>Hop limit of rewritten reply packets and ICMP errors.</summary>
    public byte ReplyHopLimit { get; init; } = 64;
    /// <summary>Map <see cref="DatagramStatus.Unreachable"/> replies to ICMP unreachable packets.</summary>
    public bool EnableIcmpUnreachable { get; init; } = true;
}

public enum UdpNatSendStatus : byte
{
    Sent = 0,
    RouteRejected = 1,
    NoTransport = 2,
    TableFull = 3,
    DatagramTooLarge = 4,
    TransportFailed = 5,
}

/// <summary>Bounded counters and table size for a <see cref="UdpNat"/>.</summary>
public readonly struct UdpNatSnapshot
{
    public int ActiveSessions { get; init; }
    public int PeakSessions { get; init; }
    public long SessionsCreated { get; init; }
    public long SessionsEvictedIdle { get; init; }
    public long SessionsEvictedCapacity { get; init; }
    public long RepliesUnknown { get; init; }
    public long RepliesExpired { get; init; }
    public long RepliesDropped { get; init; }
    public long OutboundDatagrams { get; init; }
    public long OutboundBytes { get; init; }
    public long InboundDatagrams { get; init; }
    public long InboundBytes { get; init; }
    public long OutboundSendErrors { get; init; }
    public long TransportReceiveErrors { get; init; }
    public long OutputErrors { get; init; }
    public long IcmpUnreachableSent { get; init; }
}

/// <summary>Diagnostic view of one NAT session (see <see cref="UdpNat.GetSessions"/>).</summary>
public readonly struct NatSessionSnapshot
{
    public FlowKey Flow { get; init; }
    public FlowAction Route { get; init; }
    /// <summary>NAT-allocated upstream local port identity passed to the transport.</summary>
    public int LocalPort { get; init; }
    public long IdleMilliseconds { get; init; }
    public long OutboundDatagrams { get; init; }
    public long OutboundBytes { get; init; }
    public long InboundDatagrams { get; init; }
    public long InboundBytes { get; init; }
}

/// <summary>
/// UDP NAT over an injected upstream datagram transport. The table is hard-bounded: sessions
/// expire by idle timeout and, when full, the least-recently-used session is evicted
/// deterministically (oldest activity, then oldest creation sequence). Outbound routing is
/// decided by the caller; a missing transport never falls back to the other route.
/// Table access is protected by a single lock.
/// </summary>
public sealed class UdpNat : IAsyncDisposable
{
    private const int QuoteCapacity = IpPacketCodec.MaxIPv4HeaderLength + 8;

    private sealed class Session
    {
        public Session(FlowKey flow, FlowAction route, int localPort, long now, long sequence)
        {
            Flow = flow;
            Route = route;
            LocalPort = localPort;
            LastActivityMs = now;
            Sequence = sequence;
        }

        public FlowKey Flow { get; }
        public FlowAction Route { get; }
        public int LocalPort { get; }
        public long LastActivityMs;
        public long Sequence;
        public long OutboundDatagrams;
        public long OutboundBytes;
        public long InboundDatagrams;
        public long InboundBytes;
        public byte[]? QuoteBuffer;
        public int QuoteLength;
    }

    private readonly UdpNatOptions _options;
    private readonly IPacketWriter _output;
    private readonly IClock _clock;
    private readonly IDatagramTransport? _directTransport;
    private readonly IDatagramTransport? _proxyTransport;
    private readonly long _idleTimeoutMs;
    private readonly int _firstPort;
    private readonly int _lastPort;
    private readonly int _portCount;
    private readonly object _gate = new();
    private readonly Dictionary<FlowKey, Session> _byFlow = new();
    private readonly Dictionary<int, Session> _byPort = new();
    private int _nextPort;
    private long _sequence;
    private int _disposed;
    private int _runStarted;
    private CancellationTokenSource? _runCts;
    private long _peak;
    private long _created;
    private long _evictedIdle;
    private long _evictedCapacity;
    private long _repliesUnknown;
    private long _repliesExpired;
    private long _repliesDropped;
    private long _outDatagrams;
    private long _outBytes;
    private long _inDatagrams;
    private long _inBytes;
    private long _sendErrors;
    private long _receiveErrors;
    private long _outputErrors;
    private long _icmpSent;

    public UdpNat(UdpNatOptions options, IPacketWriter output, IDatagramTransport? directTransport = null, IDatagramTransport? proxyTransport = null, IClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        if (options.MaxSessions < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxSessions must be at least 1.");
        if (options.IdleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "IdleTimeout must be positive.");
        if (options.FirstLocalPort < 1 || options.FirstLocalPort > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(options), "FirstLocalPort is out of range.");
        if (options.LastLocalPort < options.FirstLocalPort || options.LastLocalPort > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(options), "LastLocalPort is out of range.");
        if (options.LastLocalPort - options.FirstLocalPort + 1 < options.MaxSessions) throw new ArgumentException("The local port range must be at least MaxSessions wide.", nameof(options));
        if (options.ReplyHopLimit == 0) throw new ArgumentOutOfRangeException(nameof(options), "ReplyHopLimit must be 1..255.");

        _options = options;
        _output = output;
        _clock = clock ?? SystemClock.Instance;
        _directTransport = directTransport;
        _proxyTransport = proxyTransport;
        _firstPort = options.FirstLocalPort;
        _lastPort = options.LastLocalPort;
        _portCount = _lastPort - _firstPort + 1;
        _nextPort = _firstPort;
        long timeoutMs = (long)Math.Ceiling(options.IdleTimeout.TotalMilliseconds);
        _idleTimeoutMs = timeoutMs <= 0 ? 1 : timeoutMs;
    }

    /// <summary>
    /// Forwards one outbound datagram for <paramref name="flow"/> using <paramref name="action"/>
    /// (Direct or Proxy). <paramref name="originalIpPacket"/> is kept (bounded) to quote in ICMP
    /// unreachable replies. Never throws for transport failures; returns a typed status instead.
    /// </summary>
    public async ValueTask<UdpNatSendStatus> SendAsync(
        FlowKey flow,
        FlowAction action,
        ReadOnlyMemory<byte> payload,
        ReadOnlyMemory<byte> originalIpPacket = default,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (flow.Protocol != IpProtocol.Udp) throw new ArgumentException("UdpNat only handles UDP flows.", nameof(flow));
        if (action is not (FlowAction.Direct or FlowAction.Proxy or FlowAction.Reject)) throw new ArgumentOutOfRangeException(nameof(action));
        if (action == FlowAction.Reject) return UdpNatSendStatus.RouteRejected;

        IDatagramTransport? transport = action == FlowAction.Direct ? _directTransport : _proxyTransport;
        if (transport is null) return UdpNatSendStatus.NoTransport;

        int maxPayload = flow.Family == AddressFamily.InterNetwork ? UdpCodec.MaxPayloadIPv4 : UdpCodec.MaxPayloadIPv6;
        if (payload.Length > maxPayload) return UdpNatSendStatus.DatagramTooLarge;

        long now = _clock.NowMilliseconds;
        Session session;
        bool created = false;
        int localPort;
        lock (_gate)
        {
            if (_byFlow.TryGetValue(flow, out var existing) && IsExpired(existing, now))
            {
                RemoveSessionLocked(existing);
                Interlocked.Increment(ref _evictedIdle);
                existing = null;
            }

            if (existing is not null && existing.Route != action)
            {
                // Routing policy changed for this 5-tuple: the old session belongs to the old
                // route/transport, so retire it and create a fresh session on the new route.
                RemoveSessionLocked(existing);
                existing = null;
            }

            if (existing is not null)
            {
                existing.LastActivityMs = now;
                session = existing;
            }
            else
            {
                if (_byFlow.Count >= _options.MaxSessions)
                {
                    SweepExpiredLocked(now);
                    if (_byFlow.Count >= _options.MaxSessions)
                    {
                        Session? victim = FindLeastRecentlyUsedLocked();
                        if (victim is null) return UdpNatSendStatus.TableFull;
                        RemoveSessionLocked(victim);
                        Interlocked.Increment(ref _evictedCapacity);
                    }
                }

                if (_byPort.Count >= _portCount) return UdpNatSendStatus.TableFull;
                localPort = AllocatePortLocked();
                session = new Session(flow, action, localPort, now, ++_sequence);
                _byFlow.Add(flow, session);
                _byPort.Add(localPort, session);
                Interlocked.Increment(ref _created);
                long active = _byFlow.Count;
                if (active > Interlocked.Read(ref _peak)) Interlocked.Exchange(ref _peak, active);
                created = true;
            }

            if (!originalIpPacket.IsEmpty)
            {
                session.QuoteBuffer ??= new byte[QuoteCapacity];
                int quoteLength = Math.Min(originalIpPacket.Length, QuoteCapacity);
                originalIpPacket.Span[..quoteLength].CopyTo(session.QuoteBuffer);
                session.QuoteLength = quoteLength;
            }

            localPort = session.LocalPort;
        }

        try
        {
            await transport.SendAsync(localPort, new DatagramEndpoint(flow.DestinationAddress, flow.DestinationPort), payload, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (created)
            {
                lock (_gate) RemoveSessionLocked(session);
            }
            throw;
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _sendErrors);
            if (created)
            {
                lock (_gate) RemoveSessionLocked(session);
            }
            return UdpNatSendStatus.TransportFailed;
        }

        lock (_gate)
        {
            session.OutboundDatagrams++;
            session.OutboundBytes += payload.Length;
        }
        Interlocked.Increment(ref _outDatagrams);
        Interlocked.Add(ref _outBytes, payload.Length);
        return UdpNatSendStatus.Sent;
    }

    /// <summary>Removes sessions whose idle timeout has elapsed. Returns how many were removed.</summary>
    public int SweepExpired()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        long now = _clock.NowMilliseconds;
        lock (_gate)
        {
            int before = _byFlow.Count;
            SweepExpiredLocked(now);
            return before - _byFlow.Count;
        }
    }

    /// <summary>Returns up to <paramref name="limit"/> sessions ordered by local port for diagnostics.</summary>
    public NatSessionSnapshot[] GetSessions(int limit = 32)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate)
        {
            int count = Math.Min(limit, _byFlow.Count);
            if (count == 0) return Array.Empty<NatSessionSnapshot>();
            long now = _clock.NowMilliseconds;
            var list = new List<NatSessionSnapshot>(_byFlow.Count);
            foreach (var s in _byFlow.Values)
            {
                list.Add(new NatSessionSnapshot
                {
                    Flow = s.Flow,
                    Route = s.Route,
                    LocalPort = s.LocalPort,
                    IdleMilliseconds = Math.Max(0, now - s.LastActivityMs),
                    OutboundDatagrams = s.OutboundDatagrams,
                    OutboundBytes = s.OutboundBytes,
                    InboundDatagrams = s.InboundDatagrams,
                    InboundBytes = s.InboundBytes,
                });
            }

            list.Sort(static (a, b) => a.LocalPort.CompareTo(b.LocalPort));
            if (list.Count > count) list.RemoveRange(count, list.Count - count);
            return list.ToArray();
        }
    }

    public UdpNatSnapshot GetSnapshot()
    {
        int active;
        lock (_gate) active = _byFlow.Count;
        return new UdpNatSnapshot
        {
            ActiveSessions = active,
            PeakSessions = (int)Math.Min(int.MaxValue, Interlocked.Read(ref _peak)),
            SessionsCreated = Interlocked.Read(ref _created),
            SessionsEvictedIdle = Interlocked.Read(ref _evictedIdle),
            SessionsEvictedCapacity = Interlocked.Read(ref _evictedCapacity),
            RepliesUnknown = Interlocked.Read(ref _repliesUnknown),
            RepliesExpired = Interlocked.Read(ref _repliesExpired),
            RepliesDropped = Interlocked.Read(ref _repliesDropped),
            OutboundDatagrams = Interlocked.Read(ref _outDatagrams),
            OutboundBytes = Interlocked.Read(ref _outBytes),
            InboundDatagrams = Interlocked.Read(ref _inDatagrams),
            InboundBytes = Interlocked.Read(ref _inBytes),
            OutboundSendErrors = Interlocked.Read(ref _sendErrors),
            TransportReceiveErrors = Interlocked.Read(ref _receiveErrors),
            OutputErrors = Interlocked.Read(ref _outputErrors),
            IcmpUnreachableSent = Interlocked.Read(ref _icmpSent),
        };
    }

    /// <summary>
    /// Starts one receive pump per configured transport. Completes when every transport returns
    /// null (closed) or cancellation is requested. May only be started once.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _runStarted, 1) != 0) throw new InvalidOperationException("UdpNat.RunAsync may only be called once.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runCts = linked;
        try
        {
            if (_directTransport is null && _proxyTransport is null) return;
            if (_directTransport is not null && ReferenceEquals(_directTransport, _proxyTransport))
            {
                // A single shared transport instance cannot be attributed to a route; treat it as direct.
                await PumpAsync(_directTransport, FlowAction.Direct, linked.Token).ConfigureAwait(false);
                return;
            }

            if (_directTransport is not null && _proxyTransport is not null)
            {
                await Task.WhenAll(
                    PumpAsync(_directTransport, FlowAction.Direct, linked.Token),
                    PumpAsync(_proxyTransport, FlowAction.Proxy, linked.Token)).ConfigureAwait(false);
            }
            else if (_directTransport is not null)
            {
                await PumpAsync(_directTransport, FlowAction.Direct, linked.Token).ConfigureAwait(false);
            }
            else
            {
                await PumpAsync(_proxyTransport!, FlowAction.Proxy, linked.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            _runCts = null;
        }
    }

    private async Task PumpAsync(IDatagramTransport transport, FlowAction route, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UpstreamDatagram? datagram;
            try
            {
                datagram = await transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _receiveErrors);
                break;
            }

            if (datagram is null) break;
            try
            {
                await HandleReplyAsync(route, datagram.Value, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _repliesDropped);
            }
        }
    }

    private async ValueTask HandleReplyAsync(FlowAction route, UpstreamDatagram datagram, CancellationToken cancellationToken)
    {
        if (datagram.Status is not (DatagramStatus.Data or DatagramStatus.Unreachable))
        {
            Interlocked.Increment(ref _repliesDropped);
            return;
        }

        long now = _clock.NowMilliseconds;
        FlowKey flow;
        Session session;
        byte[]? quote = null;
        lock (_gate)
        {
            if (!_byPort.TryGetValue(datagram.LocalPort, out var found) || found.Route != route
                || found.Flow.DestinationAddress != datagram.Remote.Address || found.Flow.DestinationPort != datagram.Remote.Port)
            {
                Interlocked.Increment(ref _repliesUnknown);
                return;
            }

            if (IsExpired(found, now))
            {
                RemoveSessionLocked(found);
                Interlocked.Increment(ref _evictedIdle);
                Interlocked.Increment(ref _repliesExpired);
                return;
            }

            found.LastActivityMs = now;
            session = found;
            flow = found.Flow;
            if (datagram.Status == DatagramStatus.Unreachable && found.QuoteLength > 0)
            {
                quote = new byte[found.QuoteLength];
                Array.Copy(found.QuoteBuffer!, quote, quote.Length);
            }
        }

        IpVersion version = flow.Family == AddressFamily.InterNetwork ? IpVersion.IPv4 : IpVersion.IPv6;
        if (datagram.Status == DatagramStatus.Data)
        {
            int maxPayload = version == IpVersion.IPv4 ? UdpCodec.MaxPayloadIPv4 : UdpCodec.MaxPayloadIPv6;
            if (datagram.Payload.Length > maxPayload)
            {
                Interlocked.Increment(ref _repliesDropped);
                return;
            }

            byte[] reply;
            try
            {
                reply = IpPacketWriter.BuildUdp(version, flow.DestinationAddress, flow.DestinationPort, flow.SourceAddress, flow.SourcePort, datagram.Payload.Span, _options.ReplyHopLimit);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _repliesDropped);
                return;
            }

            try
            {
                await _output.WritePacketAsync(reply, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _outputErrors);
                return;
            }

            lock (_gate)
            {
                session.InboundDatagrams++;
                session.InboundBytes += datagram.Payload.Length;
            }
            Interlocked.Increment(ref _inDatagrams);
            Interlocked.Add(ref _inBytes, datagram.Payload.Length);
            return;
        }

        if (!_options.EnableIcmpUnreachable || quote is null)
        {
            Interlocked.Increment(ref _repliesDropped);
            return;
        }

        byte[] icmp;
        try
        {
            icmp = IpPacketWriter.BuildIcmpUnreachable(version, flow.DestinationAddress, flow.SourceAddress, quote, _options.ReplyHopLimit);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _repliesDropped);
            return;
        }

        try
        {
            await _output.WritePacketAsync(icmp, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _outputErrors);
            return;
        }

        Interlocked.Increment(ref _icmpSent);
    }

    private bool IsExpired(Session session, long now) => now - session.LastActivityMs > _idleTimeoutMs;

    private void SweepExpiredLocked(long now)
    {
        List<Session>? expired = null;
        foreach (var session in _byFlow.Values)
        {
            if (IsExpired(session, now)) (expired ??= new List<Session>()).Add(session);
        }

        if (expired is null) return;
        foreach (var session in expired) RemoveSessionLocked(session);
        Interlocked.Add(ref _evictedIdle, expired.Count);
    }

    private Session? FindLeastRecentlyUsedLocked()
    {
        Session? victim = null;
        foreach (var session in _byFlow.Values)
        {
            if (victim is null || session.LastActivityMs < victim.LastActivityMs
                || (session.LastActivityMs == victim.LastActivityMs && session.Sequence < victim.Sequence))
            {
                victim = session;
            }
        }
        return victim;
    }

    private int AllocatePortLocked()
    {
        int port = _nextPort;
        while (_byPort.ContainsKey(port))
        {
            port++;
            if (port > _lastPort) port = _firstPort;
        }
        _nextPort = port == _lastPort ? _firstPort : port + 1;
        return port;
    }

    private void RemoveSessionLocked(Session session)
    {
        if (_byFlow.TryGetValue(session.Flow, out var current) && ReferenceEquals(current, session)) _byFlow.Remove(session.Flow);
        if (_byPort.TryGetValue(session.LocalPort, out var currentPort) && ReferenceEquals(currentPort, session))
        {
            _byPort.Remove(session.LocalPort);
            // Retire the transport binding before this local port can be handed to a new session.
            // Transports must make Release synchronous and bounded (never wait for receive pumps or
            // call back into the NAT); calling it under _gate also keeps a delayed release from
            // closing a replacement binding that reused the same port.
            IDatagramTransport? transport = session.Route == FlowAction.Direct ? _directTransport : _proxyTransport;
            transport?.Release(session.LocalPort);
        }
    }

    /// <summary>Cancels receive pumps, disposes both transports (taking ownership) and clears the table.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var cts = _runCts;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        try
        {
            if (_directTransport is not null) await _directTransport.DisposeAsync().ConfigureAwait(false);
            if (_proxyTransport is not null && !ReferenceEquals(_proxyTransport, _directTransport)) await _proxyTransport.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _byFlow.Clear();
                _byPort.Clear();
            }
        }
    }
}

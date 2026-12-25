using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Protocol;

/// <summary>Server-side limits for the relay UDP datagram extension.</summary>
public sealed class RelayDatagramServerOptions
{
    /// <summary>Maximum number of concurrently associated UDP flows per relay session.</summary>
    public int MaxFlows { get; init; } = 256;

    /// <summary>Idle time after which the server closes an associated UDP flow. Use <see cref="Timeout.InfiniteTimeSpan"/> to disable sweeping.</summary>
    public TimeSpan FlowIdleTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How often idle flows are swept.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Permit UDP targets on IPv4/IPv6 loopback addresses. Defaults to false, so a production relay refuses to associate flows with services on its own loopback interfaces; tests and explicitly trusted deployments can opt in.</summary>
    public bool AllowLoopbackTargets { get; init; }

    internal void Validate()
    {
        if (MaxFlows is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(MaxFlows), MaxFlows, "MaxFlows must be between 1 and 65535.");
        if (FlowIdleTimeout != Timeout.InfiniteTimeSpan && (FlowIdleTimeout <= TimeSpan.Zero || FlowIdleTimeout.TotalMilliseconds > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(FlowIdleTimeout), FlowIdleTimeout, "FlowIdleTimeout must be positive or Timeout.InfiniteTimeSpan.");
        if (SweepInterval <= TimeSpan.Zero || SweepInterval.TotalDays > 1)
            throw new ArgumentOutOfRangeException(nameof(SweepInterval), SweepInterval, "SweepInterval must be between zero (exclusive) and one day.");
    }
}

/// <summary>Point-in-time counters for a <see cref="RelayDatagramServerSession"/>.</summary>
public readonly record struct RelayDatagramServerSnapshot
{
    public int ActiveFlows { get; init; }
    public long FlowsOpened { get; init; }
    public long FlowsClosed { get; init; }
    public long FlowsRejected { get; init; }
    public long DatagramsFromClient { get; init; }
    public long DatagramsToClient { get; init; }
    public long UnknownFlowDropped { get; init; }
    public long OversizeDropped { get; init; }
    public long SourceMismatchDropped { get; init; }
    public long InvalidFrames { get; init; }
    public long SendFailures { get; init; }
}

/// <summary>
/// Server half of the capability-negotiated relay UDP datagram extension for one authenticated relay
/// session. A flow is created only by an explicit OPEN naming a target; the server binds an ephemeral
/// UDP socket, connects it to that target and forwards only replies received from that exact endpoint.
/// There is no unassociated forwarding. Frames must already have passed the session AEAD (they are
/// dispatched from the authenticated receive loop); this class only parses and forwards them.
/// </summary>
public sealed class RelayDatagramServerSession : IAsyncDisposable
{
    private const int ReceiveBufferSize = 65535;

    private readonly object _gate = new();
    private readonly Session _session;
    private readonly IPEndPoint _clientEndpoint;
    private readonly Action<byte[], IPEndPoint> _sendWire;
    private readonly Action<string>? _log;
    private readonly int _maxFlows;
    private readonly TimeSpan _flowIdleTimeout;
    private readonly TimeSpan _sweepInterval;
    private readonly bool _allowLoopbackTargets;
    private readonly bool _enabled;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<uint, Flow> _flows = new();
    private readonly Task _sweepTask;
    private Task? _disposeTask;
    private int _disposed;
    private long _flowsOpened;
    private long _flowsClosed;
    private long _flowsRejected;
    private long _datagramsFromClient;
    private long _datagramsToClient;
    private long _unknownFlowDropped;
    private long _oversizeDropped;
    private long _sourceMismatchDropped;
    private long _invalidFrames;
    private long _sendFailures;

    /// <summary>Creates the server-side UDP extension state for a relay session.</summary>
    /// <param name="session">The authenticated relay session used to seal outbound frames.</param>
    /// <param name="clientEndpoint">The authenticated client's UDP endpoint (destination for sealed frames).</param>
    /// <param name="sendWire">Best-effort datagram sender for already-sealed frames.</param>
    /// <param name="options">Limits; defaults are <see cref="RelayDatagramServerOptions"/> values.</param>
    /// <param name="log">Optional diagnostic sink that never receives payloads.</param>
    public RelayDatagramServerSession(
        Session session,
        IPEndPoint clientEndpoint,
        Action<byte[], IPEndPoint> sendWire,
        RelayDatagramServerOptions? options = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(clientEndpoint);
        ArgumentNullException.ThrowIfNull(sendWire);
        options ??= new RelayDatagramServerOptions();
        options.Validate();
        _session = session;
        _clientEndpoint = new IPEndPoint(clientEndpoint.Address, clientEndpoint.Port);
        _sendWire = sendWire;
        _log = log;
        _maxFlows = options.MaxFlows;
        _flowIdleTimeout = options.FlowIdleTimeout;
        _sweepInterval = options.SweepInterval;
        _allowLoopbackTargets = options.AllowLoopbackTargets;
        _enabled = (session.NegotiatedCapabilities & RelayDatagramProtocol.Capability) != 0;
        _sweepTask = _enabled && _flowIdleTimeout != Timeout.InfiniteTimeSpan
            ? Task.Run(SweepLoopAsync)
            : Task.CompletedTask;
    }

    /// <summary>True when the peer negotiated <see cref="RelayDatagramProtocol.Capability"/>.</summary>
    public bool IsEnabled => _enabled;

    /// <summary>Returns a consistent snapshot of the server-side counters and active flow count.</summary>
    public RelayDatagramServerSnapshot GetSnapshot()
    {
        int active;
        lock (_gate) active = _flows.Count;
        return new RelayDatagramServerSnapshot
        {
            ActiveFlows = active,
            FlowsOpened = Interlocked.Read(ref _flowsOpened),
            FlowsClosed = Interlocked.Read(ref _flowsClosed),
            FlowsRejected = Interlocked.Read(ref _flowsRejected),
            DatagramsFromClient = Interlocked.Read(ref _datagramsFromClient),
            DatagramsToClient = Interlocked.Read(ref _datagramsToClient),
            UnknownFlowDropped = Interlocked.Read(ref _unknownFlowDropped),
            OversizeDropped = Interlocked.Read(ref _oversizeDropped),
            SourceMismatchDropped = Interlocked.Read(ref _sourceMismatchDropped),
            InvalidFrames = Interlocked.Read(ref _invalidFrames),
            SendFailures = Interlocked.Read(ref _sendFailures),
        };
    }

    /// <summary>Handles one outer relay frame received from the authenticated client.</summary>
    /// <remarks>OPEN_ACK/OPEN_ERROR frames from a client are invalid and ignored. Malformed frames are dropped and counted.</remarks>
    public void HandleFrame(ReadOnlySpan<byte> outerFrame)
    {
        if (!_enabled || Volatile.Read(ref _disposed) != 0) return;
        if (!RelayDatagramProtocol.TryParseFrame(outerFrame, out RelayDatagramPacket packet))
        {
            Interlocked.Increment(ref _invalidFrames);
            return;
        }
        switch (packet.Type)
        {
            case RelayDatagramPacketType.Open:
                HandleOpen(packet);
                break;
            case RelayDatagramPacketType.Data:
                HandleData(packet);
                break;
            case RelayDatagramPacketType.Close:
                HandleClientClose(packet.FlowId);
                break;
            default:
                Interlocked.Increment(ref _invalidFrames);
                break;
        }
    }

    private void HandleOpen(RelayDatagramPacket packet)
    {
        bool resendAck = false;
        RelayDatagramOpenError? rejection = null;
        Flow? created = null;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_flows.TryGetValue(packet.FlowId, out Flow? existing))
            {
                if (existing.Host == packet.Host && existing.Port == packet.Port)
                {
                    if (existing.Active && !existing.Closed) resendAck = true;
                }
                else
                {
                    rejection = RelayDatagramOpenError.ProtocolError;
                }
            }
            else if (_flows.Count >= _maxFlows)
            {
                rejection = RelayDatagramOpenError.TooManyFlows;
            }
            else
            {
                created = new Flow(packet.FlowId, packet.Host!, packet.Port, _cts.Token);
                _flows.Add(created.FlowId, created);
                created.Task = Task.Run(() => RunFlowAsync(created));
            }
        }
        if (rejection is { } error)
        {
            Interlocked.Increment(ref _flowsRejected);
            SendOpenError(packet.FlowId, error);
        }
        else if (resendAck)
        {
            SendOpenAck(packet.FlowId);
        }
    }

    private void HandleData(RelayDatagramPacket packet)
    {
        Flow? flow;
        Socket? socket;
        lock (_gate)
        {
            if (!_flows.TryGetValue(packet.FlowId, out flow))
            {
                Interlocked.Increment(ref _unknownFlowDropped);
                return;
            }
            if (!flow.Active || flow.Closed || flow.Socket is null) return;
            Volatile.Write(ref flow.LastActivityTicks, Environment.TickCount64);
            socket = flow.Socket;
        }
        Interlocked.Increment(ref _datagramsFromClient);
        try
        {
            socket.Send(packet.Payload, SocketFlags.None);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            Interlocked.Increment(ref _sendFailures);
            CloseFlow(flow, notifyClient: true, RelayDatagramCloseReason.Error);
        }
    }

    private void HandleClientClose(uint flowId)
    {
        Flow? flow;
        lock (_gate) _flows.TryGetValue(flowId, out flow);
        if (flow is not null) CloseFlow(flow, notifyClient: false, RelayDatagramCloseReason.Normal);
    }

    private async Task RunFlowAsync(Flow flow)
    {
        Socket? unownedSocket = null;
        bool acknowledged = false;
        try
        {
            (Socket socket, IPEndPoint target) = await ConnectTargetAsync(flow).ConfigureAwait(false);
            unownedSocket = socket;
            lock (_gate)
            {
                if (flow.Closed || Volatile.Read(ref _disposed) != 0) return;
                flow.Socket = socket;
                flow.Remote = target;
                flow.Active = true;
                Volatile.Write(ref flow.LastActivityTicks, Environment.TickCount64);
            }
            unownedSocket = null; // now owned by flow.Socket
            Interlocked.Increment(ref _flowsOpened);
            SendOpenAck(flow.FlowId);
            acknowledged = true;
            _log?.Invoke($"udp flow {flow.FlowId:x8} opened to {flow.Host}:{flow.Port}");
            await ReceiveFlowAsync(flow, socket, target).ConfigureAwait(false);
        }
        catch (RelayDatagramOpenFailure failure) when (!flow.Cts.IsCancellationRequested)
        {
            if (acknowledged)
            {
                CloseFlow(flow, notifyClient: true, RelayDatagramCloseReason.Error);
            }
            else
            {
                Interlocked.Increment(ref _flowsRejected);
                SendOpenError(flow.FlowId, failure.Error);
            }
        }
        catch (OperationCanceledException) when (flow.Cts.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (flow.Cts.IsCancellationRequested) { }
        catch (SocketException ex) when (flow.Cts.IsCancellationRequested) { _ = ex; }
        catch (Exception ex) when (!flow.Cts.IsCancellationRequested)
        {
            if (acknowledged)
            {
                Interlocked.Increment(ref _sendFailures);
                _log?.Invoke($"udp flow {flow.FlowId:x8} failed: {ex.GetType().Name}");
                CloseFlow(flow, notifyClient: true, RelayDatagramCloseReason.Error);
            }
            else
            {
                Interlocked.Increment(ref _flowsRejected);
                SendOpenError(flow.FlowId, RelayDatagramOpenError.InternalError);
            }
        }
        finally
        {
            Socket? owned = null;
            lock (_gate)
            {
                owned = flow.Socket;
                flow.Socket = null;
                DetachLocked(flow);
            }
            DisposeSocket(owned);
            DisposeSocket(unownedSocket);
            flow.DisposeCts();
        }
    }

    private async Task<(Socket Socket, IPEndPoint Target)> ConnectTargetAsync(Flow flow)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(flow.Host, out IPAddress? literal))
        {
            addresses = new[] { literal };
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(flow.Host, flow.Cts.Token).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                throw new RelayDatagramOpenFailure(MapDnsError(ex));
            }
        }
        if (addresses.Length == 0) throw new RelayDatagramOpenFailure(RelayDatagramOpenError.HostUnreachable);
        RelayDatagramOpenError lastError = RelayDatagramOpenError.HostUnreachable;
        foreach (IPAddress address in addresses)
        {
            if (!IsAllowedTarget(address, _allowLoopbackTargets))
            {
                lastError = RelayDatagramOpenError.TargetNotAllowed;
                continue;
            }
            Socket? socket = null;
            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                IPAddress any = address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
                socket.Bind(new IPEndPoint(any, 0));
                socket.Connect(new IPEndPoint(address, flow.Port));
                return (socket, new IPEndPoint(address, flow.Port));
            }
            catch (SocketException ex)
            {
                socket?.Dispose();
                lastError = MapOpenError(ex);
            }
            catch
            {
                socket?.Dispose();
                throw;
            }
        }
        throw new RelayDatagramOpenFailure(lastError);
    }

    private async Task ReceiveFlowAsync(Flow flow, Socket socket, IPEndPoint target)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferSize);
        EndPoint remoteTemplate = socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!flow.Cts.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await socket.ReceiveFromAsync(buffer.AsMemory(0, ReceiveBufferSize), SocketFlags.None, remoteTemplate, flow.Cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (flow.Cts.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (flow.Cts.IsCancellationRequested) { break; }
                catch (SocketException) when (flow.Cts.IsCancellationRequested) { break; }
                if (received.RemoteEndPoint is not IPEndPoint source
                    || !source.Address.Equals(target.Address)
                    || source.Port != target.Port)
                {
                    Interlocked.Increment(ref _sourceMismatchDropped);
                    continue;
                }
                int receivedBytes = received.ReceivedBytes;
                if (receivedBytes > RelayDatagramProtocol.MaxDatagramPayload)
                {
                    Interlocked.Increment(ref _oversizeDropped);
                    continue;
                }
                Volatile.Write(ref flow.LastActivityTicks, Environment.TickCount64);
                byte[] frame = RelayDatagramProtocol.BuildDataFrame(flow.FlowId, buffer.AsSpan(0, receivedBytes));
                if (SendFrame(frame)) Interlocked.Increment(ref _datagramsToClient);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task SweepLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(_sweepInterval, _cts.Token).ConfigureAwait(false);
                long now = Environment.TickCount64;
                long timeoutMs = (long)Math.Ceiling(_flowIdleTimeout.TotalMilliseconds);
                List<Flow> expired = new();
                lock (_gate)
                {
                    foreach (Flow flow in _flows.Values)
                    {
                        if (!flow.Active || flow.Closed) continue;
                        long last = Volatile.Read(ref flow.LastActivityTicks);
                        if (now - last > timeoutMs) expired.Add(flow);
                    }
                }
                foreach (Flow flow in expired)
                {
                    CloseFlow(flow, notifyClient: true, RelayDatagramCloseReason.IdleTimeout);
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0) { }
    }

    private void CloseFlow(Flow flow, bool notifyClient, RelayDatagramCloseReason reason)
    {
        Socket? socket;
        lock (_gate)
        {
            socket = flow.Socket;
            flow.Socket = null;
            DetachLocked(flow);
        }
        flow.Cancel();
        DisposeSocket(socket);
        if (notifyClient) SendFrame(RelayDatagramProtocol.BuildCloseFrame(flow.FlowId, reason));
    }

    private void DetachLocked(Flow flow)
    {
        flow.Closed = true;
        flow.Active = false;
        if (_flows.TryGetValue(flow.FlowId, out Flow? existing) && ReferenceEquals(existing, flow))
        {
            _flows.Remove(flow.FlowId);
            Interlocked.Increment(ref _flowsClosed);
        }
    }

    private void SendOpenAck(uint flowId)
    {
        SendFrame(RelayDatagramProtocol.BuildOpenAckFrame(flowId));
    }

    private void SendOpenError(uint flowId, RelayDatagramOpenError error)
    {
        SendFrame(RelayDatagramProtocol.BuildOpenErrorFrame(flowId, error));
    }

    private bool SendFrame(byte[] frame)
    {
        try
        {
            byte[] wire = _session.Send(frame);
            _sendWire(wire, _clientEndpoint);
            return true;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException or ArgumentException)
        {
            Interlocked.Increment(ref _sendFailures);
            return false;
        }
    }

    private static void DisposeSocket(Socket? socket)
    {
        if (socket is null) return;
        try { socket.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private static bool IsAllowedTarget(IPAddress address, bool allowLoopback)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!address.TryWriteBytes(bytes, out int written) || written != 4) return false;
            // Reject 0/8 (unspecified), 224/4 multicast and the 240/4 reserved/broadcast range; loopback only on explicit opt-in.
            if (bytes[0] == 0 || bytes[0] >= 224) return false;
            return bytes[0] != 127 || allowLoopback;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6) return IsAllowedTarget(address.MapToIPv4(), allowLoopback);
            if (address.IsIPv6Multicast || address.IsIPv6LinkLocal || address.Equals(IPAddress.IPv6Any)) return false;
            return allowLoopback || !IPAddress.IsLoopback(address);
        }
        return false;
    }

    private static RelayDatagramOpenError MapDnsError(SocketException ex) => ex.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => RelayDatagramOpenError.HostUnreachable,
        SocketError.AccessDenied => RelayDatagramOpenError.TargetNotAllowed,
        _ => RelayDatagramOpenError.InternalError,
    };

    private static RelayDatagramOpenError MapOpenError(SocketException ex) => ex.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => RelayDatagramOpenError.Refused,
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.NetworkDown => RelayDatagramOpenError.HostUnreachable,
        SocketError.AccessDenied or SocketError.AddressNotAvailable => RelayDatagramOpenError.TargetNotAllowed,
        SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported => RelayDatagramOpenError.Unsupported,
        _ => RelayDatagramOpenError.InternalError,
    };

    /// <summary>Cancels every associated flow, closes their sockets and awaits their tasks (bounded). Idempotent.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null) _disposeTask = DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Flow[] flows;
        lock (_gate)
        {
            Volatile.Write(ref _disposed, 1);
            flows = new Flow[_flows.Count];
            _flows.Values.CopyTo(flows, 0);
            _flows.Clear();
            Interlocked.Add(ref _flowsClosed, flows.Length);
            foreach (Flow flow in flows)
            {
                flow.Closed = true;
                flow.Active = false;
            }
        }
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        foreach (Flow flow in flows)
        {
            Socket? socket;
            lock (_gate)
            {
                socket = flow.Socket;
                flow.Socket = null;
            }
            flow.Cancel();
            DisposeSocket(socket);
        }
        Task[] tasks = new Task[flows.Length];
        for (int i = 0; i < flows.Length; i++) tasks[i] = flows[i].Task;
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        try { await _sweepTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private sealed class RelayDatagramOpenFailure : Exception
    {
        public RelayDatagramOpenFailure(RelayDatagramOpenError error) : base($"Relay datagram open failed: {error}")
        {
            Error = error;
        }

        public RelayDatagramOpenError Error { get; }
    }

    private sealed class Flow
    {
        private int _ctsDisposed;

        public Flow(uint flowId, string host, int port, CancellationToken sessionToken)
        {
            FlowId = flowId;
            Host = host;
            Port = port;
            Cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        }

        public uint FlowId { get; }
        public string Host { get; }
        public int Port { get; }
        public CancellationTokenSource Cts { get; }
        public Socket? Socket { get; set; }
        public IPEndPoint? Remote { get; set; }
        public Task Task { get; set; } = Task.CompletedTask;
        public bool Active { get; set; }
        public bool Closed { get; set; }
        public long LastActivityTicks;

        public void Cancel()
        {
            if (Volatile.Read(ref _ctsDisposed) != 0) return;
            try { Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void DisposeCts()
        {
            if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
            {
                try { Cts.Dispose(); }
                catch (ObjectDisposedException) { }
            }
        }
    }
}

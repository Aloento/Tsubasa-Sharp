using System.Diagnostics;

namespace TsubasaSharp.FakeTcp;

/// <summary>Monotonic wall clock used by the raw-socket wrappers.</summary>
internal static class ReliableTcpClock
{
    private static readonly long Origin = Stopwatch.GetTimestamp();

    public static TimeSpan GetNow() => Stopwatch.GetElapsedTime(Origin);
}

/// <summary>
/// The production adapter between <see cref="ReliableTcpEndpoint"/> and a raw
/// socket: supplies a monotonic clock, immediately drains reply/retransmit packets
/// to the send sink, and turns the endpoint's bounded send buffer into cancellation-
/// and close-aware backpressure for <see cref="Send"/> / <see cref="SendAsync"/>.
/// The raw wrappers own the receive thread and the RTO timer; this class owns no
/// threads and is also used directly by the deterministic in-memory integration tests.
/// </summary>
internal sealed class ReliableTcpChannel
{
    private readonly object _gate = new();
    private readonly ReliableTcpEndpoint _endpoint;
    private readonly Func<TimeSpan> _clock;
    private readonly Action<byte[], Ipv4Address> _send;
    private TaskCompletionSource<bool> _signal = NewSignal();
    private bool _terminated;

    public ReliableTcpChannel(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        bool isServer,
        ReliableTcpOptions? options = null,
        Func<TimeSpan>? clock = null,
        Action<byte[], Ipv4Address>? send = null)
    {
        _endpoint = new ReliableTcpEndpoint(
            localAddress, localPort, remoteAddress, remotePort,
            initialSequenceNumber, isServer, options ?? FakeTcpDefaults.CreateOptions());
        _clock = clock ?? ReliableTcpClock.GetNow;
        _send = send ?? (static (_, _) => { });
    }

    public Ipv4EndPoint LocalEndPoint => _endpoint.LocalEndPoint;
    public Ipv4EndPoint RemoteEndPoint => _endpoint.RemoteEndPoint;
    public bool IsServer => _endpoint.IsServer;
    public uint InitialSequenceNumber => _endpoint.InitialSequenceNumber;
    public ReliableTcpOptions Options => _endpoint.Options;
    public ReliableTcpState State => _endpoint.State;
    public bool Established => _endpoint.Established;
    public bool RemoteClosed => _endpoint.RemoteClosed;
    public bool LocalClosed => _endpoint.LocalClosed;
    public bool ClosedByReset => _endpoint.ClosedByReset;
    public int PendingSendBytes => _endpoint.PendingSendBytes;
    public int PendingSendSegments => _endpoint.PendingSendSegments;
    public int ReceiveBufferedBytes => _endpoint.ReceiveBufferedBytes;
    public int ReceiveBufferedSegments => _endpoint.ReceiveBufferedSegments;
    public int QueuedDatagrams => _endpoint.QueuedDatagrams;
    public int OutgoingPackets => _endpoint.OutgoingPackets;
    public ReliableTcpStatistics Statistics => _endpoint.Statistics;

    public bool IsTerminated
    {
        get
        {
            lock (_gate)
                return _terminated;
        }
    }

    /// <summary>Sends the initial SYN (or an explicit SYN retry) and returns the packet.</summary>
    public byte[]? Open()
    {
        lock (_gate)
        {
            ThrowIfTerminatedLocked();
            byte[]? packet = _endpoint.Open(_clock());
            if (packet is not null)
                SendDirectLocked(packet);
            SignalLocked();
            return packet;
        }
    }

    /// <summary>Non-blocking send probe: false when not sendable or the bounded send buffer is full.</summary>
    public bool TrySend(ReadOnlySpan<byte> datagram)
    {
        lock (_gate)
        {
            ThrowIfTerminatedLocked();
            if (!_endpoint.TrySend(datagram, _clock(), out byte[]? packet) || packet is null)
                return false;
            SendDirectLocked(packet);
            return true;
        }
    }

    /// <summary>Blocking send; returns once the datagram is in the bounded send buffer.</summary>
    public void Send(ReadOnlySpan<byte> datagram) =>
        SendAsync(datagram.ToArray(), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Waits for bounded send-buffer space without polling, then transmits one datagram.
    /// ACKs received by <see cref="OnPacket"/> (on the raw receive thread or test pump)
    /// wake the waiter. Cancellation, RST/FIN close and <see cref="Abort"/> also wake it.
    /// </summary>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (datagram.Length == 0)
            throw new ArgumentException("a fake-TCP datagram cannot be empty", nameof(datagram));
        if (datagram.Length > _endpoint.Options.MaxSegmentPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {_endpoint.Options.MaxSegmentPayload} bytes");

        byte[] payload = datagram.ToArray();
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                ThrowIfTerminatedLocked();
                ReliableTcpState state = _endpoint.State;
                if (state is not (ReliableTcpState.Established or ReliableTcpState.CloseWait))
                    throw new InvalidOperationException("fake-TCP connection is not established or is closed");
                if (CanAcceptLocked(payload.Length))
                {
                    if (!_endpoint.TrySend(payload, _clock(), out byte[]? packet) || packet is null)
                        throw new InvalidOperationException("fake-TCP connection is not established or is closed");
                    SendDirectLocked(packet);
                    return;
                }
                signal = _signal.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Queues our FIN (once); returns null when the flow is not in a closable state.</summary>
    public byte[]? Close()
    {
        lock (_gate)
        {
            ThrowIfTerminatedLocked();
            byte[]? packet = _endpoint.Close(_clock());
            if (packet is not null)
                SendDirectLocked(packet);
            SignalLocked();
            return packet;
        }
    }

    /// <summary>Returns a RST+ACK packet without changing local state; the caller transmits it.</summary>
    public byte[] Reset()
    {
        lock (_gate)
            return _endpoint.Reset();
    }

    public void OnPacket(ReadOnlySpan<byte> raw)
    {
        lock (_gate)
        {
            if (_terminated)
                return;
            _endpoint.OnPacket(raw, _clock());
            DrainOutgoingLocked();
            SignalLocked();
        }
    }

    /// <summary>Runs RTO expiry for SYN/SYN-ACK/data/FIN and transmits what became due.</summary>
    public int Tick()
    {
        lock (_gate)
        {
            if (_terminated)
                return 0;
            int queued = _endpoint.OnTick(_clock());
            DrainOutgoingLocked();
            if (queued > 0)
                SignalLocked();
            return queued;
        }
    }

    public bool TryReceive(out byte[]? datagram)
    {
        lock (_gate)
        {
            if (!_endpoint.TryReceive(out datagram))
            {
                datagram = null;
                return false;
            }
            SignalLocked();
            return true;
        }
    }

    /// <summary>Waits for one in-order datagram; drains already delivered data before reporting close.</summary>
    public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (_endpoint.TryReceive(out byte[]? payload))
                {
                    SignalLocked();
                    return payload!;
                }
                if (_terminated || _endpoint.State == ReliableTcpState.Closed)
                    throw ClosedException();
                signal = _signal.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Terminates waits without changing the wire state (transport closed/disposed).</summary>
    public void Abort()
    {
        lock (_gate)
        {
            if (_terminated)
                return;
            _terminated = true;
            SignalLocked();
        }
    }

    private bool CanAcceptLocked(int length) =>
        _endpoint.State is ReliableTcpState.Established or ReliableTcpState.CloseWait &&
        _endpoint.PendingSendSegments < _endpoint.Options.MaxSendBufferedSegments &&
        length <= _endpoint.Options.MaxSendBufferedBytes - _endpoint.PendingSendBytes;

    private void SendDirectLocked(byte[] packet) =>
        _send(packet, _endpoint.RemoteEndPoint.Address);

    private void DrainOutgoingLocked()
    {
        while (_endpoint.TryDequeueOutgoing(out byte[]? packet) && packet is not null)
        {
            try
            {
                SendDirectLocked(packet);
            }
            catch (IOException)
            {
                // A socket closed concurrently must not stop the receive/timer callback;
                // unacknowledged data and FIN remain queued and will be retried by RTO.
            }
        }
    }

    private void ThrowIfTerminatedLocked()
    {
        if (_terminated)
            throw ClosedException();
    }

    private void SignalLocked()
    {
        TaskCompletionSource<bool> previous = _signal;
        _signal = NewSignal();
        previous.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IOException ClosedException() => new("fake-TCP connection is closed");
}

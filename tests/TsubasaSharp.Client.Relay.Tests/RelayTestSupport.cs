using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Streams;

namespace TsubasaSharp.Client.Relay.Tests;

internal static class RelayTestData
{
    public static byte[] NewPsk(byte seed = 0x21) =>
        Enumerable.Range(0, ProtocolConstants.KeySize).Select(i => (byte)(seed + i * 13)).ToArray();

    public static byte[] DifferentPsk(byte[] psk) => psk.Select(b => (byte)(b ^ 0xA5)).ToArray();

    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 3000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(10).ConfigureAwait(false);
        }
    }
}

internal static class RelayFrames
{
    private const int StreamHeaderSize = 7;

    public static byte[] BuildStreamFrame(ReadOnlySpan<byte> packet) => BuildOuterFrame((byte)TunnelFrameType.Stream, packet);

    public static byte[] BuildOuterFrame(byte frameType, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[StreamHeaderSize + payload.Length];
        frame[0] = frameType;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), checked((ushort)payload.Length));
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), 0);
        payload.CopyTo(frame.AsSpan(StreamHeaderSize));
        return frame;
    }

    public static bool TryGetStreamPayload(ReadOnlySpan<byte> frame, out ReadOnlySpan<byte> payload)
    {
        if (frame.Length >= StreamHeaderSize && frame[0] == (byte)TunnelFrameType.Stream)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(1, 2));
            if (length <= frame.Length - StreamHeaderSize)
            {
                payload = frame.Slice(StreamHeaderSize, length);
                return true;
            }
        }
        payload = default;
        return false;
    }

    /// <summary>Builds a TSMS/1 DATA packet (magic, version, type 4, flags, reserved, stream id, body length, seq, payload).</summary>
    public static byte[] BuildDataPacket(uint streamId, ulong sequence, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[14 + 8 + payload.Length];
        "TSMS"u8.CopyTo(packet);
        packet[4] = 1;
        packet[5] = 4;
        packet[6] = 0;
        packet[7] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), streamId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12), checked((ushort)(8 + payload.Length)));
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(14), sequence);
        payload.CopyTo(packet.AsSpan(22));
        return packet;
    }
}

/// <summary>
/// In-process UDP relay using the real v2 handshake responder and a server-role StreamMux over
/// real loopback UDP sockets. Streams are handed to a test handler (echo by default).
/// </summary>
internal sealed class LoopbackRelay : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly byte[] _psk;
    private readonly HandshakeResponder _responder;
    private readonly ObfsCodec? _obfs;
    private readonly Func<MuxStream, CancellationToken, Task> _handler;
    private readonly int _maxPacketBytes;
    private readonly bool _silent;
    private readonly RelayDatagramServerOptions? _udpOptions;
    private int _dropUdpOpensRemaining;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sendGate = new();
    private readonly object _peersGate = new();
    private readonly Dictionary<uint, RelayPeer> _peers = new();
    private readonly Task _receiveLoop;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private readonly ConcurrentQueue<(string Host, int Port)> _acceptedTargets = new();
    private IPEndPoint? _lastRemote;
    private RelayPeer? _lastPeer;
    private int _handshakeAttempts;
    private int _activeHandlers;

    public LoopbackRelay(
        byte[]? psk = null,
        ulong capabilities = ProtocolV2.CapTsm,
        byte minVersion = ProtocolConstants.Version,
        byte maxVersion = ProtocolConstants.Version,
        ObfsCodec? obfs = null,
        Func<MuxStream, CancellationToken, Task>? handler = null,
        bool silent = false,
        int maxPacketBytes = StreamMux.DefaultMaxPacketBytes,
        TimeProvider? timeProvider = null,
        RelayDatagramServerOptions? udpOptions = null,
        int dropUdpOpens = 0)
    {
        _psk = (psk ?? RelayTestData.NewPsk()).ToArray();
        _responder = new HandshakeResponder(_psk, minVersion, maxVersion, capabilities, timeProvider);
        _obfs = obfs;
        _handler = handler ?? EchoAsync;
        _silent = silent;
        _maxPacketBytes = maxPacketBytes;
        _udpOptions = udpOptions;
        _dropUdpOpensRemaining = dropUdpOpens;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    public IPEndPoint EndPoint { get; }

    public int HandshakeAttempts => Volatile.Read(ref _handshakeAttempts);

    public int ActiveHandlers => Volatile.Read(ref _activeHandlers);

    public RelayDatagramServerSession? LastUdp => Volatile.Read(ref _lastPeer)?.Udp;

    public RelayDatagramServerSnapshot LastUdpSnapshot => Volatile.Read(ref _lastPeer)?.Udp?.GetSnapshot() ?? default;

    /// <summary>Consumes one configured UDP OPEN drop; false when drops are exhausted.</summary>
    public bool TryDropUdpOpen() => Interlocked.Decrement(ref _dropUdpOpensRemaining) >= 0;

    public (string Host, int Port)[] AcceptedTargets => _acceptedTargets.ToArray();

    public static async Task EchoAsync(MuxStream stream, CancellationToken ct)
    {
        stream.AcceptOpen();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) break;
            await stream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        await stream.CompleteWritesAsync(ct).ConfigureAwait(false);
    }

    public async Task WaitForHandlersAsync(int expected, int timeoutMs = 3000)
    {
        await RelayTestData.UntilAsync(
            () => ActiveHandlers == expected,
            expected + " active relay stream handler(s), observed " + ActiveHandlers,
            timeoutMs).ConfigureAwait(false);
    }

    /// <summary>Sends raw bytes to the most recent client endpoint without applying the obfs wrapper.</summary>
    public void InjectRawToClient(byte[] wireBytes)
    {
        IPEndPoint remote = Volatile.Read(ref _lastRemote) ?? throw new InvalidOperationException("No client has contacted the relay yet.");
        TrySendWire(wireBytes, remote);
    }

    /// <summary>Sends a session-sealed outer tunnel frame with an arbitrary type to the most recent client.</summary>
    public void InjectOuterFrame(byte frameType, byte[] payload)
    {
        RelayPeer peer = Volatile.Read(ref _lastPeer) ?? throw new InvalidOperationException("No relay peer is established yet.");
        peer.InjectOuterFrame(frameType, payload);
    }

    public void RecordTarget(string host, int port) => _acceptedTargets.Enqueue((host, port));

    public void HandlerStarted() => Interlocked.Increment(ref _activeHandlers);

    public void HandlerFinished() => Interlocked.Decrement(ref _activeHandlers);

    public byte[] Wrap(byte[] sealedPayload) => _obfs is null ? sealedPayload : _obfs.Wrap(sealedPayload);

    public bool TrySendWire(byte[] wire, IPEndPoint remote)
    {
        try
        {
            lock (_sendGate) _socket.SendTo(wire, remote);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[65535];
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue;
            }

            var remote = (IPEndPoint)received.RemoteEndPoint;
            ReadOnlySpan<byte> datagram = buffer.AsSpan(0, received.ReceivedBytes);
            if (_obfs is not null)
            {
                if (!_obfs.TryUnwrap(datagram, out byte[] unwrapped)) continue;
                datagram = unwrapped;
            }
            if (datagram.Length < 4) continue;
            Volatile.Write(ref _lastRemote, remote);
            uint first = BinaryPrimitives.ReadUInt32BigEndian(datagram);
            if (first == 0)
            {
                Interlocked.Increment(ref _handshakeAttempts);
                if (_silent) continue;
                HandshakeAcceptResult accepted;
                try
                {
                    accepted = _responder.Accept(datagram);
                }
                catch (Exception)
                {
                    continue;
                }
                if (accepted.Response is { } response) TrySendWire(Wrap(response), remote);
                if (accepted.Succeeded && accepted.Session is { } session)
                {
                    var peer = new RelayPeer(this, session, remote, _maxPacketBytes, _handler, _cts.Token);
                    lock (_peersGate)
                    {
                        if (_peers.ContainsKey(session.SessionId))
                        {
                            session.Dispose();
                            continue;
                        }
                        _peers.Add(session.SessionId, peer);
                    }
                    Volatile.Write(ref _lastPeer, peer);
                    peer.Start();
                }
            }
            else
            {
                RelayPeer? peer;
                lock (_peersGate) _peers.TryGetValue(first, out peer);
                peer?.HandleDatagram(datagram);
            }
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            _cts.Cancel();
            RelayPeer[] peers;
            lock (_peersGate) peers = _peers.Values.ToArray();
            try
            {
                await Task.WhenAll(peers.Select(p => p.RunTask)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            try
            {
                _socket.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            try
            {
                await _receiveLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            _cts.Dispose();
        }
        catch (Exception)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private sealed class RelayPeer
    {
        private readonly LoopbackRelay _relay;
        private readonly Session _session;
        private readonly IPEndPoint _remote;
        private readonly Func<MuxStream, CancellationToken, Task> _handler;
        private readonly CancellationTokenSource _tokenSource;
        private readonly StreamMux _mux;
        private readonly RelayDatagramServerSession? _udp;
        private readonly List<Task> _tasks = new();
        private readonly object _tasksGate = new();

        public RelayPeer(LoopbackRelay relay, Session session, IPEndPoint remote, int maxPacketBytes, Func<MuxStream, CancellationToken, Task> handler, CancellationToken relayToken)
        {
            _relay = relay;
            _session = session;
            _remote = remote;
            _handler = handler;
            _tokenSource = CancellationTokenSource.CreateLinkedTokenSource(relayToken);
            _mux = new StreamMux(SendPacket, new StreamMuxOptions
            {
                Role = StreamMuxRole.Server,
                MaxPacketBytes = maxPacketBytes,
            });
            if ((session.NegotiatedCapabilities & RelayDatagramProtocol.Capability) != 0)
            {
                RelayDatagramServerOptions source = relay._udpOptions ?? new RelayDatagramServerOptions();
                var serverUdpOptions = new RelayDatagramServerOptions
                {
                    MaxFlows = source.MaxFlows,
                    FlowIdleTimeout = source.FlowIdleTimeout,
                    SweepInterval = source.SweepInterval,
                    // The in-process relay runs on the same host as its real loopback echo targets.
                    AllowLoopbackTargets = true,
                };
                _udp = new RelayDatagramServerSession(
                    session,
                    remote,
                    (wire, destination) => _relay.TrySendWire(relay.Wrap(wire), destination),
                    serverUdpOptions);
            }
        }

        public Task RunTask { get; private set; } = Task.CompletedTask;

        public RelayDatagramServerSession? Udp => _udp;

        public void Start() => RunTask = RunAsync(_tokenSource.Token);

        private void SendPacket(ReadOnlyMemory<byte> packet)
        {
            try
            {
                byte[] frame = RelayFrames.BuildStreamFrame(packet.Span);
                SendFrame(frame);
            }
            catch (Exception) when (_tokenSource.IsCancellationRequested)
            {
            }
        }

        private void SendFrame(byte[] frame)
        {
            byte[] sealedFrame = _session.Send(frame);
            byte[] wire = _relay.Wrap(sealedFrame);
            _relay.TrySendWire(wire, _remote);
        }

        public void InjectOuterFrame(byte frameType, byte[] payload)
        {
            SendFrame(RelayFrames.BuildOuterFrame(frameType, payload));
        }

        public void HandleDatagram(ReadOnlySpan<byte> datagram)
        {
            try
            {
                SessionOpenResult opened = _session.Open(datagram);
                if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) return;
                ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
                if (!parsed.Success || parsed.Split is null) return;
                if (RelayDatagramProtocol.IsDatagramFrame(parsed.Split.FrameBytes))
                {
                    if (_udp is not null)
                    {
                        if (RelayDatagramProtocol.TryParseFrame(parsed.Split.FrameBytes, out RelayDatagramPacket packet)
                            && packet.Type == RelayDatagramPacketType.Open
                            && _relay.TryDropUdpOpen())
                        {
                            return;
                        }
                        _udp.HandleFrame(parsed.Split.FrameBytes);
                    }
                    return;
                }
                if (RelayFrames.TryGetStreamPayload(parsed.Split.FrameBytes, out ReadOnlySpan<byte> payload))
                    _mux.ReceivePacket(payload);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    MuxStream stream = await _mux.AcceptStreamAsync(ct).ConfigureAwait(false);
                    _relay.RecordTarget(stream.TargetHost, stream.TargetPort);
                    Task task = Task.Run(async () =>
                    {
                        _relay.HandlerStarted();
                        bool failed = true;
                        try
                        {
                            await _handler(stream, ct).ConfigureAwait(false);
                            failed = false;
                        }
                        catch (Exception)
                        {
                        }
                        finally
                        {
                            // A clean handler return has only queued FIN; do not reset the stream before
                            // the peer acknowledges it. Failed/aborted handlers actively reset.
                            if (failed)
                            {
                                try
                                {
                                    await stream.DisposeAsync().ConfigureAwait(false);
                                }
                                catch (Exception)
                                {
                                }
                            }
                            _relay.HandlerFinished();
                        }
                    }, CancellationToken.None);
                    lock (_tasksGate) _tasks.Add(task);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception)
            {
            }
            finally
            {
                if (_udp is not null)
                {
                    try { await _udp.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                }
                try
                {
                    await _mux.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                Task[] tasks;
                lock (_tasksGate) tasks = _tasks.ToArray();
                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                _session.Dispose();
                _tokenSource.Dispose();
            }
        }
    }
}

/// <summary>A minimal manually-advanced TimeProvider for deterministic handshake retry tests.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = new();
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    public override long GetTimestamp()
    {
        lock (_gate) return _now.UtcTicks;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            timer.Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _now + dueTime;
            timer.Period = period;
            _timers.Add(timer);
        }
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta));
        var callbacks = new List<(TimerCallback Callback, object? State)>();
        lock (_gate)
        {
            DateTimeOffset target = _now + delta;
            while (true)
            {
                ManualTimer? next = null;
                foreach (ManualTimer timer in _timers)
                {
                    if (timer.Disposed || timer.Due > target) continue;
                    if (next is null || timer.Due < next.Due) next = timer;
                }
                if (next is null) break;
                _now = next.Due;
                callbacks.Add((next.Callback, next.State));
                if (next.Period == Timeout.InfiniteTimeSpan) next.Due = DateTimeOffset.MaxValue;
                else next.Due = _now + next.Period;
            }
            _now = target;
        }
        foreach ((TimerCallback callback, object? state) in callbacks)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    callback(state);
                }
                catch (Exception)
                {
                }
            });
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            Callback = callback;
            State = state;
        }

        public TimerCallback Callback { get; }
        public object? State { get; }
        public DateTimeOffset Due { get; set; }
        public TimeSpan Period { get; set; }
        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
            {
                if (Disposed) return false;
                Due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _owner._now + dueTime;
                Period = period;
                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._gate) Disposed = true;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

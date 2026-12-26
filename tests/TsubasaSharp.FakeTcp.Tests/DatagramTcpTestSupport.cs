using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

internal static class DatagramTcpTestKit
{
    public const ushort ClientPort = 40000;
    public const ushort ServerPort = 443;
    public const uint ClientIsn = 0x11223344;
    public const uint ServerIsn = 0x55667788;

    public static (DatagramTcpEndpoint Client, DatagramTcpEndpoint Server) EstablishedPair(
        uint clientIsn = ClientIsn,
        uint serverIsn = ServerIsn,
        ushort clientPort = ClientPort)
    {
        DatagramTcpEndpoint client = new(TestHelpers.ClientIp, clientPort, TestHelpers.ServerIp, ServerPort, clientIsn, isServer: false);
        DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, clientPort, serverIsn, isServer: true);
        byte[] syn = client.Open()!;
        server.OnPacket(syn, out byte[]? synAck, out _);
        Assert.NotNull(synAck);
        client.OnPacket(synAck!, out byte[]? ack, out _);
        Assert.NotNull(ack);
        server.OnPacket(ack!, out _, out _);
        Assert.True(client.Established);
        Assert.True(server.Established);
        return (client, server);
    }

    public static ParsedTcpPacket Parse(byte[] raw)
    {
        Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        return parsed;
    }
}

internal sealed class PacketRecorder
{
    private readonly object _gate = new();
    private readonly List<byte[]> _packets = new();

    public int Count
    {
        get
        {
            lock (_gate)
                return _packets.Count;
        }
    }

    public void Record(ReadOnlySpan<byte> packet)
    {
        byte[] copy = packet.ToArray();
        lock (_gate)
            _packets.Add(copy);
    }

    public byte[] this[int index]
    {
        get
        {
            lock (_gate)
                return _packets[index];
        }
    }

    public List<byte[]> Snapshot()
    {
        lock (_gate)
            return new List<byte[]>(_packets);
    }
}

/// <summary>Controllable TimeProvider with virtual timers (used by Dial retry/timeout tests).</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = new();
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public int PendingTimerCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                foreach (ManualTimer timer in _timers)
                {
                    if (timer.DueAt >= 0)
                        count++;
                }
                return count;
            }
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
            return _ticks;
    }

    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ManualTimer timer = new(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            timer.ScheduleLocked(_ticks, dueTime, period);
        }
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta));
        List<(TimerCallback Callback, object? State)> due = new();
        lock (_gate)
        {
            long target = _ticks + delta.Ticks;
            while (true)
            {
                ManualTimer? earliest = null;
                foreach (ManualTimer timer in _timers)
                {
                    if (timer.DueAt >= 0 && timer.DueAt <= target && (earliest is null || timer.DueAt < earliest.DueAt))
                        earliest = timer;
                }
                if (earliest is null)
                    break;
                _ticks = Math.Max(_ticks, earliest.DueAt);
                TimerCallback callback = earliest.Callback;
                object? state = earliest.State;
                if (earliest.PeriodTicks > 0)
                    earliest.DueAt = _ticks + earliest.PeriodTicks;
                else
                    earliest.DueAt = -1;
                due.Add((callback, state));
            }
            _ticks = target;
        }
        foreach ((TimerCallback callback, object? state) in due)
            callback(state);
    }

    private void RemoveTimer(ManualTimer timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
            timer.DueAt = -1;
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
        public long DueAt { get; set; } = -1;
        public long PeriodTicks { get; private set; } = -1;

        public void ScheduleLocked(long nowTicks, TimeSpan dueTime, TimeSpan period)
        {
            DueAt = dueTime == Timeout.InfiniteTimeSpan || dueTime < TimeSpan.Zero ? -1 : nowTicks + dueTime.Ticks;
            PeriodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? -1 : period.Ticks;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
                ScheduleLocked(_owner._ticks, dueTime, period);
            return true;
        }

        public void Dispose() => _owner.RemoveTimer(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}

/// <summary>In-memory IRawTcpSocket for exercising the Dial socket factory path without raw I/O.</summary>
internal sealed class FakeRawTcpSocket : IRawTcpSocket
{
    private readonly object _gate = new();
    private readonly List<byte[]> _sent = new();
    private Action<Ipv4Address, ushort, ReadOnlySpan<byte>>? _onPacket;
    private Action? _onClosed;
    private bool _started;
    private bool _closed;
    private int _disposeCount;

    public Action<byte[], Ipv4Address>? SendHandler { get; set; }
    public Exception? CleanupError { get; set; }
    public Exception? ReceiveError { get; set; }

    public bool IsClosed
    {
        get
        {
            lock (_gate)
                return _closed;
        }
    }

    public bool IsStarted
    {
        get
        {
            lock (_gate)
                return _started;
        }
    }

    public int DisposeCount
    {
        get
        {
            lock (_gate)
                return _disposeCount;
        }
    }

    public List<byte[]> SentPackets
    {
        get
        {
            lock (_gate)
                return new List<byte[]>(_sent);
        }
    }

    public void Start(Action<Ipv4Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed)
    {
        lock (_gate)
        {
            if (_started)
                throw new InvalidOperationException("the raw socket has already started");
            _started = true;
            _onPacket = onPacket;
            _onClosed = onClosed;
        }
    }

    public void Send(ReadOnlySpan<byte> packet, Ipv4Address destination)
    {
        byte[] copy = packet.ToArray();
        bool closed;
        Action<byte[], Ipv4Address>? handler;
        lock (_gate)
        {
            closed = _closed;
            _sent.Add(copy);
            handler = SendHandler;
        }
        if (closed)
            throw new IOException("fake raw socket is closed");
        handler?.Invoke(copy, destination);
    }

    public void Deliver(ReadOnlySpan<byte> packet, Ipv4Address source, ushort sourcePort)
    {
        Action<Ipv4Address, ushort, ReadOnlySpan<byte>>? onPacket;
        lock (_gate)
            onPacket = _onPacket;
        onPacket?.Invoke(source, sourcePort, packet);
    }

    public void SimulateTransportClosed(Exception? error = null)
    {
        Action? onClosed;
        lock (_gate)
        {
            if (error is not null)
                ReceiveError = error;
            onClosed = _onClosed;
        }
        onClosed?.Invoke();
    }

    public void Close()
    {
        Action? onClosed;
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            onClosed = _onClosed;
        }
        try
        {
            onClosed?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _disposeCount++;
        Close();
    }
}

/// <summary>In-memory IRawTcpSocket6 for exercising the IPv6 Dial socket-factory path without raw I/O.</summary>
internal sealed class FakeRawTcpSocket6 : IRawTcpSocket6
{
    private readonly object _gate = new();
    private readonly List<byte[]> _sent = new();
    private Action<Ipv6Address, ushort, ReadOnlySpan<byte>>? _onPacket;
    private Action? _onClosed;
    private bool _started;
    private bool _closed;
    private int _disposeCount;

    public Action<byte[], Ipv6Address>? SendHandler { get; set; }
    public Exception? CleanupError { get; set; }
    public Exception? ReceiveError { get; set; }

    public bool IsClosed
    {
        get
        {
            lock (_gate)
                return _closed;
        }
    }

    public bool IsStarted
    {
        get
        {
            lock (_gate)
                return _started;
        }
    }

    public int DisposeCount
    {
        get
        {
            lock (_gate)
                return _disposeCount;
        }
    }

    public List<byte[]> SentPackets
    {
        get
        {
            lock (_gate)
                return new List<byte[]>(_sent);
        }
    }

    public void Start(Action<Ipv6Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed)
    {
        lock (_gate)
        {
            if (_started)
                throw new InvalidOperationException("the raw socket has already started");
            _started = true;
            _onPacket = onPacket;
            _onClosed = onClosed;
        }
    }

    public void Send(ReadOnlySpan<byte> packet, Ipv6Address destination)
    {
        byte[] copy = packet.ToArray();
        bool closed;
        Action<byte[], Ipv6Address>? handler;
        lock (_gate)
        {
            closed = _closed;
            _sent.Add(copy);
            handler = SendHandler;
        }
        if (closed)
            throw new IOException("fake raw socket is closed");
        handler?.Invoke(copy, destination);
    }

    public void Deliver(ReadOnlySpan<byte> packet, Ipv6Address source, ushort sourcePort)
    {
        Action<Ipv6Address, ushort, ReadOnlySpan<byte>>? onPacket;
        lock (_gate)
            onPacket = _onPacket;
        onPacket?.Invoke(source, sourcePort, packet);
    }

    public void SimulateTransportClosed(Exception? error = null)
    {
        Action? onClosed;
        lock (_gate)
        {
            if (error is not null)
                ReceiveError = error;
            onClosed = _onClosed;
        }
        onClosed?.Invoke();
    }

    public void Close()
    {
        Action? onClosed;
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            onClosed = _onClosed;
        }
        try
        {
            onClosed?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _disposeCount++;
        Close();
    }
}

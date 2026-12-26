using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using TsubasaSharp.Routing;
using TsubasaSharp.TcpStack;

namespace TsubasaSharp.Tun.Runtime.Tests;

internal sealed class FakeClock : IClock
{
    public long NowMilliseconds { get; set; }
    public void AdvanceMs(long milliseconds) => NowMilliseconds += milliseconds;
}

/// <summary>In-memory TUN device: enqueue packets to read; written packets land in a channel.</summary>
internal sealed class FakeTunDevice : ITunDevice
{
    private readonly Channel<byte[]?> _reads = Channel.CreateUnbounded<byte[]?>();
    private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>();
    private int _readCalls;
    private int _writeCalls;
    private int _disposed;

    public Exception? ReadException { get; set; }
    public Exception? WriteException { get; set; }
    public Exception? DisposeException { get; set; }
    public bool Disposed => Volatile.Read(ref _disposed) != 0;
    public int ReadCalls => Volatile.Read(ref _readCalls);
    public int WriteCalls => Volatile.Read(ref _writeCalls);

    public void Enqueue(byte[] packet) => _reads.Writer.TryWrite(packet);
    public void Close() => _reads.Writer.TryWrite(null);

    public async ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _readCalls);
        if (ReadException is { } exception)
            throw exception;
        byte[]? packet = await _reads.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (packet is null)
            return 0;
        if (packet.Length > buffer.Length)
            return -1;
        packet.CopyTo(buffer.Span[..packet.Length]);
        return packet.Length;
    }

    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (WriteException is { } exception)
            throw exception;
        Interlocked.Increment(ref _writeCalls);
        _writes.Writer.TryWrite(packet.ToArray());
        return ValueTask.CompletedTask;
    }

    public async Task<byte[]> ReadWrittenAsync(int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        return await _writes.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
    }

    public bool TryReadWritten([NotNullWhen(true)] out byte[]? packet) => _writes.Reader.TryRead(out packet);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _reads.Writer.TryComplete();
            _writes.Writer.TryComplete();
        }
        if (DisposeException is { } exception)
        {
            DisposeException = null;
            return ValueTask.FromException(exception);
        }
        return ValueTask.CompletedTask;
    }
}

internal readonly record struct SentDatagram(int LocalPort, DatagramEndpoint Remote, byte[] Payload);

/// <summary>In-memory upstream datagram transport with reply injection and per-send hooks.</summary>
internal sealed class FakeDatagramTransport : IDatagramTransport
{
    private readonly Channel<UpstreamDatagram?> _inbox = Channel.CreateUnbounded<UpstreamDatagram?>();
    private readonly object _gate = new();
    private readonly List<SentDatagram> _sent = new();
    private readonly List<int> _releasedPorts = new();
    private int _disposed;

    public Exception? SendException { get; set; }
    public Action<FakeDatagramTransport, SentDatagram>? OnSend { get; set; }
    public bool Disposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask SendAsync(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (SendException is { } exception)
            throw exception;
        var item = new SentDatagram(localPort, remote, payload.ToArray());
        lock (_gate)
            _sent.Add(item);
        OnSend?.Invoke(this, item);
        return ValueTask.CompletedTask;
    }

    public SentDatagram[] Sent
    {
        get
        {
            lock (_gate)
                return _sent.ToArray();
        }
    }

    public int SentCount
    {
        get
        {
            lock (_gate)
                return _sent.Count;
        }
    }

    public int[] ReleasedPorts
    {
        get { lock (_gate) return _releasedPorts.ToArray(); }
    }

    public void Release(int localPort)
    {
        lock (_gate) _releasedPorts.Add(localPort);
    }

    public ValueTask<UpstreamDatagram?> ReceiveAsync(CancellationToken cancellationToken = default)
        => _inbox.Reader.ReadAsync(cancellationToken);

    public void PushData(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload)
        => _inbox.Writer.TryWrite(new UpstreamDatagram(localPort, remote, payload));

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _inbox.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

internal sealed class NullPacketWriter : IPacketWriter
{
    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}

internal sealed class RecordingRouter : IFlowRouter
{
    private readonly object _gate = new();
    private readonly List<(FlowKey Flow, string? Domain)> _calls = new();

    public Func<FlowKey, string?, FlowDecision> Handler { get; set; } = static (_, _) => FlowDecision.Reject("default-deny");
    public (FlowKey Flow, string? Domain)[] Calls { get { lock (_gate) return _calls.ToArray(); } }

    public FlowDecision Decide(FlowKey flow, string? domain)
    {
        lock (_gate)
            _calls.Add((flow, domain));
        return Handler(flow, domain);
    }
}

internal sealed class RecordingFakeIpLookup : IFakeIpDomainLookup
{
    private readonly Dictionary<IpAddress, string> _domains = new();
    private int _calls;
    public Exception? Exception { get; set; }
    public int Calls => Volatile.Read(ref _calls);

    public void Map(string address, string domain) => _domains[IpAddress.Parse(address)] = domain;

    public bool TryGetDomain(IpAddress address, out string domain)
    {
        Interlocked.Increment(ref _calls);
        if (Exception is { } exception)
            throw exception;
        return _domains.TryGetValue(address, out domain!);
    }
}

internal sealed class RecordingDirectTcpConnector : IDirectTcpConnector, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<IPEndPoint> _calls = new();
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? _handler;
    private int _disposeCalls;

    public RecordingDirectTcpConnector(Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? handler = null) => _handler = handler;
    public IPEndPoint[] Calls { get { lock (_gate) return _calls.ToArray(); } }
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public ValueTask<Stream> ConnectAsync(IPEndPoint destination, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _calls.Add(destination);
        return _handler is null
            ? ValueTask.FromException<Stream>(new IOException("No direct test stream."))
            : _handler(destination, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        return ValueTask.CompletedTask;
    }
}

internal sealed class RecordingProxyTcpConnector : IProxyTcpConnector, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<(string Host, int Port)> _calls = new();
    private readonly Func<string, int, CancellationToken, ValueTask<Stream>>? _handler;
    private int _disposeCalls;

    public RecordingProxyTcpConnector(Func<string, int, CancellationToken, ValueTask<Stream>>? handler = null) => _handler = handler;
    public (string Host, int Port)[] Calls { get { lock (_gate) return _calls.ToArray(); } }
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public ValueTask<Stream> OpenTcpAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _calls.Add((host, port));
        return _handler is null
            ? ValueTask.FromException<Stream>(new IOException("No proxy test stream."))
            : _handler(host, port, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Maps any requested destination to a loopback echo port while recording the original request.</summary>
internal sealed class RedirectingDirectTcpConnector : IDirectTcpConnector
{
    private readonly IDirectTcpConnector _inner;
    private readonly IPEndPoint _loopbackTarget;
    private readonly object _gate = new();
    private readonly List<IPEndPoint> _requested = new();

    public RedirectingDirectTcpConnector(IDirectTcpConnector inner, int loopbackPort)
    {
        _inner = inner;
        _loopbackTarget = new IPEndPoint(IPAddress.Loopback, loopbackPort);
    }

    public IPEndPoint[] Requested { get { lock (_gate) return _requested.ToArray(); } }

    public ValueTask<Stream> ConnectAsync(IPEndPoint destination, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _requested.Add(destination);
        return _inner.ConnectAsync(_loopbackTarget, cancellationToken);
    }
}

internal static class Packets
{
    public static readonly IpAddress Client = IpAddress.Parse("10.0.0.2");
    public static readonly IpAddress Server = IpAddress.Parse("203.0.113.10");
    public static readonly IpAddress DnsServer = IpAddress.Parse("198.51.100.53");
    public static readonly IpAddress PublicV4 = IpAddress.Parse("192.0.2.10");
    public static readonly IpAddress FakeIpRange = IpAddress.Parse("198.18.0.0");

    public static byte[] Tcp(IpAddress source, int sourcePort, IpAddress destination, int destinationPort, TcpFlags flags, uint sequence, uint acknowledgment = 0, ReadOnlySpan<byte> payload = default)
        => IpPacketWriter.BuildTcp(IpVersion.IPv4, source, sourcePort, destination, destinationPort, sequence, acknowledgment, flags, payload: payload);

    public static byte[] Udp(IpAddress source, int sourcePort, IpAddress destination, int destinationPort, ReadOnlySpan<byte> payload)
        => IpPacketWriter.BuildUdp(IpVersion.IPv4, source, sourcePort, destination, destinationPort, payload);

    public static byte[] Bytes(int length, int seed = 1)
    {
        var bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(seed + i * 31);
        return bytes;
    }
}

internal sealed record TcpObservation(byte[] Packet, ParsedIpPacket Ip, ParsedTcpSegment Tcp)
{
    public byte[] Payload => Tcp.GetPayload(Packet).ToArray();
}

internal sealed record UdpObservation(byte[] Packet, ParsedIpPacket Ip, ParsedUdpDatagram Udp, byte[] Payload);

internal static class TestWire
{
    public const int DefaultTimeoutMs = 5000;

    public static async Task<(uint ClientNextSequence, uint ServerNextSequence)> CompleteHandshakeAsync(
        FakeTunDevice device,
        int clientPort,
        IpAddress destination,
        int destinationPort,
        uint clientInitialSequence = 1000,
        int timeoutMs = DefaultTimeoutMs)
    {
        device.Enqueue(Packets.Tcp(Packets.Client, clientPort, destination, destinationPort, TcpFlags.Syn, clientInitialSequence));
        TcpObservation synAck = await ReadTcpAsync(device, observation =>
            observation.Tcp.SourcePort == destinationPort
            && observation.Tcp.DestinationPort == clientPort
            && (observation.Tcp.Flags & (TcpFlags.Syn | TcpFlags.Ack)) == (TcpFlags.Syn | TcpFlags.Ack),
            timeoutMs).ConfigureAwait(false);
        Assert.Equal(clientInitialSequence + 1, synAck.Tcp.AcknowledgmentNumber);
        uint clientNext = clientInitialSequence + 1;
        uint serverNext = synAck.Tcp.SequenceNumber + 1;
        device.Enqueue(Packets.Tcp(Packets.Client, clientPort, destination, destinationPort, TcpFlags.Ack, clientNext, serverNext));
        return (clientNext, serverNext);
    }

    public static async Task<byte[]> ReadTcpPayloadAsync(
        FakeTunDevice device, int sourcePort, int destinationPort, int expectedLength, int timeoutMs = DefaultTimeoutMs)
    {
        using var collected = new MemoryStream();
        long deadline = Environment.TickCount64 + timeoutMs;
        while (collected.Length < expectedLength)
        {
            int remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
            TcpObservation observation = await ReadTcpAsync(device, item =>
                item.Tcp.SourcePort == sourcePort && item.Tcp.DestinationPort == destinationPort && item.Tcp.PayloadLength > 0,
                remaining).ConfigureAwait(false);
            byte[] payload = observation.Payload;
            collected.Write(payload, 0, payload.Length);
        }
        return collected.ToArray();
    }

    public static async Task<TcpObservation> ReadTcpAsync(FakeTunDevice device, Func<TcpObservation, bool> predicate, int timeoutMs = DefaultTimeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            byte[] packet = await ReadPacketAsync(device, deadline).ConfigureAwait(false);
            if (!IpPacketCodec.TryParse(packet, out ParsedIpPacket ip, out _))
                continue;
            if (ip.Protocol != IpProtocol.Tcp)
                continue;
            if (!TcpCodec.TryParse(packet, ip, out ParsedTcpSegment tcp, out _))
                continue;
            var observation = new TcpObservation(packet, ip, tcp);
            if (predicate(observation))
                return observation;
        }
    }

    public static async Task<UdpObservation> ReadUdpAsync(FakeTunDevice device, Func<UdpObservation, bool> predicate, int timeoutMs = DefaultTimeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            byte[] packet = await ReadPacketAsync(device, deadline).ConfigureAwait(false);
            if (!IpPacketCodec.TryParse(packet, out ParsedIpPacket ip, out _))
                continue;
            if (ip.Protocol != IpProtocol.Udp)
                continue;
            if (!UdpCodec.TryParse(packet, ip, out ParsedUdpDatagram udp, out _))
                continue;
            var observation = new UdpObservation(packet, ip, udp, udp.GetPayload(packet).ToArray());
            if (predicate(observation))
                return observation;
        }
    }

    private static async Task<byte[]> ReadPacketAsync(FakeTunDevice device, long deadline)
    {
        long remaining = deadline - Environment.TickCount64;
        if (remaining <= 0)
            throw new TimeoutException("Timed out waiting for device output.");
        try
        {
            return await device.ReadWrittenAsync((int)Math.Min(remaining, int.MaxValue)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("Timed out waiting for device output.");
        }
    }
}

internal static class TestWait
{
    public static async Task UntilAsync(Func<bool> condition, string because = "condition", int timeoutMs = 5000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for: {because}");
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    public static async Task WithTimeout(this Task task, int timeoutMs = 5000, string? what = null)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Timed out waiting for " + (what ?? "an operation") + ".");
        }
    }
}

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace TsubasaSharp.Client.Net.Tests;

public sealed class FakeClock : IClock
{
    public long NowMilliseconds { get; set; }
    public void Advance(TimeSpan by) => NowMilliseconds += (long)by.TotalMilliseconds;
    public void AdvanceMs(long ms) => NowMilliseconds += ms;
}

/// <summary>In-memory TUN device: enqueue packets to read; written packets land in a channel.</summary>
public sealed class FakeTunDevice : ITunDevice
{
    private readonly Channel<byte[]?> _reads = Channel.CreateUnbounded<byte[]?>();
    private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>();
    private int _readCalls;
    private int _writeCalls;
    private int _disposed;

    public Exception? ReadException { get; set; }
    public Exception? WriteException { get; set; }
    public bool Disposed => Volatile.Read(ref _disposed) != 0;
    public int ReadCalls => Volatile.Read(ref _readCalls);
    public int WriteCalls => Volatile.Read(ref _writeCalls);
    public int PendingWrites => _writes.Reader.Count;

    public void Enqueue(byte[] packet) => _reads.Writer.TryWrite(packet);
    public void Enqueue(ReadOnlySpan<byte> packet) => _reads.Writer.TryWrite(packet.ToArray());
    public void Close() => _reads.Writer.TryWrite(null);

    public async ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _readCalls);
        if (ReadException is { } ex) throw ex;
        byte[]? packet = await _reads.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (packet is null) return 0;
        if (packet.Length > buffer.Length) return -1;
        packet.CopyTo(buffer.Span[..packet.Length]);
        return packet.Length;
    }

    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (WriteException is { } ex) throw ex;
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
        return ValueTask.CompletedTask;
    }
}

public readonly record struct SentDatagram(int LocalPort, DatagramEndpoint Remote, byte[] Payload);

/// <summary>In-memory upstream datagram transport with reply injection and per-send hooks.</summary>
public sealed class FakeDatagramTransport : IDatagramTransport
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
        if (SendException is { } ex) throw ex;
        var item = new SentDatagram(localPort, remote, payload.ToArray());
        lock (_gate) _sent.Add(item);
        OnSend?.Invoke(this, item);
        return ValueTask.CompletedTask;
    }

    public SentDatagram[] Sent
    {
        get { lock (_gate) return _sent.ToArray(); }
    }

    public int SentCount
    {
        get { lock (_gate) return _sent.Count; }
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

    public void Push(UpstreamDatagram datagram)
    {
        if (!_inbox.Writer.TryWrite(datagram)) throw new InvalidOperationException("The transport inbox is completed.");
    }

    public void PushData(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload)
        => Push(new UpstreamDatagram(localPort, remote, payload));

    public void PushUnreachable(int localPort, DatagramEndpoint remote)
        => Push(new UpstreamDatagram(localPort, remote, ReadOnlyMemory<byte>.Empty, DatagramStatus.Unreachable));

    public void Complete() => _inbox.Writer.TryComplete();

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _inbox.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Collects packets written by UdpNat or a pipeline into a channel.</summary>
public sealed class FakePacketWriter : IPacketWriter
{
    private readonly Channel<byte[]> _packets = Channel.CreateUnbounded<byte[]>();
    private int _writes;

    public Exception? WriteException { get; set; }
    public int Writes => Volatile.Read(ref _writes);

    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        if (WriteException is { } ex) throw ex;
        Interlocked.Increment(ref _writes);
        _packets.Writer.TryWrite(packet.ToArray());
        return ValueTask.CompletedTask;
    }

    public async Task<byte[]> ReadAsync(int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        return await _packets.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
    }

    public bool TryRead([NotNullWhen(true)] out byte[]? packet) => _packets.Reader.TryRead(out packet);
}

public sealed class FakeRouter : IFlowRouter
{
    private readonly object _gate = new();
    private readonly List<FlowKey> _calls = new();

    public Func<FlowKey, string?, FlowDecision> Handler { get; set; } = static (_, _) => FlowDecision.Direct();
    public FlowKey[] Calls { get { lock (_gate) return _calls.ToArray(); } }
    public int CallCount { get { lock (_gate) return _calls.Count; } }

    public FlowDecision Decide(FlowKey flow, string? domain)
    {
        lock (_gate) _calls.Add(flow);
        return Handler(flow, domain);
    }
}

public sealed class FakeDnsInterceptor : IDnsInterceptor
{
    private readonly object _gate = new();
    private readonly List<(FlowKey Flow, byte[] Payload)> _requests = new();
    private int _calls;

    public Func<DnsInterceptRequest, ValueTask<ReadOnlyMemory<byte>?>> Handler { get; set; }
        = static _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);

    public int Calls => Volatile.Read(ref _calls);

    public (FlowKey Flow, byte[] Payload)[] Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public ValueTask<ReadOnlyMemory<byte>?> InterceptAsync(DnsInterceptRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        byte[] copy = request.Payload.ToArray();
        lock (_gate) _requests.Add((request.Flow, copy));
        return Handler(request);
    }
}

public sealed record TcpCapture(
    IpVersion Version,
    IpAddress SourceAddress,
    int SourcePort,
    IpAddress DestinationAddress,
    int DestinationPort,
    uint SequenceNumber,
    uint AcknowledgmentNumber,
    TcpFlags Flags,
    ushort Window,
    ushort UrgentPointer,
    byte HopLimit,
    byte TrafficClass,
    int HeaderLength,
    byte[] Options,
    byte[] Payload,
    int RawLength);

public sealed class FakeTcpTerminator : ITcpTerminator
{
    private readonly object _gate = new();
    private readonly List<TcpCapture> _captures = new();
    private int _calls;

    public Func<TcpPacketInfo, ValueTask<TcpTerminationResult>> Handler { get; set; }
        = static _ => ValueTask.FromResult(TcpTerminationResult.Empty);

    public int Calls => Volatile.Read(ref _calls);
    public TcpCapture[] Captures { get { lock (_gate) return _captures.ToArray(); } }

    public ValueTask<TcpTerminationResult> HandlePacketAsync(TcpPacketInfo packet, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        var capture = new TcpCapture(
            packet.Version,
            packet.SourceAddress,
            packet.SourcePort,
            packet.DestinationAddress,
            packet.DestinationPort,
            packet.SequenceNumber,
            packet.AcknowledgmentNumber,
            packet.Flags,
            packet.Window,
            packet.UrgentPointer,
            packet.HopLimit,
            packet.TrafficClass,
            packet.HeaderLength,
            packet.Options.ToArray(),
            packet.Payload.ToArray(),
            packet.RawPacket.Length);
        lock (_gate) _captures.Add(capture);
        return Handler(packet);
    }
}

public static class Packets
{
    public const int EchoPort = 9000;
    public static readonly IpAddress ClientA = IpAddress.Parse("10.0.0.2");
    public static readonly IpAddress ClientB = IpAddress.Parse("10.0.0.3");
    public static readonly IpAddress ClientV6 = IpAddress.Parse("2001:db8:1::2");
    public static readonly IpAddress Server = IpAddress.Parse("203.0.113.10");
    public static readonly IpAddress ServerV6 = IpAddress.Parse("2001:db8:2::10");
    public static readonly IpAddress DnsServer = IpAddress.Parse("198.51.100.53");
    public static readonly IpAddress PublicV4 = IpAddress.Parse("192.0.2.10");

    public static byte[] Udp4(IpAddress source, int sourcePort, IpAddress destination, int destinationPort, ReadOnlySpan<byte> payload)
        => IpPacketWriter.BuildUdp(IpVersion.IPv4, source, sourcePort, destination, destinationPort, payload);

    public static byte[] Udp6(IpAddress source, int sourcePort, IpAddress destination, int destinationPort, ReadOnlySpan<byte> payload)
        => IpPacketWriter.BuildUdp(IpVersion.IPv6, source, sourcePort, destination, destinationPort, payload);

    public static byte[] Tcp4(IpAddress source, int sourcePort, IpAddress destination, int destinationPort, uint seq, uint ack, TcpFlags flags, ReadOnlySpan<byte> payload = default, ReadOnlySpan<byte> options = default, ushort window = 65535)
        => IpPacketWriter.BuildTcp(IpVersion.IPv4, source, sourcePort, destination, destinationPort, seq, ack, flags, window, payload, options);

    public static byte[] Tcp6(IpAddress source, int sourcePort, IpAddress destination, int destinationPort, uint seq, uint ack, TcpFlags flags, ReadOnlySpan<byte> payload = default, ReadOnlySpan<byte> options = default, ushort window = 65535)
        => IpPacketWriter.BuildTcp(IpVersion.IPv6, source, sourcePort, destination, destinationPort, seq, ack, flags, window, payload, options);

    public static (ParsedIpPacket Ip, ParsedUdpDatagram Udp, byte[] Payload) DecodeUdp(byte[] packet)
    {
        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip);
        return (ip, udp, packet.AsSpan(udp.PayloadOffset, udp.PayloadLength).ToArray());
    }

    public static (ParsedIpPacket Ip, ParsedTcpSegment Tcp, byte[] Payload) DecodeTcp(byte[] packet)
    {
        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        ParsedTcpSegment tcp = TcpCodec.Parse(packet, ip);
        return (ip, tcp, packet.AsSpan(tcp.PayloadOffset, tcp.PayloadLength).ToArray());
    }

    public static byte[] Bytes(int length, int seed = 1)
    {
        var bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(seed + i * 31);
        return bytes;
    }

    /// <summary>Copies a UDP IPv4 packet and flips a payload byte so the transport checksum no longer matches.</summary>
    public static byte[] CorruptUdpPayload(byte[] ipv4UdpPacket)
    {
        ParsedIpPacket ip = IpPacketCodec.Parse(ipv4UdpPacket);
        byte[] copy = (byte[])ipv4UdpPacket.Clone();
        copy[ip.PayloadOffset + UdpCodec.HeaderLength] ^= 0x5A;
        return copy;
    }

    /// <summary>Copies an IPv4 packet, sets fragment flags/offset (DF cleared) and recomputes the header checksum.</summary>
    public static byte[] WithIPv4Fragment(byte[] ipv4Packet, bool moreFragments, int fragmentOffset)
    {
        byte[] copy = (byte[])ipv4Packet.Clone();
        ushort field = (ushort)((moreFragments ? 0x2000 : 0) | (fragmentOffset >> 3));
        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(6), field);
        copy[10] = 0;
        copy[11] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(10), InternetChecksum.Compute(copy.AsSpan(0, 20)));
        return copy;
    }

    /// <summary>Recomputes the IPv4 header checksum after mutating header fields.</summary>
    public static void FixIPv4HeaderChecksum(byte[] ipv4Packet)
    {
        ipv4Packet[10] = 0;
        ipv4Packet[11] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(ipv4Packet.AsSpan(10), InternetChecksum.Compute(ipv4Packet.AsSpan(0, 20)));
    }
}

public static class TestWait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 5000, string because = "condition")
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new Xunit.Sdk.XunitException($"Timed out after {timeoutMs} ms waiting for: {because}");
            await Task.Delay(2);
        }
    }
}

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Xunit;

namespace TsubasaSharp.Streams.Tests;

internal static class TestDefaults
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    public static StreamMuxOptions Manual(StreamMuxRole role, int maxStreams = 8, int? maxPendingAccepts = null, int windowChunks = 16, int maxSendBufferBytes = 256 * 1024, TimeProvider? timeProvider = null) => new()
    {
        Role = role,
        MaxStreams = maxStreams,
        MaxPendingAccepts = Math.Min(maxStreams, maxPendingAccepts ?? 8),
        WindowChunks = windowChunks,
        MaxSendBufferBytes = maxSendBufferBytes,
        RetransmitTimeout = TimeSpan.FromSeconds(10),
        MaxRetransmitTimeout = TimeSpan.FromSeconds(10),
        TickInterval = TimeSpan.FromMilliseconds(100),
        OpenTimeout = TimeSpan.FromSeconds(10),
        TimeProvider = timeProvider ?? TimeProvider.System,
    };

    public static StreamMuxOptions Networked(StreamMuxRole role, int maxStreams = 32, int? maxPendingAccepts = null, int windowChunks = 32, int maxSendBufferBytes = 256 * 1024, int rtoMs = 40, int maxRtoMs = 500, int tickMs = 5) => new()
    {
        Role = role,
        MaxStreams = maxStreams,
        MaxPendingAccepts = Math.Min(maxStreams, maxPendingAccepts ?? 32),
        WindowChunks = windowChunks,
        MaxSendBufferBytes = maxSendBufferBytes,
        RetransmitTimeout = TimeSpan.FromMilliseconds(rtoMs),
        MaxRetransmitTimeout = TimeSpan.FromMilliseconds(maxRtoMs),
        TickInterval = TimeSpan.FromMilliseconds(tickMs),
        OpenTimeout = TimeSpan.FromSeconds(5),
    };

    public static byte[] Bytes(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }
}

internal static class TestAsync
{
    public static async Task<T> WithDeadline<T>(this Task<T> task, string what, TimeSpan? timeout = null)
    {
        try
        {
            return await task.WaitAsync(timeout ?? TestDefaults.Deadline).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Timed out after {timeout ?? TestDefaults.Deadline} waiting for: {what}");
        }
    }

    public static async Task WithDeadline(this Task task, string what, TimeSpan? timeout = null)
    {
        try
        {
            await task.WaitAsync(timeout ?? TestDefaults.Deadline).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Timed out after {timeout ?? TestDefaults.Deadline} waiting for: {what}");
        }
    }

    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 15000)
    {
        var started = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - started > timeoutMs)
                throw new TimeoutException($"Condition not reached in {timeoutMs} ms: {what}");
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    public static async Task<byte[]> ReadToEndAsync(Stream stream, int bufferSize = 32 * 1024)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[bufferSize];
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("ReadAsync until EOF").ConfigureAwait(false);
            if (read == 0) return ms.ToArray();
            ms.Write(buffer, 0, read);
        }
    }

    public static void AssertBytesEqual(byte[] expected, byte[] actual)
    {
        Assert.True(expected.Length == actual.Length, $"Length mismatch: expected {expected.Length}, got {actual.Length}.");
        Assert.True(expected.AsSpan().SequenceEqual(actual), "Payload bytes differ.");
    }
}

internal sealed class PacketOutbox
{
    private readonly ConcurrentQueue<byte[]> _queue = new();

    public int Count => _queue.Count;

    public void Add(ReadOnlyMemory<byte> packet) => _queue.Enqueue(packet.ToArray());

    public List<byte[]> Drain()
    {
        var packets = new List<byte[]>();
        while (_queue.TryDequeue(out byte[]? packet))
        {
            if (packet is not null) packets.Add(packet);
        }
        return packets;
    }
}

/// <summary>In-memory, seeded datagram network: loss, duplication, per-packet delays (hence reordering), and an optional drop filter.</summary>
internal sealed class FaultDatagramNetwork : IAsyncDisposable
{
    private sealed class PendingPacket
    {
        public long DueTicks { get; init; }
        public long Order { get; init; }
        public int To { get; init; }
        public byte[] Data { get; init; } = Array.Empty<byte>();
    }

    private readonly object _gate = new();
    private readonly List<PendingPacket> _pending = new();
    private readonly StreamMux?[] _endpoints = new StreamMux?[2];
    private readonly Dictionary<(int To, uint StreamId), ulong> _maxDataSeq = new();
    private readonly Random _random;
    private readonly double _lossRate;
    private readonly double _duplicateRate;
    private readonly int _maxDelayMs;
    private readonly Func<int, byte[], bool>? _filter;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private long _order;
    private int _sent;
    private int _dropped;
    private int _duplicated;
    private int _delivered;
    private int _reorderedData;
    private Exception? _deliveryFault;

    public FaultDatagramNetwork(int seed = 1, double lossRate = 0, double duplicateRate = 0, int maxDelayMs = 0, Func<int, byte[], bool>? filter = null)
    {
        _random = new Random(seed);
        _lossRate = lossRate;
        _duplicateRate = duplicateRate;
        _maxDelayMs = maxDelayMs;
        _filter = filter;
        _loop = Task.Run(DeliveryLoopAsync);
    }

    public int Sent => Volatile.Read(ref _sent);
    public int Dropped => Volatile.Read(ref _dropped);
    public int Duplicated => Volatile.Read(ref _duplicated);
    public int Delivered => Volatile.Read(ref _delivered);
    public int ReorderedDataPackets => Volatile.Read(ref _reorderedData);

    public void Register(int index, StreamMux mux)
    {
        lock (_gate) _endpoints[index] = mux;
        _signal.Release();
    }

    public void Send(int from, ReadOnlyMemory<byte> packet)
    {
        byte[] bytes = packet.ToArray();
        Interlocked.Increment(ref _sent);
        lock (_gate)
        {
            if (_filter is not null && !_filter(from, bytes))
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            if (_lossRate > 0 && _random.NextDouble() < _lossRate)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            long now = Environment.TickCount64;
            EnqueueLocked(from, bytes, now);
            if (_duplicateRate > 0 && _random.NextDouble() < _duplicateRate)
            {
                Interlocked.Increment(ref _duplicated);
                EnqueueLocked(from, bytes, now);
            }
        }
        _signal.Release();
    }

    private void EnqueueLocked(int from, byte[] data, long now)
    {
        int delay = _maxDelayMs > 0 ? _random.Next(0, _maxDelayMs + 1) : 0;
        _pending.Add(new PendingPacket { DueTicks = now + delay, Order = _order++, To = 1 - from, Data = data });
    }

    private async Task DeliveryLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var batch = new List<(int To, byte[] Data)>();
                int waitMs = 50;
                lock (_gate)
                {
                    long now = Environment.TickCount64;
                    long earliest = long.MaxValue;
                    for (int i = 0; i < _pending.Count;)
                    {
                        var item = _pending[i];
                        if (_endpoints[item.To] is null)
                        {
                            earliest = Math.Min(earliest, now + 5);
                            i++;
                            continue;
                        }
                        if (item.DueTicks <= now)
                        {
                            _pending.RemoveAt(i);
                            batch.Add((item.To, item.Data));
                            continue;
                        }
                        earliest = Math.Min(earliest, item.DueTicks);
                        i++;
                    }
                    waitMs = earliest == long.MaxValue ? 50 : (int)Math.Clamp(earliest - now, 1, 50);
                }
                foreach (var (to, data) in batch)
                {
                    StreamMux? target = _endpoints[to];
                    if (target is null) continue;
                    TrackDataOrder(to, data);
                    Interlocked.Increment(ref _delivered);
                    try
                    {
                        target.ReceivePacket(data);
                    }
                    catch (Exception ex)
                    {
                        _deliveryFault ??= ex;
                    }
                }
                if (batch.Count == 0)
                {
                    try
                    {
                        await _signal.WaitAsync(waitMs, _cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void TrackDataOrder(int to, byte[] packet)
    {
        if (packet.Length < 22 || packet[5] != 4) return;
        uint id = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8, 4));
        ulong seq = BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(14, 8));
        var key = (to, id);
        if (_maxDataSeq.TryGetValue(key, out ulong max) && seq < max) Interlocked.Increment(ref _reorderedData);
        else _maxDataSeq[key] = seq;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _signal.Release();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _cts.Dispose();
        _signal.Dispose();
        if (_deliveryFault is not null)
            throw new InvalidOperationException("ReceivePacket threw inside the simulator delivery loop.", _deliveryFault);
    }
}

internal static class ManualMux
{
    public static (StreamMux Mux, PacketOutbox Outbox) Create(StreamMuxOptions options)
    {
        var outbox = new PacketOutbox();
        var mux = new StreamMux(packet => outbox.Add(packet), options);
        return (mux, outbox);
    }

    public static List<byte[]> DeliverAll(PacketOutbox from, StreamMux to)
    {
        var packets = from.Drain();
        foreach (byte[] packet in packets) to.ReceivePacket(packet);
        return packets;
    }

    public static async Task<(MuxStream Client, MuxStream Server)> OpenAsync(
        StreamMux client, PacketOutbox clientOutbox, StreamMux server, PacketOutbox serverOutbox, string host = "echo.example", int port = 8443)
    {
        var openTask = client.OpenAsync(host, port).AsTask();
        var openPackets = clientOutbox.Drain();
        var openPacket = Assert.Single(openPackets);
        Assert.Equal(Wire.TypeOpen, Wire.Type(openPacket));
        server.ReceivePacket(openPacket);
        var accepted = await server.AcceptStreamAsync().AsTask().WithDeadline("AcceptStreamAsync").ConfigureAwait(false);
        Assert.Equal(host, accepted.TargetHost);
        Assert.Equal(port, accepted.TargetPort);
        accepted.AcceptOpen();
        var ackPackets = serverOutbox.Drain();
        var ackPacket = Assert.Single(ackPackets);
        Assert.Equal(Wire.TypeOpenAck, Wire.Type(ackPacket));
        client.ReceivePacket(ackPacket);
        var clientStream = await openTask.WithDeadline("OpenAsync").ConfigureAwait(false);
        return (clientStream, accepted);
    }

    public static async Task<(MuxStream Client, MuxStream Server)> OpenNetworkAsync(
        StreamMux client, StreamMux server, string host = "echo.example", int port = 8443)
    {
        var openTask = client.OpenAsync(host, port).AsTask();
        var accepted = await server.AcceptStreamAsync().AsTask().WithDeadline("AcceptStreamAsync").ConfigureAwait(false);
        Assert.Equal(host, accepted.TargetHost);
        Assert.Equal(port, accepted.TargetPort);
        accepted.AcceptOpen();
        var clientStream = await openTask.WithDeadline("OpenAsync").ConfigureAwait(false);
        return (clientStream, accepted);
    }
}

/// <summary>Raw TSMS/1 packet builder/parser used by tests to exercise wire validation.</summary>
internal static class Wire
{
    public const int HeaderSize = 14;
    public const byte TypeOpen = 1;
    public const byte TypeOpenAck = 2;
    public const byte TypeOpenReject = 3;
    public const byte TypeData = 4;
    public const byte TypeAck = 5;
    public const byte TypeReset = 6;
    public const byte FlagFin = 1;

    public static byte[] Header(byte type, byte flags, uint streamId, int bodyLength, byte version = 1, byte reserved = 0, string magic = "TSMS")
    {
        var packet = new byte[HeaderSize];
        Encoding.ASCII.GetBytes(magic, packet.AsSpan(0, 4));
        packet[4] = version;
        packet[5] = type;
        packet[6] = flags;
        packet[7] = reserved;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), streamId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12, 2), (ushort)bodyLength);
        return packet;
    }

    public static byte[] Packet(byte type, byte flags, uint streamId, ReadOnlySpan<byte> body, byte version = 1, byte reserved = 0, string magic = "TSMS")
    {
        byte[] packet = new byte[HeaderSize + body.Length];
        Header(type, flags, streamId, body.Length, version, reserved, magic).CopyTo(packet, 0);
        body.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    public static byte[] OpenBody(string host, int port = 443)
    {
        byte[] hostBytes = Encoding.UTF8.GetBytes(host);
        var body = new byte[3 + hostBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(0, 2), checked((ushort)port));
        body[2] = checked((byte)hostBytes.Length);
        hostBytes.CopyTo(body.AsSpan(3));
        return body;
    }

    public static byte[] Open(uint streamId, string host, int port = 443) =>
        Packet(TypeOpen, 0, streamId, OpenBody(host, port));

    public static byte[] OpenAck(uint streamId) => Packet(TypeOpenAck, 0, streamId, ReadOnlySpan<byte>.Empty);

    public static byte[] OpenReject(uint streamId, byte reason) => Packet(TypeOpenReject, 0, streamId, new[] { reason });

    public static byte[] DataBody(ulong seq, ReadOnlySpan<byte> payload, bool fin = false)
    {
        var body = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(0, 8), seq);
        payload.CopyTo(body.AsSpan(8));
        return body;
    }

    public static byte[] Data(uint streamId, ulong seq, ReadOnlySpan<byte> payload, bool fin = false, byte extraFlags = 0) =>
        Packet(TypeData, (byte)((fin ? FlagFin : 0) | extraFlags), streamId, DataBody(seq, payload, fin));

    public static byte[] AckBody(ulong ackSeq, ulong releasedSeq, params (ulong Start, ulong End)[] ranges)
    {
        var body = new byte[17 + ranges.Length * 16];
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(0, 8), ackSeq);
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(8, 8), releasedSeq);
        body[16] = checked((byte)ranges.Length);
        for (int i = 0; i < ranges.Length; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(17 + i * 16, 8), ranges[i].Start);
            BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(25 + i * 16, 8), ranges[i].End);
        }
        return body;
    }

    public static byte[] Ack(uint streamId, ulong ackSeq, ulong releasedSeq, params (ulong Start, ulong End)[] ranges) =>
        Packet(TypeAck, 0, streamId, AckBody(ackSeq, releasedSeq, ranges));

    public static byte[] Reset(uint streamId, byte reason) => Packet(TypeReset, 0, streamId, new[] { reason });

    public static byte Type(ReadOnlySpan<byte> packet) => packet[5];
    public static byte Flags(ReadOnlySpan<byte> packet) => packet[6];
    public static uint StreamId(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4));
    public static ushort BodyLength(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(12, 2));
    public static ulong Seq(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(14, 8));
}

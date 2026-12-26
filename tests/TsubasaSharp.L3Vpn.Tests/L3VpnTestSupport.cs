using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.L3Vpn.Tests;

internal static class L3VpnTestPackets
{
    public static readonly IPAddress ClientV4 = IPAddress.Parse("10.0.0.2");
    public static readonly IPAddress ClientV6 = IPAddress.Parse("fd00::2");
    public static readonly IPAddress OtherClientV4 = IPAddress.Parse("10.0.0.3");
    public static readonly IPAddress GatewayV4 = IPAddress.Parse("10.0.0.254");
    public static readonly IPAddress GatewayV6 = IPAddress.Parse("fd00::254");
    public static readonly IPAddress ServerV4 = IPAddress.Parse("203.0.113.10");
    public static readonly IPAddress ServerV6 = IPAddress.Parse("2001:db8::10");

    public static byte[] Udp(IPAddress source, int sourcePort, IPAddress destination, int destinationPort, ReadOnlySpan<byte> payload, byte hopLimit = 64)
    {
        if (source.AddressFamily != destination.AddressFamily) throw new ArgumentException("Address families must match.");
        var udp = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(udp, checked((ushort)sourcePort));
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(2), checked((ushort)destinationPort));
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(4), checked((ushort)udp.Length));
        payload.CopyTo(udp.AsSpan(8));
        ushort checksum = TransportChecksum(source, destination, 17, udp);
        if (checksum == 0) checksum = 0xFFFF;
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(6), checksum);
        return source.AddressFamily == AddressFamily.InterNetwork
            ? RawIpv4(source, destination, 17, udp, ttl: hopLimit)
            : RawIpv6(source, destination, 17, udp, hopLimit);
    }

    public static byte[] RawIpv4(IPAddress source, IPAddress destination, byte protocol, ReadOnlySpan<byte> payload, ushort identification = 1, byte ttl = 64, ushort fragmentField = 0)
    {
        if (source.AddressFamily != AddressFamily.InterNetwork || destination.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("IPv4 addresses are required.");
        var packet = new byte[20 + payload.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), checked((ushort)packet.Length));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), identification);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), fragmentField);
        packet[8] = ttl;
        packet[9] = protocol;
        source.GetAddressBytes().CopyTo(packet, 12);
        destination.GetAddressBytes().CopyTo(packet, 16);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), L3VpnPacketCodec.ComputeChecksum(packet.AsSpan(0, 20)));
        payload.CopyTo(packet.AsSpan(20));
        return packet;
    }

    public static byte[] RawIpv6(IPAddress source, IPAddress destination, byte nextHeader, ReadOnlySpan<byte> payload, byte hopLimit = 64)
    {
        if (source.AddressFamily != AddressFamily.InterNetworkV6 || destination.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException("IPv6 addresses are required.");
        var packet = new byte[40 + payload.Length];
        packet[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), checked((ushort)payload.Length));
        packet[6] = nextHeader;
        packet[7] = hopLimit;
        source.GetAddressBytes().CopyTo(packet, 8);
        destination.GetAddressBytes().CopyTo(packet, 24);
        payload.CopyTo(packet.AsSpan(40));
        return packet;
    }

    public static byte[] IcmpEcho(IPAddress source, IPAddress destination, ushort identifier, ushort sequence, ReadOnlySpan<byte> payload, byte hopLimit = 64)
    {
        bool ipv4 = source.AddressFamily == AddressFamily.InterNetwork;
        if (destination.AddressFamily != source.AddressFamily) throw new ArgumentException("Address families must match.");
        var icmp = new byte[8 + payload.Length];
        icmp[0] = ipv4 ? (byte)8 : (byte)128;
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(4), identifier);
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(6), sequence);
        payload.CopyTo(icmp.AsSpan(8));
        ushort checksum = ipv4
            ? L3VpnPacketCodec.ComputeChecksum(icmp)
            : TransportChecksum(source, destination, 58, icmp);
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(2), checksum);
        return ipv4
            ? RawIpv4(source, destination, 1, icmp, ttl: hopLimit)
            : RawIpv6(source, destination, 58, icmp, hopLimit);
    }

    public static byte[] FragmentIpv4(IPAddress source, IPAddress destination, byte protocol, ushort identification, int fragmentOffsetBytes, bool moreFragments, ReadOnlySpan<byte> fragmentPayload, byte ttl = 64)
    {
        if (fragmentOffsetBytes < 0 || fragmentOffsetBytes % 8 != 0 || fragmentOffsetBytes / 8 > 0x1FFF)
            throw new ArgumentOutOfRangeException(nameof(fragmentOffsetBytes));
        ushort field = (ushort)((fragmentOffsetBytes / 8) | (moreFragments ? 0x2000 : 0));
        return RawIpv4(source, destination, protocol, fragmentPayload, identification, ttl, field);
    }

    public static byte[] FragmentIpv6(IPAddress source, IPAddress destination, byte nextHeader, uint identification, int fragmentOffsetBytes, bool moreFragments, ReadOnlySpan<byte> fragmentPayload, byte hopLimit = 64)
    {
        if (fragmentOffsetBytes < 0 || fragmentOffsetBytes % 8 != 0 || fragmentOffsetBytes / 8 > 0x1FFF)
            throw new ArgumentOutOfRangeException(nameof(fragmentOffsetBytes));
        var fragment = new byte[8 + fragmentPayload.Length];
        fragment[0] = nextHeader;
        ushort field = (ushort)((fragmentOffsetBytes & 0xFFF8) | (moreFragments ? 1 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(fragment.AsSpan(2), field);
        BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(4), identification);
        fragmentPayload.CopyTo(fragment.AsSpan(8));
        return RawIpv6(source, destination, 44, fragment, hopLimit);
    }

    internal static ushort TransportChecksum(IPAddress source, IPAddress destination, byte protocol, ReadOnlySpan<byte> payload)
    {
        bool ipv4 = source.AddressFamily == AddressFamily.InterNetwork;
        int pseudoLength = ipv4 ? 12 : 40;
        var buffer = new byte[pseudoLength + payload.Length];
        source.GetAddressBytes().CopyTo(buffer, 0);
        destination.GetAddressBytes().CopyTo(buffer, ipv4 ? 4 : 16);
        if (ipv4)
        {
            buffer[9] = protocol;
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(10), checked((ushort)payload.Length));
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(32), checked((uint)payload.Length));
            buffer[39] = protocol;
        }
        payload.CopyTo(buffer.AsSpan(pseudoLength));
        return L3VpnPacketCodec.ComputeChecksum(buffer);
    }
}

internal static class L3VpnTestWait
{
    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }
}

internal sealed class RecordingL3VpnForwarder : IL3VpnPacketForwarder
{
    private readonly object _gate = new();
    private readonly List<(byte[] Packet, IL3VpnReturnPath ReturnPath, L3VpnPacket Parsed)> _packets = new();

    public Func<ReadOnlyMemory<byte>, IL3VpnReturnPath, CancellationToken, ValueTask>? Handler { get; set; }

    public (byte[] Packet, IL3VpnReturnPath ReturnPath, L3VpnPacket Parsed)[] Packets
    {
        get { lock (_gate) return _packets.ToArray(); }
    }

    public async ValueTask ForwardAsync(ReadOnlyMemory<byte> packet, IL3VpnReturnPath returnPath, CancellationToken cancellationToken = default)
    {
        if (!L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out string? error))
            throw new InvalidOperationException(error);
        lock (_gate) _packets.Add((packet.ToArray(), returnPath, parsed));
        if (Handler is { } handler) await handler(packet, returnPath, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Two real TCP loopback streams for bidirectional Stream tests.</summary>
internal sealed class TestStreamPair : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly TcpClient _server;

    private TestStreamPair(TcpClient client, TcpClient server)
    {
        _client = client;
        _server = server;
        Client = client.GetStream();
        Server = server.GetStream();
    }

    public Stream Client { get; }
    public Stream Server { get; }

    public static async Task<TestStreamPair> CreateAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            Task connect = client.ConnectAsync(IPAddress.Loopback, port);
            TcpClient server = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            await connect.ConfigureAwait(false);
            server.NoDelay = true;
            return new TestStreamPair(client, server);
        }
        finally
        {
            listener.Stop();
        }
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _server.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Read-only stream that returns at most one byte per read to exercise framing partial reads.</summary>
internal sealed class ChunkedReadStream : Stream
{
    private readonly byte[] _data;
    private readonly int _chunkSize;
    private int _offset;

    public ChunkedReadStream(byte[] data, int chunkSize)
    {
        _data = data;
        _chunkSize = chunkSize;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _data.Length;
    public override long Position { get => _offset; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        int count = Math.Min(Math.Min(buffer.Length, _chunkSize), _data.Length - _offset);
        if (count <= 0) return 0;
        _data.AsSpan(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(buffer.Span));
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();
}

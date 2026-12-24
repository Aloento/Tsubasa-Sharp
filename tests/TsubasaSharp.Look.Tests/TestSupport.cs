using System.Buffers.Binary;
using System.Text;

namespace TsubasaSharp.Look.Tests;

/// <summary>Deterministic pseudo-random source: fills with a repeating byte sequence and returns a fixed NextInt.</summary>
internal sealed class SequenceRandom : ILookRandom
{
    private readonly byte _seed;
    private readonly int _nextIntValue;
    private long _counter;

    public SequenceRandom(byte seed = 0x5a, int nextIntValue = 0)
    {
        _seed = seed;
        _nextIntValue = nextIntValue;
    }

    public int FillCalls { get; private set; }

    public void Fill(Span<byte> destination)
    {
        FillCalls++;
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = unchecked((byte)(_seed + (_counter % 197)));
            _counter++;
        }
    }

    public int NextInt(int maxExclusive)
    {
        if (maxExclusive <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxExclusive));
        return _nextIntValue % maxExclusive;
    }
}

internal sealed class FixedTimeProvider : TimeProvider
{
    public FixedTimeProvider(DateTimeOffset now) => Now = now;

    public DateTimeOffset Now { get; set; }

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Constructs real-shaped TLS 1.3 ServerHello messages for tests and the loopback mock site.</summary>
internal static class TestTls
{
    public static byte[] ServerHello(ushort suite = 0x1301, ushort group = 0x11ec, int keyShareLength = 32, int sessionIdLength = 32)
    {
        if (sessionIdLength is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(sessionIdLength));
        var extensions = new ByteBuffer(64 + keyShareLength);
        extensions.WriteUInt16(0x002b); // supported_versions
        extensions.WriteUInt16(2);
        extensions.WriteUInt16(0x0304); // TLS 1.3
        extensions.WriteUInt16(0x0033); // key_share
        extensions.WriteUInt16((ushort)(4 + keyShareLength));
        extensions.WriteUInt16(group);
        extensions.WriteUInt16((ushort)keyShareLength);
        var share = new byte[keyShareLength];
        for (int i = 0; i < share.Length; i++)
            share[i] = unchecked((byte)(i * 7 + 3));
        extensions.WriteBytes(share);

        var body = new ByteBuffer(128 + sessionIdLength + keyShareLength);
        body.WriteUInt16(0x0303); // legacy_version
        for (int i = 0; i < 32; i++)
            body.WriteByte(unchecked((byte)(0x30 + i))); // not the HelloRetryRequest magic
        body.WriteByte((byte)sessionIdLength);
        for (int i = 0; i < sessionIdLength; i++)
            body.WriteByte(unchecked((byte)(0xa0 + i)));
        body.WriteUInt16(suite);
        body.WriteByte(0); // compression_method
        body.WriteUInt16((ushort)extensions.Length);
        body.WriteBytes(extensions.WrittenSpan);

        var message = new ByteBuffer(4 + body.Length);
        message.WriteByte(0x02); // HandshakeType.server_hello
        message.WriteUInt24(body.Length);
        message.WriteBytes(body.WrittenSpan);
        return message.ToArray();
    }

    public static int ExpectedServerHelloLength(int keyShareLength, int sessionIdLength = 32) =>
        4 + 2 + 32 + 1 + sessionIdLength + 2 + 1 + 2 + (4 + 2) + (4 + 4 + keyShareLength);
}

internal static class ShapeFactory
{
    public static readonly byte[] ClientDcid = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
    public static readonly byte[] ClientScid = [];
    public static readonly byte[] ServerScid = [0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8];
    public static readonly byte[] HpKey = [0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f];

    /// <summary>
    /// Synthetic six-datagram shape whose sizes (40, 1250 x4, 1118 = 6158) match the
    /// arithmetic example in the ADR issue comment. Packet classes are synthetic:
    /// Initial ACK, Initial carrying the whole ServerHello, 3 Handshakes, 1 short header.
    /// It is not a capture.
    /// </summary>
    public static LookFirstFlightShape BaseServerShape() => new([
        new LookDatagramShape(40, [LookPacketShape.Of(QuicPacketClass.Initial, 40, acknowledges: true)], 0),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: false, new CryptoRange(0, 0))], 1.25),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)], 2.5),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)], 3.75),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 1250)], 5),
        new LookDatagramShape(1118, [LookPacketShape.Of(QuicPacketClass.Handshake, 1118)], 6.25),
    ]);

    public static LookFirstFlightShape MinimalSample() => new([
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0))]),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
    ]);

    public static LookServerHandshakeMaterial Material(byte[] hello, int replyLength = 64) => new()
    {
        ServerHello = hello,
        ReplyBody = ReplyBody(replyLength),
        ClientDestinationConnectionId = ClientDcid.ToArray(),
        ClientSourceConnectionId = [],
        ServerSourceConnectionId = ServerScid.ToArray(),
        HandshakeProtectionKey = HpKey.ToArray(),
        AcknowledgedPacketNumber = 1,
    };

    public static byte[] ReplyBody(int length)
    {
        byte[] body = new byte[length];
        for (int i = 0; i < body.Length; i++)
            body[i] = unchecked((byte)(0xc0 + (i % 29)));
        return body;
    }

    public static byte[] Hello(int keyShareLength = 32, ushort suite = 0x1301, ushort group = 0x11ec) =>
        TestTls.ServerHello(suite, group, keyShareLength);
}

/// <summary>Parsed view of a TLS ClientHello, enough to assert the hybrid keyshare and extensions.</summary>
internal static class ClientHelloParser
{
    public static Dictionary<ushort, byte[]> Extensions(byte[] hello)
    {
        if (hello.Length < 4 || hello[0] != 0x01)
            throw new InvalidOperationException("Not a ClientHello.");
        int bodyLength = (hello[1] << 16) | (hello[2] << 8) | hello[3];
        if (bodyLength + 4 != hello.Length)
            throw new InvalidOperationException("ClientHello length mismatch.");
        int p = 4;
        p += 2; // legacy_version
        p += 32; // random
        int sessionId = hello[p++];
        p += sessionId;
        int suites = BinaryPrimitives.ReadUInt16BigEndian(hello.AsSpan(p));
        p += 2 + suites;
        int compression = hello[p++];
        p += compression;
        int extLength = BinaryPrimitives.ReadUInt16BigEndian(hello.AsSpan(p));
        p += 2;
        if (p + extLength != hello.Length)
            throw new InvalidOperationException("ClientHello extensions length mismatch.");
        var result = new Dictionary<ushort, byte[]>();
        int end = p + extLength;
        while (p < end)
        {
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(hello.AsSpan(p));
            int length = BinaryPrimitives.ReadUInt16BigEndian(hello.AsSpan(p + 2));
            p += 4;
            if (p + length > end)
                throw new InvalidOperationException("Truncated ClientHello extension.");
            result[type] = hello.AsSpan(p, length).ToArray();
            p += length;
        }
        return result;
    }

    public static ushort[] Groups(byte[] extensionData)
    {
        ushort listLength = BinaryPrimitives.ReadUInt16BigEndian(extensionData);
        if (listLength + 2 != extensionData.Length)
            throw new InvalidOperationException("supported_groups length mismatch.");
        var groups = new ushort[listLength / 2];
        for (int i = 0; i < groups.Length; i++)
            groups[i] = BinaryPrimitives.ReadUInt16BigEndian(extensionData.AsSpan(2 + i * 2));
        return groups;
    }

    public static (ushort Group, int Length, int Offset)[] KeyShares(byte[] extensionData)
    {
        ushort listLength = BinaryPrimitives.ReadUInt16BigEndian(extensionData);
        if (listLength + 2 != extensionData.Length)
            throw new InvalidOperationException("key_share length mismatch.");
        var shares = new List<(ushort, int, int)>();
        int p = 2;
        while (p < extensionData.Length)
        {
            ushort group = BinaryPrimitives.ReadUInt16BigEndian(extensionData.AsSpan(p));
            int length = BinaryPrimitives.ReadUInt16BigEndian(extensionData.AsSpan(p + 2));
            p += 4;
            shares.Add((group, length, p));
            p += length;
        }
        if (p != extensionData.Length)
            throw new InvalidOperationException("key_share entry overrun.");
        return shares.ToArray();
    }
}

internal sealed record OpenedInitial(ulong PacketNumber, byte[] Payload, int PacketLength, byte[] DestinationConnectionId, byte[] SourceConnectionId);

internal static class TestWire
{
    /// <summary>Decrypts one Initial packet at the start of a datagram and reports its header framing.</summary>
    public static OpenedInitial OpenInitial(QuicInitialKeys keys, ReadOnlySpan<byte> datagram, ref long largestPacketNumber)
    {
        if (datagram.Length < 7 || (datagram[0] & 0x80) == 0)
            throw new InvalidOperationException("Datagram does not start with a long header.");
        if (BinaryPrimitives.ReadUInt32BigEndian(datagram[1..5]) != 1)
            throw new InvalidOperationException("Not QUIC version 1.");
        if ((datagram[0] & 0x30) != 0)
            throw new InvalidOperationException("Not an Initial long header.");
        int p = 5;
        int dcidLength = datagram[p++];
        if (dcidLength > 20 || p + dcidLength >= datagram.Length)
            throw new InvalidOperationException("Bad DCID length.");
        byte[] dcid = datagram.Slice(p, dcidLength).ToArray();
        p += dcidLength;
        int scidLength = datagram[p++];
        if (scidLength > 20 || p + scidLength >= datagram.Length)
            throw new InvalidOperationException("Bad SCID length.");
        byte[] scid = datagram.Slice(p, scidLength).ToArray();
        p += scidLength;
        if (!QuicVarInt.TryRead(datagram[p..], out ulong tokenLength, out int n))
            throw new InvalidOperationException("Bad token length.");
        p += n;
        if (tokenLength > (ulong)(datagram.Length - p))
            throw new InvalidOperationException("Token overruns datagram.");
        p += (int)tokenLength;
        if (!QuicVarInt.TryRead(datagram[p..], out ulong length, out n))
            throw new InvalidOperationException("Bad Length field.");
        p += n;
        if (length > (ulong)(datagram.Length - p))
            throw new InvalidOperationException("Length field overruns datagram.");
        int packetLength = p + (int)length;
        if (!keys.TryOpen(datagram[..packetLength], p, ref largestPacketNumber, out byte[] payload, out ulong packetNumber))
            throw new InvalidOperationException("Initial packet protection did not open.");
        return new OpenedInitial(packetNumber, payload, packetLength, dcid, scid);
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TsubasaSharp.Look;

/// <summary>Everything the first-flight builder needs to construct the server's answer.</summary>
public sealed record LookServerHandshakeMaterial
{
    /// <summary>Plaintext TLS ServerHello handshake message (type 2) placed in Initial CRYPTO frames.</summary>
    public required byte[] ServerHello { get; init; }

    /// <summary>Opaque encrypted reply body placed at the start of the selected Handshake packet.</summary>
    public required byte[] ReplyBody { get; init; }

    /// <summary>Client's original Destination Connection ID (Initial keys derive from it).</summary>
    public required byte[] ClientDestinationConnectionId { get; init; }

    /// <summary>Client's Source Connection ID (server flight DCID); empty for the captured Chrome shape.</summary>
    public byte[] ClientSourceConnectionId { get; init; } = [];

    /// <summary>Server's chosen Source Connection ID (server flight SCID).</summary>
    public required byte[] ServerSourceConnectionId { get; init; }

    /// <summary>16-byte AES-128 header-protection key for Handshake packets.</summary>
    public required byte[] HandshakeProtectionKey { get; init; }

    /// <summary>Largest client packet number acknowledged by Initial ACK frames.</summary>
    public ulong AcknowledgedPacketNumber { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(ServerHello);
        ArgumentNullException.ThrowIfNull(ReplyBody);
        ArgumentNullException.ThrowIfNull(ClientDestinationConnectionId);
        ArgumentNullException.ThrowIfNull(ClientSourceConnectionId);
        ArgumentNullException.ThrowIfNull(ServerSourceConnectionId);
        ArgumentNullException.ThrowIfNull(HandshakeProtectionKey);

        if (ServerHello.Length < 4 || ServerHello[0] != 0x02 || ((ServerHello[1] << 16) | (ServerHello[2] << 8) | ServerHello[3]) + 4 != ServerHello.Length)
            throw new ArgumentException("ServerHello must be one complete TLS handshake message of type 2.", nameof(ServerHello));
        if (ReplyBody.Length < 16 || ReplyBody.Length > LookShapeLimits.MaxDatagramBytes)
            throw new ArgumentException("ReplyBody must contain at least 16 bytes (header-protection sample) and fit a datagram.", nameof(ReplyBody));
        if (ClientDestinationConnectionId.Length is < 8 or > 20)
            throw new ArgumentException("ClientDestinationConnectionId must be 8..20 bytes.", nameof(ClientDestinationConnectionId));
        if (ClientSourceConnectionId.Length > 20 || ServerSourceConnectionId.Length > 20)
            throw new ArgumentException("QUIC connection IDs are at most 20 bytes.");
        if (HandshakeProtectionKey.Length != 16)
            throw new ArgumentException("HandshakeProtectionKey must be 16 bytes.", nameof(HandshakeProtectionKey));
    }
}

/// <summary>A validated first-flight plan: shape plus the selected reply slot.</summary>
public sealed class LookServerFlightPlan
{
    internal LookServerFlightPlan(LookFirstFlightShape shape, LookServerHandshakeMaterial material, CryptoRange[][][] resolvedCrypto, int replyDatagramIndex, int replyPacketIndex)
    {
        Shape = shape;
        Material = material;
        ResolvedCrypto = resolvedCrypto;
        ReplyDatagramIndex = replyDatagramIndex;
        ReplyPacketIndex = replyPacketIndex;
    }

    public LookFirstFlightShape Shape { get; }
    public LookServerHandshakeMaterial Material { get; }
    public int ReplyDatagramIndex { get; }
    public int ReplyPacketIndex { get; }
    public int ReplyPacketSize => Shape.Datagrams[ReplyDatagramIndex].Packets[ReplyPacketIndex].Size;
    public int TotalBytes => Shape.TotalBytes;
    public int DatagramCount => Shape.DatagramCount;
    public int PlannedReplyBodyLength => Material.ReplyBody.Length;

    internal CryptoRange[][][] ResolvedCrypto { get; }
}

/// <summary>A shape sample cannot be followed to the byte by this server material.</summary>
public sealed class LookShapeRejectedException : Exception
{
    public LookShapeRejectedException(LookRejectReason reason, string message) : base(message)
    {
        Reason = reason;
    }

    public LookRejectReason Reason { get; }
}

/// <summary>
/// Strict planner: validates the sample, resolves ServerHello CRYPTO ranges and
/// checks exact Initial/Handshake capacity. Unlike upstream it never grows a
/// packet to make the shape fit; a sample that does not fit is rejected.
/// </summary>
public static class LookServerFlightPlanner
{
    public static bool TryCreate(
        LookFirstFlightShape shape,
        LookServerHandshakeMaterial material,
        out LookServerFlightPlan? plan,
        out LookRejectReason reason,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(material);
        material.Validate();

        plan = null;
        LookShapeValidationResult structural = LookShapeValidator.Validate(shape);
        if (!structural.IsValid)
        {
            reason = structural.Reason;
            message = structural.Message ?? "invalid shape";
            return false;
        }

        if (!TryResolveCrypto(shape, material.ServerHello.Length, out CryptoRange[][][] resolved, out reason, out message))
            return false;

        int dcidLength = material.ClientSourceConnectionId.Length;
        int scidLength = material.ServerSourceConnectionId.Length;
        int initialOverhead = QuicPacketLayout.InitialHeaderLength(dcidLength, scidLength);
        int handshakeHeaderLength = QuicPacketLayout.HandshakeHeaderLength(dcidLength, scidLength);
        const int tag = LookShapeLimits.TagLength;

        int initialPackets = 0;
        int replyDatagram = -1, replyPacket = -1;
        for (int di = 0; di < shape.Datagrams.Count; di++)
        {
            LookDatagramShape datagram = shape.Datagrams[di];
            for (int pi = 0; pi < datagram.Packets.Count; pi++)
            {
                LookPacketShape packet = datagram.Packets[pi];
                switch (packet.Class)
                {
                    case QuicPacketClass.Initial:
                    {
                        initialPackets++;
                        if (initialPackets > 128)
                        {
                            reason = LookRejectReason.InvalidPacketSize;
                            message = "the flight has too many Initial packets for the one-byte packet number layout";
                            return false;
                        }
                        int room = packet.Size - initialOverhead - tag;
                        if (room < 4)
                        {
                            reason = LookRejectReason.InitialCapacityInsufficient;
                            message = $"datagram {di} packet {pi}: Initial of {packet.Size} bytes has only {room} frame bytes (needs at least 4)";
                            return false;
                        }
                        if (1 + room + tag > QuicPacketLayout.MaxTwoByteLengthValue)
                        {
                            reason = LookRejectReason.InvalidPacketSize;
                            message = $"datagram {di} packet {pi}: Initial of {packet.Size} bytes exceeds the two-byte Length field limit";
                            return false;
                        }
                        long frames = packet.Acknowledges ? QuicFrames.AckFrameSize(material.AcknowledgedPacketNumber) : 0;
                        foreach (CryptoRange range in resolved[di][pi])
                            frames += QuicFrames.CryptoFrameSize(range.Offset, range.Length);
                        if (frames == 0)
                            frames = 1; // PING
                        if (frames > room)
                        {
                            reason = LookRejectReason.InitialCapacityInsufficient;
                            message = $"datagram {di} packet {pi}: Initial of {packet.Size} bytes has {room} frame bytes but ACK/CRYPTO frames need {frames}";
                            return false;
                        }
                        break;
                    }
                    case QuicPacketClass.Handshake:
                    {
                        int bodyLength = packet.Size - handshakeHeaderLength;
                        if (bodyLength < 16)
                        {
                            reason = LookRejectReason.HandshakeTooSmall;
                            message = $"datagram {di} packet {pi}: Handshake packet of {packet.Size} bytes leaves {bodyLength} body bytes (needs at least 16 for header protection)";
                            return false;
                        }
                        if (4 + bodyLength > QuicPacketLayout.MaxTwoByteLengthValue)
                        {
                            reason = LookRejectReason.InvalidPacketSize;
                            message = $"datagram {di} packet {pi}: Handshake of {packet.Size} bytes exceeds the two-byte Length field limit";
                            return false;
                        }
                        if (replyDatagram < 0 && bodyLength >= material.ReplyBody.Length)
                        {
                            replyDatagram = di;
                            replyPacket = pi;
                        }
                        break;
                    }
                    case QuicPacketClass.ShortHeader:
                    case QuicPacketClass.ZeroPadding:
                        break;
                    default:
                        reason = LookRejectReason.UnknownPacketClass;
                        message = $"datagram {di} packet {pi}: unsupported class {packet.Class}";
                        return false;
                }
            }
        }

        if (replyDatagram < 0)
        {
            reason = LookRejectReason.NoHandshakeCarrier;
            message = $"no Handshake packet can carry the {material.ReplyBody.Length}-byte reply body";
            return false;
        }

        plan = new LookServerFlightPlan(shape, material, resolved, replyDatagram, replyPacket);
        reason = LookRejectReason.None;
        message = string.Empty;
        return true;
    }

    internal static bool TryResolveCrypto(
        LookFirstFlightShape shape,
        int helloLength,
        out CryptoRange[][][] resolved,
        out LookRejectReason reason,
        out string message)
    {
        resolved = new CryptoRange[shape.Datagrams.Count][][];
        reason = LookRejectReason.None;
        message = string.Empty;

        int sentinelCount = 0, rangeCount = 0;
        foreach (LookDatagramShape datagram in shape.Datagrams)
        {
            foreach (LookPacketShape packet in datagram.Packets)
            {
                if (packet.Class != QuicPacketClass.Initial)
                    continue;
                foreach (CryptoRange range in packet.Crypto)
                {
                    rangeCount++;
                    if (range.IsWholeServerHelloSentinel)
                        sentinelCount++;
                }
            }
        }
        if (sentinelCount > 1 || (sentinelCount == 1 && rangeCount != 1))
        {
            reason = LookRejectReason.HelloCryptoNotContiguous;
            message = "the whole-ServerHello sentinel (0,0) must be the only CRYPTO range in the flight";
            return false;
        }

        int expected = 0;
        for (int di = 0; di < shape.Datagrams.Count; di++)
        {
            LookDatagramShape datagram = shape.Datagrams[di];
            resolved[di] = new CryptoRange[datagram.Packets.Count][];
            for (int pi = 0; pi < datagram.Packets.Count; pi++)
            {
                LookPacketShape packet = datagram.Packets[pi];
                if (packet.Class != QuicPacketClass.Initial || packet.Crypto.Count == 0)
                {
                    resolved[di][pi] = [];
                    continue;
                }
                if (packet.Crypto[0].IsWholeServerHelloSentinel)
                {
                    resolved[di][pi] = [new CryptoRange(0, helloLength)];
                    expected = helloLength;
                    continue;
                }

                var ranges = new CryptoRange[packet.Crypto.Count];
                for (int ri = 0; ri < packet.Crypto.Count; ri++)
                {
                    CryptoRange range = packet.Crypto[ri];
                    if (range.Offset != expected)
                    {
                        reason = LookRejectReason.HelloCryptoNotContiguous;
                        message = $"datagram {di} packet {pi}: ServerHello CRYPTO offset {range.Offset} does not continue at {expected}";
                        return false;
                    }
                    if ((long)range.Offset + range.Length > helloLength)
                    {
                        reason = LookRejectReason.HelloCryptoPastEnd;
                        message = $"datagram {di} packet {pi}: ServerHello CRYPTO range {range} runs past the {helloLength}-byte ServerHello";
                        return false;
                    }
                    expected += range.Length;
                    ranges[ri] = range;
                }
                resolved[di][pi] = ranges;
            }
        }

        if (expected != helloLength)
        {
            reason = LookRejectReason.HelloCryptoIncomplete;
            message = $"initial CRYPTO ranges cover {expected} bytes but the ServerHello is {helloLength} bytes";
            return false;
        }
        return true;
    }
}

/// <summary>How a planned flight ended under the anti-amplification ledger.</summary>
public enum LookFlightStopReason
{
    Complete = 0,
    AmplificationBudgetExhausted = 1,
}

/// <summary>The datagrams actually admitted by the ledger (always a prefix of the plan).</summary>
public sealed record LookServerFlightResult(
    IReadOnlyList<byte[]> Datagrams,
    int PlannedDatagrams,
    int SentBytes,
    int PlannedBytes,
    int FirstUnsentDatagramIndex,
    bool ReplySent,
    bool IsComplete,
    LookFlightStopReason StopReason);

/// <summary>ADR section 4 interface kept for relay integration; callers need not use the concrete builder.</summary>
public interface IServerFirstFlightBuilder
{
    IReadOnlyList<byte[]> Build(LookFirstFlightShape shape, LookServerHandshakeMaterial material, IAmplificationLedger ledger);
}

/// <summary>
/// Builds a server first flight that matches the planned shape datagram for
/// datagram and packet for packet. Only the selected Handshake packet carries the
/// opaque real reply; other Handshake/ShortHeader bytes and padding are random,
/// and ZeroPadding runs are zero. A ledger denial stops before that datagram,
/// leaving an exact prefix.
/// </summary>
public sealed class LookServerFlightBuilder : IServerFirstFlightBuilder
{
    private readonly ILookRandom _random;

    public LookServerFlightBuilder(ILookRandom? random = null)
    {
        _random = random ?? SystemLookRandom.Shared;
    }

    public LookServerFlightResult Build(LookFirstFlightShape shape, LookServerHandshakeMaterial material, IAmplificationLedger ledger) =>
        Build(shape, material, ledger, _random);

    public LookServerFlightResult Build(LookFirstFlightShape shape, LookServerHandshakeMaterial material, IAmplificationLedger ledger, ILookRandom random)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(random);
        if (!LookServerFlightPlanner.TryCreate(shape, material, out LookServerFlightPlan? plan, out LookRejectReason reason, out string message))
            throw new LookShapeRejectedException(reason, message);
        return Build(plan!, ledger, random);
    }

    public LookServerFlightResult Build(LookServerFlightPlan plan, IAmplificationLedger ledger, ILookRandom? random = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(ledger);
        random ??= _random;

        LookServerHandshakeMaterial material = plan.Material;
        LookFirstFlightShape shape = plan.Shape;
        (QuicInitialKeys _, QuicInitialKeys serverKeys) = QuicInitialKeys.Derive(material.ClientDestinationConnectionId);
        var sent = new List<byte[]>(shape.DatagramCount);
        byte initialPacketNumber = 0;
        uint fillerPacketNumber = 1;
        int sentBytes = 0;
        bool replySent = false;

        for (int di = 0; di < shape.DatagramCount; di++)
        {
            byte[] datagram = BuildDatagram(plan, di, serverKeys, random, ref initialPacketNumber, ref fillerPacketNumber);
            if (datagram.Length != shape.Datagrams[di].Size)
                throw new InvalidOperationException($"Built datagram {di} is {datagram.Length} bytes, plan says {shape.Datagrams[di].Size}.");
            if (!ledger.TryAccountSend(datagram.Length))
                break;

            sent.Add(datagram);
            sentBytes += datagram.Length;
            if (di == plan.ReplyDatagramIndex)
                replySent = true;
        }

        bool complete = sent.Count == shape.DatagramCount;
        return new LookServerFlightResult(
            sent,
            shape.DatagramCount,
            sentBytes,
            shape.TotalBytes,
            sent.Count,
            replySent,
            complete,
            complete ? LookFlightStopReason.Complete : LookFlightStopReason.AmplificationBudgetExhausted);
    }

    IReadOnlyList<byte[]> IServerFirstFlightBuilder.Build(LookFirstFlightShape shape, LookServerHandshakeMaterial material, IAmplificationLedger ledger) =>
        Build(shape, material, ledger).Datagrams;

    private static byte[] BuildDatagram(
        LookServerFlightPlan plan,
        int datagramIndex,
        QuicInitialKeys serverKeys,
        ILookRandom random,
        ref byte initialPacketNumber,
        ref uint fillerPacketNumber)
    {
        LookDatagramShape datagramShape = plan.Shape.Datagrams[datagramIndex];
        LookServerHandshakeMaterial material = plan.Material;
        var buffer = new ByteBuffer(datagramShape.Size);

        for (int pi = 0; pi < datagramShape.Packets.Count; pi++)
        {
            LookPacketShape packet = datagramShape.Packets[pi];
            switch (packet.Class)
            {
                case QuicPacketClass.Initial:
                {
                    var frames = new ByteBuffer(Math.Max(packet.Size, 64));
                    if (packet.Acknowledges)
                        QuicFrames.WriteAck(frames, material.AcknowledgedPacketNumber);
                    foreach (CryptoRange range in plan.ResolvedCrypto[datagramIndex][pi])
                    {
                        if ((long)range.Offset + range.Length > material.ServerHello.Length)
                            throw new InvalidOperationException("Resolved ServerHello range out of bounds.");
                        QuicFrames.WriteCrypto(frames, range.Offset, material.ServerHello.AsSpan(range.Offset, range.Length));
                    }
                    if (frames.Length == 0)
                        frames.WriteByte(QuicFrames.FramePing);

                    int overhead = QuicPacketLayout.InitialHeaderLength(material.ClientSourceConnectionId.Length, material.ServerSourceConnectionId.Length);
                    int room = packet.Size - overhead - LookShapeLimits.TagLength;
                    if (frames.Length > room)
                        throw new InvalidOperationException("Initial frames no longer fit the planned packet.");
                    frames.WritePadding(room - frames.Length);

                    var header = new ByteBuffer(overhead);
                    header.WriteByte(0xc0); // long header, Initial, one-byte packet number
                    header.WriteUInt32(1);
                    header.WriteByte((byte)material.ClientSourceConnectionId.Length);
                    header.WriteBytes(material.ClientSourceConnectionId);
                    header.WriteByte((byte)material.ServerSourceConnectionId.Length);
                    header.WriteBytes(material.ServerSourceConnectionId);
                    header.WriteByte(0); // zero-length token
                    header.WriteVarInt((ulong)(1 + frames.Length + LookShapeLimits.TagLength), 2);
                    byte pn = initialPacketNumber;
                    header.WriteByte(pn);
                    initialPacketNumber = checked((byte)(initialPacketNumber + 1));
                    if (header.Length != overhead)
                        throw new InvalidOperationException("Initial header length mismatch.");

                    byte[] initialPacket = serverKeys.Seal(header.WrittenSpan, 1, pn, frames.WrittenSpan);
                    if (initialPacket.Length != packet.Size)
                        throw new InvalidOperationException("Initial packet length mismatch.");
                    buffer.WriteBytes(initialPacket);
                    break;
                }
                case QuicPacketClass.Handshake:
                {
                    int headerLength = QuicPacketLayout.HandshakeHeaderLength(material.ClientSourceConnectionId.Length, material.ServerSourceConnectionId.Length);
                    int bodyLength = packet.Size - headerLength;
                    byte[] body = new byte[bodyLength];
                    bool isReply = datagramIndex == plan.ReplyDatagramIndex && pi == plan.ReplyPacketIndex;
                    if (isReply)
                    {
                        material.ReplyBody.CopyTo(body, 0);
                        random.Fill(body.AsSpan(material.ReplyBody.Length));
                        uint pn = 0;
                        byte[] replyPacket = QuicHandshakePacket.Build(material.HandshakeProtectionKey, material.ClientSourceConnectionId, material.ServerSourceConnectionId, pn, body);
                        buffer.WriteBytes(replyPacket);
                    }
                    else
                    {
                        random.Fill(body);
                        uint pn = fillerPacketNumber++;
                        byte[] filler = QuicHandshakePacket.Build(material.HandshakeProtectionKey, material.ClientSourceConnectionId, material.ServerSourceConnectionId, pn, body);
                        buffer.WriteBytes(filler);
                    }
                    break;
                }
                case QuicPacketClass.ShortHeader:
                {
                    byte[] bytes = new byte[packet.Size];
                    random.Fill(bytes);
                    bytes[0] = (byte)(0x40 | (bytes[0] & 0x3f));
                    buffer.WriteBytes(bytes);
                    break;
                }
                case QuicPacketClass.ZeroPadding:
                {
                    buffer.WritePadding(packet.Size);
                    break;
                }
                default:
                    throw new InvalidOperationException($"Unsupported packet class {packet.Class} in a validated plan.");
            }
        }

        if (buffer.Length != datagramShape.Size)
            throw new InvalidOperationException($"Planned datagram {datagramIndex} has {buffer.Length} bytes, shape says {datagramShape.Size}.");
        return buffer.ToArray();
    }
}

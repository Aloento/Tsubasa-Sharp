namespace TsubasaSharp.Look;

/// <summary>A client's browser-shaped QUIC first flight (two padded Initials carrying one ClientHello).</summary>
public sealed class LookClientFirstFlight
{
    public required byte[] ClientHello { get; init; }
    public required byte[] DestinationConnectionId { get; init; }
    public required byte[] SourceConnectionId { get; init; }
    public required IReadOnlyList<byte[]> Datagrams { get; init; }

    public int TotalBytes
    {
        get
        {
            int total = 0;
            foreach (byte[] datagram in Datagrams)
                total += datagram.Length;
            return total;
        }
    }
}

internal static class QuicClientInitial
{
    public static byte[] SealClientInitial(
        QuicInitialKeys clientKeys,
        ReadOnlySpan<byte> dcid,
        ReadOnlySpan<byte> scid,
        byte packetNumber,
        ReadOnlySpan<byte> frames,
        int targetSize)
    {
        int overhead = QuicPacketLayout.InitialHeaderLength(dcid.Length, scid.Length);
        int room = targetSize - overhead - LookShapeLimits.TagLength;
        if (room < 4 || frames.Length > room)
            throw new ArgumentException($"Initial target size {targetSize} cannot hold {frames.Length} frame bytes.", nameof(targetSize));
        if (1 + room + LookShapeLimits.TagLength > QuicPacketLayout.MaxTwoByteLengthValue)
            throw new ArgumentOutOfRangeException(nameof(targetSize), targetSize, "Initial packet exceeds the two-byte Length field limit.");

        var payload = new ByteBuffer(room);
        payload.WriteBytes(frames);
        payload.WritePadding(room - payload.Length);

        var header = new ByteBuffer(overhead);
        header.WriteByte(0xc0);
        header.WriteUInt32(1);
        header.WriteByte((byte)dcid.Length);
        header.WriteBytes(dcid);
        header.WriteByte((byte)scid.Length);
        header.WriteBytes(scid);
        header.WriteByte(0); // token length
        header.WriteVarInt((ulong)(1 + payload.Length + LookShapeLimits.TagLength), 2);
        header.WriteByte(packetNumber);
        if (header.Length != overhead)
            throw new InvalidOperationException("Client Initial header length mismatch.");

        byte[] packet = clientKeys.Seal(header.WrittenSpan, 1, packetNumber, payload.WrittenSpan);
        if (packet.Length != targetSize)
            throw new InvalidOperationException("Client Initial packet length mismatch.");
        return packet;
    }

    public static byte[][] Assemble(ReadOnlySpan<byte> hello, ReadOnlySpan<byte> dcid, ReadOnlySpan<byte> scid, int datagramSize)
        => Assemble(hello, dcid, scid, datagramSize, 0);

    /// <summary>Builds a fresh Initial flight for the same ClientHello starting at <paramref name="firstPacketNumber"/>.</summary>
    public static byte[][] Assemble(ReadOnlySpan<byte> hello, ReadOnlySpan<byte> dcid, ReadOnlySpan<byte> scid, int datagramSize, int firstPacketNumber)
    {
        if (datagramSize < LookShapeLimits.MinClientDatagramSize)
            throw new ArgumentOutOfRangeException(nameof(datagramSize), datagramSize, "A client Initial datagram must be at least 1200 bytes.");
        if (dcid.Length > 20 || scid.Length > 20)
            throw new ArgumentException("QUIC connection IDs are at most 20 bytes.");
        if (hello.Length == 0 || hello.Length > LookShapeLimits.MaxCryptoStreamBytes)
            throw new ArgumentException("ClientHello length is outside the supported range.", nameof(hello));

        int overhead = QuicPacketLayout.InitialHeaderLength(dcid.Length, scid.Length);
        int room = datagramSize - overhead - LookShapeLimits.TagLength;
        if (room < 64)
            throw new ArgumentException("Datagram size leaves too little room for Initial frames.", nameof(datagramSize));
        if (1 + room + LookShapeLimits.TagLength > QuicPacketLayout.MaxTwoByteLengthValue)
            throw new ArgumentOutOfRangeException(nameof(datagramSize), datagramSize, "Client Initial packet exceeds the two-byte Length field limit.");

        (QuicInitialKeys clientKeys, _) = QuicInitialKeys.Derive(dcid);
        int maxDatagrams = hello.Length / (room - 16) + 2;
        var output = new List<byte[]>();
        int offset = 0;
        int packetNumber = firstPacketNumber;
        bool first = true;
        while (first || offset < hello.Length)
        {
            first = false;
            if (output.Count >= maxDatagrams || packetNumber > byte.MaxValue)
                throw new InvalidOperationException("ClientHello did not fit the bounded Initial flight.");

            int remaining = hello.Length - offset;
            int headerRoom = room - (1 + QuicVarInt.EncodedSize((ulong)offset) + 2);
            int take = Math.Min(headerRoom, remaining);
            int lengthSize = Math.Max(2, QuicVarInt.EncodedSize((ulong)take));
            if (1 + QuicVarInt.EncodedSize((ulong)offset) + lengthSize + take > room)
                take = room - 1 - QuicVarInt.EncodedSize((ulong)offset) - lengthSize;
            if (take < 0)
                throw new InvalidOperationException("No room for a CRYPTO frame in the Initial packet.");

            var frames = new ByteBuffer(room);
            if (take > 0)
                QuicFrames.WriteCrypto(frames, offset, hello.Slice(offset, take));
            if (frames.Length > room)
                throw new InvalidOperationException("CRYPTO frame exceeds Initial room.");
            offset += take;

            output.Add(SealClientInitial(clientKeys, dcid, scid, (byte)packetNumber, frames.WrittenSpan, datagramSize));
            packetNumber++;
        }

        return output.ToArray();
    }
}

/// <summary>Builds the client's first flight: two 1250-byte Initial packets, 8-byte random DCID, no SCID.</summary>
public static class QuicClientFirstFlight
{
    public const int DefaultDatagramSize = 1250;
    public const int ConnectionIdLength = 8;

    public static LookClientFirstFlight Build(string serverName, ILookRandom? random = null, int datagramSize = DefaultDatagramSize)
    {
        random ??= SystemLookRandom.Shared;
        byte[] dcid = new byte[ConnectionIdLength];
        random.Fill(dcid);
        byte[] scid = [];
        byte[] hello = QuicHybridClientHello.Build(serverName, random);
        byte[][] datagrams = QuicClientInitial.Assemble(hello, dcid, scid, datagramSize);
        return new LookClientFirstFlight
        {
            ClientHello = hello,
            DestinationConnectionId = dcid,
            SourceConnectionId = scid,
            Datagrams = datagrams,
        };
    }
}

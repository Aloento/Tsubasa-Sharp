using System.Buffers.Binary;

namespace TsubasaSharp.Look;

/// <summary>ServerHello fields that matter to look-site validation.</summary>
public sealed record LookServerHelloInfo(ushort Suite, ushort Group, int KeyShareLength, int HelloLength, bool IsHelloRetryRequest);

/// <summary>Shape and TLS facts recovered from one server-looking UDP flight.</summary>
public sealed class LookServerFlightInspection
{
    public required IReadOnlyList<LookDatagramShape> Datagrams { get; init; }
    public required bool IsRetry { get; init; }
    public required byte[] ServerSourceConnectionId { get; init; }
    public required byte[] ServerHelloStream { get; init; }
    public LookServerHelloInfo? ServerHello { get; init; }
    public int HelloCryptoBytes { get; init; }
}

/// <summary>
/// Parses server first-flight datagrams: decrypts Initial packets with RFC 9001
/// keys, classifies Handshake/ShortHeader/ZeroPadding packet boundaries, and
/// reconstructs the ServerHello CRYPTO stream. It never decrypts Handshake bodies.
/// </summary>
public static class LookServerFlightInspector
{
    public static LookServerFlightInspection Inspect(IReadOnlyList<byte[]> datagrams, ReadOnlySpan<byte> clientDestinationConnectionId)
    {
        ArgumentNullException.ThrowIfNull(datagrams);
        var memories = new ReadOnlyMemory<byte>[datagrams.Count];
        for (int i = 0; i < datagrams.Count; i++)
            memories[i] = datagrams[i];
        return Inspect(memories, clientDestinationConnectionId, null);
    }

    public static LookServerFlightInspection Inspect(
        IReadOnlyList<ReadOnlyMemory<byte>> datagrams,
        ReadOnlySpan<byte> clientDestinationConnectionId,
        IReadOnlyList<double>? afterMs = null)
    {
        ArgumentNullException.ThrowIfNull(datagrams);
        if (afterMs is not null && afterMs.Count != datagrams.Count)
            throw new ArgumentException("afterMs must have the same count as datagrams.", nameof(afterMs));

        (QuicInitialKeys _, QuicInitialKeys serverKeys) = QuicInitialKeys.Derive(clientDestinationConnectionId);
        var shapes = new List<LookDatagramShape>(datagrams.Count);
        var cryptoStream = new QuicCryptoStream();
        byte[] serverScid = [];
        bool retry = false;
        long largestInitialPacketNumber = -1;

        for (int di = 0; di < datagrams.Count; di++)
        {
            ReadOnlyMemory<byte> datagram = datagrams[di];
            var packets = new List<LookPacketShape>();
            int offset = 0;
            while (offset < datagram.Length)
            {
                ReadOnlySpan<byte> remaining = datagram.Span[offset..];
                byte first = remaining[0];
                if (first == 0x00)
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.ZeroPadding, remaining.Length));
                    break;
                }
                if ((first & 0x80) == 0)
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.ShortHeader, remaining.Length));
                    break;
                }
                if (remaining.Length < 7)
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                    break;
                }

                uint version = BinaryPrimitives.ReadUInt32BigEndian(remaining[1..5]);
                if (version == 0 || version != 1 || (first & 0x30) == 0x10)
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                    break;
                }
                if ((first & 0xf0) == 0xf0)
                {
                    retry = true;
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                    break;
                }

                bool isInitial = (first & 0x30) == 0x00;
                int p = 5;
                int dcidLength = remaining[p++];
                if (dcidLength > 20 || p + dcidLength + 1 > remaining.Length)
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                    break;
                }
                p += dcidLength;
                int scidLength = remaining[p++];
                if (scidLength > 20 || p + scidLength > remaining.Length)
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                    break;
                }
                ReadOnlySpan<byte> scid = remaining.Slice(p, scidLength);
                p += scidLength;

                if (isInitial)
                {
                    if (!QuicVarInt.TryRead(remaining[p..], out ulong tokenLength, out int tokenBytes) ||
                        tokenLength > (ulong)(remaining.Length - p - tokenBytes))
                    {
                        packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                        break;
                    }
                    p += tokenBytes + (int)tokenLength;
                }
                if (!QuicVarInt.TryRead(remaining[p..], out ulong length, out int lengthBytes))
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                    break;
                }
                p += lengthBytes;
                if (length > (ulong)(remaining.Length - p) || length < 17)
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Unknown, remaining.Length));
                    break;
                }
                int packetNumberOffset = p;
                int end = p + (int)length;
                ReadOnlySpan<byte> packetBytes = remaining[..end];

                if (isInitial)
                {
                    bool acknowledges = false;
                    var ranges = new List<CryptoRange>();
                    if (serverKeys.TryOpen(packetBytes, packetNumberOffset, ref largestInitialPacketNumber, out byte[] payload, out _))
                    {
                        var parsedRanges = new List<CryptoRange>();
                        var parsedData = new List<(int Offset, byte[] Data)>();
                        if (QuicFrameParser.TryParse(payload, parsedRanges, parsedData, out bool parsedAck))
                        {
                            acknowledges = parsedAck;
                            ranges.AddRange(parsedRanges);
                            foreach ((int dataOffset, byte[] data) in parsedData)
                                cryptoStream.Add(dataOffset, data);
                        }
                    }
                    packets.Add(new LookPacketShape(QuicPacketClass.Initial, end, acknowledges, ranges));
                    if (scidLength > 0)
                        serverScid = scid.ToArray();
                }
                else
                {
                    packets.Add(LookPacketShape.Of(QuicPacketClass.Handshake, end));
                }
                offset += end;
            }

            shapes.Add(new LookDatagramShape(datagram.Length, packets, afterMs is null ? 0 : afterMs[di]));
        }

        byte[] helloStream = cryptoStream.Contiguous();
        TlsServerHello.TryParseServerHello(helloStream, out LookServerHelloInfo? hello);
        int helloCryptoBytes = 0;
        foreach (LookDatagramShape shape in shapes)
            foreach (LookPacketShape packet in shape.Packets)
                if (packet.Class == QuicPacketClass.Initial)
                    helloCryptoBytes += packet.CryptoBytes;

        return new LookServerFlightInspection
        {
            Datagrams = shapes,
            IsRetry = retry,
            ServerSourceConnectionId = serverScid,
            ServerHelloStream = helloStream,
            ServerHello = hello,
            HelloCryptoBytes = helloCryptoBytes,
        };
    }
}

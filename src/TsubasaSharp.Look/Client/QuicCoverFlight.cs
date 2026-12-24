using System.Net.Sockets;

namespace TsubasaSharp.Look;

/// <summary>What a client needs to shape the optional post-handshake cover flight.</summary>
public sealed class LookCoverFlightContext
{
    /// <summary>Client's original Destination Connection ID (client Initial keys derive from it).</summary>
    public required byte[] OriginalDestinationConnectionId { get; init; }

    /// <summary>Server's Source Connection ID (DCID of the client's later packets).</summary>
    public required byte[] ServerSourceConnectionId { get; init; }

    /// <summary>16-byte AES-128 header-protection key shared by the handshake.</summary>
    public required byte[] HandshakeProtectionKey { get; init; }

    /// <summary>Negotiated TLS 1.3 cipher suite (0x1301, 0x1302 or 0x1303).</summary>
    public required ushort CipherSuite { get; init; }

    /// <summary>Largest server Initial packet number the client acknowledges.</summary>
    public required ulong AcknowledgedServerPacketNumber { get; init; }

    /// <summary>Next client packet number after the two first-flight Initials (default 2).</summary>
    public ulong ClientPacketNumber { get; init; } = 2;

    /// <summary>Size of the first cover datagram (default 1250).</summary>
    public int DatagramSize { get; init; } = QuicClientFirstFlight.DefaultDatagramSize;
}

/// <summary>
/// Builds the client's second ("cover") flight: one 1250-byte datagram carrying an
/// Initial ACK packet followed by a Handshake ACK-shaped packet, then one
/// Finished-shaped Handshake packet (77 bytes for AES-128-GCM/SHA256 with an
/// 8-byte server CID, 93 bytes for AES-256-GCM/SHA384). The server does not read
/// it; these are shapes, not a real Finished message or TLS state machine.
/// </summary>
public static class QuicCoverFlight
{
    public static int HashLengthForSuite(ushort suite) => suite switch
    {
        0x1302 => 48, // TLS_AES_256_GCM_SHA384
        0x1301 or 0x1303 => 32, // SHA-256 suites
        _ => throw new ArgumentOutOfRangeException(nameof(suite), suite, "Unsupported TLS 1.3 cipher suite."),
    };

    /// <summary>Finished-like Handshake packet size for the negotiated suite and connection ID lengths.</summary>
    public static int FinishedLikeSize(ushort suite, int serverConnectionIdLength, int clientConnectionIdLength = 0)
    {
        if (serverConnectionIdLength is < 0 or > 20 || clientConnectionIdLength is < 0 or > 20)
            throw new ArgumentOutOfRangeException(nameof(serverConnectionIdLength), "QUIC connection IDs are at most 20 bytes.");
        int header = QuicPacketLayout.HandshakeHeaderLength(clientConnectionIdLength, serverConnectionIdLength);
        return header + 3 + 4 + HashLengthForSuite(suite) + 1 + LookShapeLimits.TagLength;
    }

    public static IReadOnlyList<byte[]> Build(LookCoverFlightContext context, ILookRandom? random = null, int handshakeAckExtraBytes = -1)
    {
        ArgumentNullException.ThrowIfNull(context);
        random ??= SystemLookRandom.Shared;

        byte[] originalDcid = context.OriginalDestinationConnectionId ?? throw new ArgumentException("Missing original DCID.");
        byte[] serverScid = context.ServerSourceConnectionId ?? throw new ArgumentException("Missing server SCID.");
        byte[] hpKey = context.HandshakeProtectionKey ?? throw new ArgumentException("Missing handshake protection key.");
        if (originalDcid.Length is < 8 or > 20)
            throw new ArgumentException("OriginalDestinationConnectionId must be 8..20 bytes.");
        if (serverScid.Length > 20)
            throw new ArgumentException("ServerSourceConnectionId must be at most 20 bytes.");
        if (hpKey.Length != 16)
            throw new ArgumentException("HandshakeProtectionKey must be 16 bytes.");
        if (context.DatagramSize < LookShapeLimits.MinClientDatagramSize || context.DatagramSize > 16384)
            throw new ArgumentOutOfRangeException(nameof(context), context.DatagramSize, "Cover datagram size must be between 1200 and 16384 bytes.");
        _ = HashLengthForSuite(context.CipherSuite); // validates suite

        int extra = handshakeAckExtraBytes;
        if (extra < 0)
            extra = random.NextInt(12);
        if (extra > 11)
            throw new ArgumentOutOfRangeException(nameof(handshakeAckExtraBytes), extra, "Handshake ACK filler extra bytes must be in 0..11.");

        int handshakeHeader = QuicPacketLayout.HandshakeHeaderLength(serverScid.Length, 0);
        int ackBodyLength = 8 + extra + 16; // upstream: 8 + rng(12) + 16
        byte[] ackBody = new byte[ackBodyLength];
        random.Fill(ackBody);
        byte[] handshakeAck = QuicHandshakePacket.Build(hpKey, serverScid, [], 0, ackBody);

        int initialSize = context.DatagramSize - handshakeAck.Length;
        var ackFrames = new ByteBuffer(16);
        QuicFrames.WriteAck(ackFrames, context.AcknowledgedServerPacketNumber);
        if (context.ClientPacketNumber > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(context), context.ClientPacketNumber, "Client packet number does not fit the one-byte layout.");
        (QuicInitialKeys clientKeys, _) = QuicInitialKeys.Derive(originalDcid);
        byte[] initialAck = QuicClientInitial.SealClientInitial(clientKeys, serverScid, [], (byte)context.ClientPacketNumber, ackFrames.WrittenSpan, initialSize);

        byte[] first = new byte[initialAck.Length + handshakeAck.Length];
        initialAck.CopyTo(first, 0);
        handshakeAck.CopyTo(first, initialAck.Length);
        if (first.Length != context.DatagramSize)
            throw new InvalidOperationException("Cover first datagram does not match the requested size.");

        int finishedSize = FinishedLikeSize(context.CipherSuite, serverScid.Length);
        int finishedBodyLength = finishedSize - handshakeHeader;
        if (finishedBodyLength < 16)
            throw new InvalidOperationException("Finished-like packet body is too short for header protection.");
        byte[] finishedBody = new byte[finishedBodyLength];
        random.Fill(finishedBody);
        byte[] finishedPacket = QuicHandshakePacket.Build(hpKey, serverScid, [], 1, finishedBody);
        if (finishedPacket.Length != finishedSize)
            throw new InvalidOperationException("Finished-like packet size mismatch.");

        return [first, finishedPacket];
    }
}

/// <summary>Session hand-off for the best-effort cover flight sender.</summary>
public sealed class QuicLookSessionContext
{
    public required Socket Socket { get; init; }
    public required LookCoverFlightContext Flight { get; init; }

    /// <summary>Handshake ACK body randomization amount (0..11), or -1 for random.</summary>
    public int HandshakeAckExtraBytes { get; init; } = -1;
}

/// <summary>ADR section 4 interface for sending after an authenticated handshake.</summary>
public interface IClientCoverFlightSender
{
    ValueTask SendAfterHandshakeAsync(QuicLookSessionContext context, CancellationToken ct);
}

/// <summary>
/// Sends the cover flight best-effort on an already connected UDP socket. Any
/// socket/build failure returns false and never throws into the established
/// session path. Callers invoke it only after authenticating the server reply.
/// </summary>
public sealed class SocketLookCoverFlightSender : IClientCoverFlightSender
{
    private readonly ILookRandom _random;

    public SocketLookCoverFlightSender(ILookRandom? random = null)
    {
        _random = random ?? SystemLookRandom.Shared;
    }

    public async ValueTask<bool> TrySendAfterHandshakeAsync(QuicLookSessionContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        IReadOnlyList<byte[]> datagrams;
        try
        {
            datagrams = QuicCoverFlight.Build(context.Flight, _random, context.HandshakeAckExtraBytes);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }

        try
        {
            foreach (byte[] datagram in datagrams)
                await context.Socket.SendAsync(datagram, SocketFlags.None, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    public ValueTask SendAfterHandshakeAsync(QuicLookSessionContext context, CancellationToken ct)
    {
        return new ValueTask(TrySendAfterHandshakeAsync(context, ct).AsTask());
    }
}

using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

public enum HandshakeError
{
    None = 0,
    TooShort,
    NotHandshakeInit,
    AuthFailed,
    StaleTimestamp,
    Replay,
    Malformed,
    NoCommonVersion,
    InvalidEphemeralKey,
    /// <summary>The local policy requires CapPq but the peer did not negotiate it.</summary>
    PostQuantumRequired,
}

/// <summary>How one end treats the post-quantum capability (CapPq) during the v2 handshake.</summary>
public enum PostQuantumPolicy
{
    /// <summary>Never advertise CapPq, even if it appears in the supplied capabilities.</summary>
    Disabled = 0,
    /// <summary>Advertise CapPq when the supplied capabilities contain it, and accept a classical session when the peer does not.</summary>
    Opportunistic = 1,
    /// <summary>Always advertise CapPq and fail the handshake when the peer does not negotiate it.</summary>
    Required = 2,
}

/// <summary>Capability normalization shared by the handshake initiator and responder.</summary>
public static class PostQuantumNegotiation
{
    /// <summary>Returns the capabilities this end advertises under <paramref name="policy"/>.</summary>
    public static ulong AdvertisedCapabilities(ulong capabilities, PostQuantumPolicy policy) => policy switch
    {
        PostQuantumPolicy.Disabled => capabilities & ~ProtocolV2.CapPq,
        PostQuantumPolicy.Required => capabilities | ProtocolV2.CapPq,
        PostQuantumPolicy.Opportunistic => capabilities,
        _ => throw new ArgumentOutOfRangeException(nameof(policy)),
    };
}

public sealed record HandshakeInitMessage(
    byte[] EphemeralClientPublic,
    long TimestampSeconds,
    byte MinVersion,
    byte MaxVersion,
    ulong Capabilities);

public sealed record HandshakeResponseMessage(
    byte[] EphemeralServerPublic,
    long TimestampSeconds,
    uint SessionId,
    byte[] VersionsField,
    ulong Capabilities);

public sealed class HandshakeResponsePlan
{
    /// <summary>When set, the responder uses this 32-byte server ephemeral private key instead of drawing one.</summary>
    public byte[]? ServerEphemeralPrivateKey { get; init; }
    /// <summary>For a refusal only: the 32 random-looking bytes placed in the ephS field.</summary>
    public byte[]? RefusalEphemeralPublic { get; init; }
    public byte[]? Nonce { get; init; }
    public long? TimestampSeconds { get; init; }
    public int? Length { get; init; }
    public uint? SessionId { get; init; }
    public byte[]? ExtraFields { get; init; }
}

public sealed class HandshakeInitiatorResult
{
    private HandshakeInitiatorResult(
        HandshakeError error,
        Session? session,
        byte? chosenVersion,
        byte peerMinVersion,
        byte peerMaxVersion,
        byte localMinVersion,
        byte localMaxVersion)
    {
        Error = error;
        Session = session;
        ChosenVersion = chosenVersion;
        PeerMinVersion = peerMinVersion;
        PeerMaxVersion = peerMaxVersion;
        LocalMinVersion = localMinVersion;
        LocalMaxVersion = localMaxVersion;
    }

    public HandshakeError Error { get; }
    public Session? Session { get; }
    public byte? ChosenVersion { get; }
    public byte PeerMinVersion { get; }
    public byte PeerMaxVersion { get; }
    public byte LocalMinVersion { get; }
    public byte LocalMaxVersion { get; }
    public bool Succeeded => Error == HandshakeError.None && Session != null;
    public bool IsRefusal => Error == HandshakeError.NoCommonVersion;

    internal static HandshakeInitiatorResult Success(Session session, byte localMin, byte localMax) =>
        new(HandshakeError.None, session, session.Version, 0, 0, localMin, localMax);

    internal static HandshakeInitiatorResult Refusal(byte peerMin, byte peerMax, byte localMin, byte localMax) =>
        new(HandshakeError.NoCommonVersion, null, null, peerMin, peerMax, localMin, localMax);

    internal static HandshakeInitiatorResult Failure(HandshakeError error, byte localMin, byte localMax) =>
        new(error, null, null, 0, 0, localMin, localMax);
}

public sealed class HandshakeAcceptResult
{
    private HandshakeAcceptResult(
        HandshakeError error,
        byte[]? response,
        Session? session,
        byte peerMinVersion,
        byte peerMaxVersion,
        byte localMinVersion,
        byte localMaxVersion)
    {
        Error = error;
        Response = response;
        Session = session;
        PeerMinVersion = peerMinVersion;
        PeerMaxVersion = peerMaxVersion;
        LocalMinVersion = localMinVersion;
        LocalMaxVersion = localMaxVersion;
    }

    public HandshakeError Error { get; }
    public byte[]? Response { get; }
    public Session? Session { get; }
    public byte PeerMinVersion { get; }
    public byte PeerMaxVersion { get; }
    public byte LocalMinVersion { get; }
    public byte LocalMaxVersion { get; }
    public bool Succeeded => Error == HandshakeError.None && Session != null;
    public bool IsRefusal => Error == HandshakeError.NoCommonVersion && Response != null;

    internal static HandshakeAcceptResult Success(byte[] response, Session session, byte peerMin, byte peerMax, byte localMin, byte localMax) =>
        new(HandshakeError.None, response, session, peerMin, peerMax, localMin, localMax);

    internal static HandshakeAcceptResult Refusal(byte[] response, byte peerMin, byte peerMax, byte localMin, byte localMax) =>
        new(HandshakeError.NoCommonVersion, response, null, peerMin, peerMax, localMin, localMax);

    internal static HandshakeAcceptResult Failure(HandshakeError error, byte peerMin, byte peerMax, byte localMin, byte localMax) =>
        new(error, null, null, peerMin, peerMax, localMin, localMax);
}

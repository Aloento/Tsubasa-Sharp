namespace TsubasaSharp.Vpn;

/// <summary>Where a gateway hands a packet that is for no connected client (the TUN device or a userspace forwarder).</summary>
public interface IVpnGatewayForwarder
{
    /// <summary>Forwards one validated inner IP packet. Throws when the packet could not be handed on.</summary>
    ValueTask ForwardAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken);
}

/// <summary>One authenticated client link as the gateway's packet core sees it.</summary>
public interface IVpnGatewaySessionSink
{
    /// <summary>Queues or sends one complete inner IP packet to the client.</summary>
    ValueTask SendInnerPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken);

    /// <summary>Ends the client link; called once for each reason a session leaves the gateway.</summary>
    ValueTask CloseAsync(VpnSessionCloseReason reason, CancellationToken cancellationToken);
}

/// <summary>Why the gateway ended a session.</summary>
public enum VpnSessionCloseReason
{
    ClientClosed,
    IdleTimeout,
    PeerRemoved,
    PeerChanged,
    PeerRefused,
    GatewayStopped,
}

/// <summary>Outcome of offering one inner packet from a client to the gateway.</summary>
public enum VpnPacketResult
{
    DeliveredToGateway,
    DeliveredToClient,
    DroppedSessionClosed,
    DroppedOversized,
    DroppedMalformed,
    DroppedStreamsOnlyClient,
    DroppedSourceNotAllowed,
    DroppedClientToClientDisabled,
    DroppedGatewayDisabled,
    DroppedGatewayDestinationNotAllowed,
    DroppedIpv6Disabled,
    SendFailed,
}

/// <summary>Why a gateway refused to open a session.</summary>
public enum VpnAdmissionFailure
{
    NotAuthorized,
    Refused,
    StreamsDisabled,
    SessionLimitReached,
}

/// <summary>A session could not be opened: the credential is unknown, refused, or the gateway is full.</summary>
public sealed class VpnGatewayAdmissionException : Exception
{
    public VpnGatewayAdmissionException(VpnAdmissionFailure failure, string message) : base(message) => Failure = failure;

    public VpnAdmissionFailure Failure { get; }
}

/// <summary>A peer set was rejected before anything was changed.</summary>
public sealed class VpnPeerReloadException : Exception
{
    public VpnPeerReloadException(string message) : base(message) { }
    public VpnPeerReloadException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>One client's cumulative tunnel counters, as GET /v1/users shows them.</summary>
public sealed record VpnUserStat(
    string Name,
    int Sessions,
    int Flows,
    ulong BytesFromClient,
    ulong BytesToClient,
    DateTimeOffset Since);

/// <summary>Counters of a client that left the gateway, returned by the reload that removed it.</summary>
public sealed record VpnFinalUserStat(string Name, ulong BytesFromClient, ulong BytesToClient);

/// <summary>What a successful reload changed.</summary>
public sealed record VpnReloadResult(
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Changed,
    IReadOnlyList<string> Removed,
    int SessionsClosed,
    IReadOnlyList<VpnFinalUserStat> Final);

/// <summary>Gateway packet, drop and session counters for a local status endpoint.</summary>
public sealed record VpnGatewayStatus(
    int ActiveSessions,
    int Clients,
    int Keys,
    bool HasSharedKey,
    bool EnableGateway,
    bool EnableClientToClient,
    bool EnableStreams,
    bool EnableIpv6,
    ulong PacketsFromClients,
    ulong BytesFromClients,
    ulong PacketsToClients,
    ulong BytesToClients,
    ulong DroppedMalformed,
    ulong DroppedOversized,
    ulong DroppedStreamsOnly,
    ulong DroppedSourceNotAllowed,
    ulong DroppedClientToClientDisabled,
    ulong DroppedGatewayDisabled,
    ulong DroppedGatewayNotAllowed,
    ulong DroppedIpv6Disabled,
    ulong DroppedSessionClosed,
    ulong DroppedUnknownDestination,
    ulong SendFailures,
    ulong SessionsOpened,
    ulong SessionsClosed,
    ulong SessionsRejectedLimit,
    ulong PeerReloads);

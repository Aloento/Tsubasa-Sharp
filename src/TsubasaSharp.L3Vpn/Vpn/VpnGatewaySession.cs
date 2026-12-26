using System.Net;

namespace TsubasaSharp.Vpn;

/// <summary>A client link the gateway has admitted. The handle stays valid as an identity after the session closes.</summary>
public sealed class VpnGatewaySession
{
    internal VpnGatewaySession(VpnSessionState state)
    {
        State = state;
        Id = state.Id;
    }

    /// <summary>Gateway-local session number.</summary>
    public long Id { get; }

    /// <summary>Name of the client the session authenticated as; empty for the shared credential.</summary>
    public string UserName => State.Credential.Name;

    /// <summary>When the gateway admitted the session.</summary>
    public DateTimeOffset OpenedAt => State.OpenedAt;

    /// <summary>True until the session is closed, reaped, removed by a reload or the gateway stops.</summary>
    public bool IsOpen => !State.IsClosed;

    internal VpnSessionState State { get; }
}

internal sealed class VpnSessionState
{
    private volatile bool _closed;

    public VpnSessionState(
        long id,
        VpnGatewayCore owner,
        VpnPeer credential,
        IVpnGatewaySessionSink sink,
        VpnUserCounters user,
        DateTimeOffset openedAt,
        long lastActivityTimestamp)
    {
        Id = id;
        Owner = owner;
        Credential = credential;
        Sink = sink;
        User = user;
        OpenedAt = openedAt;
        LastActivityTimestamp = lastActivityTimestamp;
    }

    public long Id { get; }
    public VpnGatewayCore Owner { get; }
    public VpnPeer Credential { get; }
    public IVpnGatewaySessionSink Sink { get; }
    public VpnUserCounters User { get; }
    public DateTimeOffset OpenedAt { get; }
    public long LastActivityTimestamp { get; set; }
    public bool IsClosed => _closed;
    public HashSet<IPAddress> Held { get; } = [];
    public HashSet<IPAddress> DeclaredV4 { get; } = [];
    public HashSet<IPAddress> DeclaredV6 { get; } = [];
    public VpnGatewaySession Handle { get; set; } = null!;

    public void MarkClosed() => _closed = true;
}

internal sealed class VpnUserCounters
{
    public VpnUserCounters(string name, DateTimeOffset since)
    {
        Name = name;
        Since = since;
    }

    public string Name { get; }
    public DateTimeOffset Since { get; }
    public long FromClient;
    public long ToClient;
}

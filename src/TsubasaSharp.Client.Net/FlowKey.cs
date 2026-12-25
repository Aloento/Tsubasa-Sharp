using System.Globalization;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

public enum FlowAction : byte
{
    Direct = 0,
    Proxy = 1,
    Reject = 2,
}

/// <summary>Result of <see cref="IFlowRouter.Decide"/>: an action plus a diagnostic reason.</summary>
public readonly struct FlowDecision
{
    public FlowDecision(FlowAction action, string? reason = null)
    {
        if (action is not (FlowAction.Direct or FlowAction.Proxy or FlowAction.Reject))
            throw new ArgumentOutOfRangeException(nameof(action));
        Action = action;
        Reason = reason;
    }

    public FlowAction Action { get; }
    /// <summary>Rule id / human-readable explanation; never used for routing.</summary>
    public string? Reason { get; }

    public static FlowDecision Direct(string? reason = null) => new(FlowAction.Direct, reason);
    public static FlowDecision Proxy(string? reason = null) => new(FlowAction.Proxy, reason);
    public static FlowDecision Reject(string? reason = null) => new(FlowAction.Reject, reason);

    public override string ToString() => Reason is null ? Action.ToString() : $"{Action} ({Reason})";
}

/// <summary>
/// M7 seam for rule evaluation. The pipeline calls it for every non-DNS, non-protected UDP
/// flow. <paramref name="domain"/> is the restored original domain when fake-IP / DNS mapping is
/// available (always null in this foundation slice). Implementations must be thread-safe if the
/// pipeline is used with other callers.
/// </summary>
public interface IFlowRouter
{
    FlowDecision Decide(FlowKey flow, string? domain);
}

/// <summary>IP flow five-tuple plus address family. Equality covers every field.</summary>
public readonly struct FlowKey : IEquatable<FlowKey>
{
    public FlowKey(AddressFamily family, byte protocol, IpAddress sourceAddress, int sourcePort, IpAddress destinationAddress, int destinationPort)
    {
        if (family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentOutOfRangeException(nameof(family), "Only IPv4 and IPv6 flows are supported.");
        if (sourceAddress.Family != family) throw new ArgumentException("Source address family does not match the flow family.", nameof(sourceAddress));
        if (destinationAddress.Family != family) throw new ArgumentException("Destination address family does not match the flow family.", nameof(destinationAddress));
        if ((uint)sourcePort > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(sourcePort));
        if ((uint)destinationPort > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(destinationPort));

        Family = family;
        Protocol = protocol;
        SourceAddress = sourceAddress;
        SourcePort = sourcePort;
        DestinationAddress = destinationAddress;
        DestinationPort = destinationPort;
    }

    public AddressFamily Family { get; }
    public byte Protocol { get; }
    public IpAddress SourceAddress { get; }
    public int SourcePort { get; }
    public IpAddress DestinationAddress { get; }
    public int DestinationPort { get; }

    /// <summary>Creates an outbound flow key from parsed packet headers and transport ports.</summary>
    public static FlowKey FromPacket(in ParsedIpPacket packet, int sourcePort, int destinationPort)
        => new(packet.AddressFamily, packet.Protocol, packet.Source, sourcePort, packet.Destination, destinationPort);

    /// <summary>Swaps endpoints and ports; used for reply-direction lookups.</summary>
    public FlowKey Reverse() => new(Family, Protocol, DestinationAddress, DestinationPort, SourceAddress, SourcePort);

    /// <summary>True when <paramref name="other"/> is this flow with endpoints swapped.</summary>
    public bool IsReverseOf(in FlowKey other)
        => Family == other.Family && Protocol == other.Protocol
           && SourceAddress == other.DestinationAddress && SourcePort == other.DestinationPort
           && DestinationAddress == other.SourceAddress && DestinationPort == other.SourcePort;

    public bool Equals(FlowKey other)
        => Family == other.Family && Protocol == other.Protocol
           && SourceAddress == other.SourceAddress && SourcePort == other.SourcePort
           && DestinationAddress == other.DestinationAddress && DestinationPort == other.DestinationPort;

    public override bool Equals(object? obj) => obj is FlowKey other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Family);
        hash.Add(Protocol);
        hash.Add(SourceAddress);
        hash.Add(SourcePort);
        hash.Add(DestinationAddress);
        hash.Add(DestinationPort);
        return hash.ToHashCode();
    }

    public static bool operator ==(FlowKey left, FlowKey right) => left.Equals(right);
    public static bool operator !=(FlowKey left, FlowKey right) => !left.Equals(right);

    public override string ToString()
    {
        string protocol = Protocol switch
        {
            IpProtocol.Udp => "udp",
            IpProtocol.Tcp => "tcp",
            _ => "ip" + Protocol.ToString(CultureInfo.InvariantCulture),
        };
        string family = Family == AddressFamily.InterNetworkV6 ? " [v6]" : string.Empty;
        return $"{protocol}{family} {SourceAddress}:{SourcePort} -> {DestinationAddress}:{DestinationPort}";
    }
}

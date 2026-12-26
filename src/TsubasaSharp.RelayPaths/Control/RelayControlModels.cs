namespace TsubasaSharp.RelayPaths;

public abstract record RelayControlEvent;

public sealed record PeerDeclarationEvent(RelayFieldTag Tag, ushort Version, byte[] Payload) : RelayControlEvent;

public sealed record HopsReportedEvent(IReadOnlyList<HopStatus> Hops) : RelayControlEvent;

public sealed record PathReportReceivedEvent(PathReport Report) : RelayControlEvent;

public sealed class RelayIncomingResult
{
    public List<RelayControlEvent> Events { get; } = [];
    public bool Fresh { get; internal set; }
    public bool Repeat { get; internal set; }
}
namespace TsubasaSharp.Protocol;

/// <summary>Receive reorder settings shared by direct tunnels and the relay datagram rail. A null config disables reordering.</summary>
public sealed record ReorderConfig(int Depth, TimeSpan Hold, TimeSpan AcceptLate)
{
    public static ReorderConfig Default { get; } = new(256, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(1000));

    public string Describe() =>
        $"on depth={Depth} hold={(long)Hold.TotalMilliseconds}ms late={(long)AcceptLate.TotalMilliseconds}ms";
}

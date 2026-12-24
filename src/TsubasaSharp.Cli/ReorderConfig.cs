namespace TsubasaSharp.Cli;

/// <summary>CLI-side receive reorder settings. A null config keeps the pre-reorder baseline path.</summary>
internal sealed record ReorderConfig(int Depth, TimeSpan Hold, TimeSpan AcceptLate)
{
    public static ReorderConfig Default { get; } = new(256, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(1000));

    public string Describe() =>
        $"on depth={Depth} hold={(long)Hold.TotalMilliseconds}ms late={(long)AcceptLate.TotalMilliseconds}ms";
}

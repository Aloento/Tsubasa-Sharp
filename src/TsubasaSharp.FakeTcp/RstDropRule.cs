using System.Globalization;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Suppresses the Linux kernel's own RST for our fake-TCP source port. It uses one
/// iptables OUTPUT rule scoped to TCP, --sport PORT, --tcp-flags RST RST, the
/// project comment tag, and DROP; when iptables is absent it creates a dedicated
/// nft table for the port instead. It never touches routes, DNS, or any other rule.
/// </summary>
/// <remarks>
/// Ownership follows upstream: if a matching tagged rule (or nft table) already
/// exists, this handle does not own it and leaves it on Dispose. Only a rule this
/// handle inserted is removed, and the match always includes every field
/// (including the comment) so an operator's untagged rule is never touched.
/// Needs CAP_NET_ADMIN (usually root).
/// </remarks>
public sealed class RstDropRule : IDisposable
{
    internal const string Comment = "tsubasa-faketcp-rst-drop";
    internal const string IptablesExecutable = "iptables";
    internal const string NftExecutable = "nft";
    private const string NftChainSpec = "{ type filter hook output priority 0 ; }";

    private readonly ICommandRunner _runner;
    private readonly ushort _port;
    private int _removed;

    private RstDropRule(ushort port, bool owned, bool usedNft, ICommandRunner runner)
    {
        _port = port;
        Owned = owned;
        UsedNft = usedNft;
        _runner = runner;
    }

    public ushort Port => _port;

    /// <summary>True only if this instance inserted the rule/table and will remove it.</summary>
    public bool Owned { get; }

    /// <summary>True when the fallback nft table was used instead of iptables.</summary>
    public bool UsedNft { get; }

    /// <summary>Checks for or installs scoped RST suppression for a local TCP source port.</summary>
    public static RstDropRule Acquire(ushort port)
    {
        FakeTcpPlatform.EnsureLinuxSupported("fake-TCP RST suppression");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        return Acquire(port, ProcessCommandRunner.Instance);
    }

    internal static RstDropRule Acquire(ushort port, ICommandRunner runner)
    {
        CommandResult check = runner.Run(IptablesExecutable, IptablesArguments("-C", port));
        if (check.Succeeded)
            return new RstDropRule(port, owned: false, usedNft: false, runner);
        if (!check.NotFound)
        {
            CommandResult insert = runner.Run(IptablesExecutable, IptablesArguments("-I", port));
            if (!insert.Succeeded)
            {
                throw new InvalidOperationException(
                    $"fake-TCP RST suppression failed for TCP source port {port}: iptables -I could not add the DROP rule " +
                    $"(need root or CAP_NET_ADMIN): {insert.Describe()}");
            }
            return new RstDropRule(port, owned: true, usedNft: false, runner);
        }
        return AcquireNft(port, runner);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _removed, 1) != 0)
            return;
        if (!Owned)
            return;
        CommandResult result = UsedNft
            ? _runner.Run(NftExecutable, new[] { "delete", "table", "inet", NftTableName(_port) })
            : _runner.Run(IptablesExecutable, IptablesArguments("-D", _port));
        if (!result.Succeeded)
        {
            throw new IOException(
                $"failed to remove the fake-TCP RST suppression rule for TCP source port {_port}: {result.Describe()}");
        }
    }

    internal static string[] IptablesArguments(string operation, ushort port) =>
    [
        "-w", operation, "OUTPUT",
        "-p", "tcp",
        "--sport", port.ToString(CultureInfo.InvariantCulture),
        "--tcp-flags", "RST", "RST",
        "-m", "comment", "--comment", Comment,
        "-j", "DROP",
    ];

    internal static string NftTableName(ushort port) =>
        "tsubasa_faketcp_" + port.ToString(CultureInfo.InvariantCulture);

    internal static string[][] NftAddCommands(ushort port)
    {
        string table = NftTableName(port);
        string portText = port.ToString(CultureInfo.InvariantCulture);
        return
        [
            new[] { "add", "table", "inet", table },
            new[] { "add", "chain", "inet", table, "out", NftChainSpec },
            new[] { "add", "rule", "inet", table, "out", "tcp", "sport", portText, "tcp", "flags", "&", "rst", "==", "rst", "drop" },
        ];
    }

    private static RstDropRule AcquireNft(ushort port, ICommandRunner runner)
    {
        string table = NftTableName(port);
        CommandResult list = runner.Run(NftExecutable, new[] { "list", "table", "inet", table });
        if (list.Succeeded)
            return new RstDropRule(port, owned: false, usedNft: true, runner);
        if (list.NotFound)
        {
            throw new InvalidOperationException(
                $"fake-TCP RST suppression needs iptables or nftables, but neither executable was found (for TCP source port {port}); " +
                "install one, or run where the required CAP_NET_ADMIN capability is available");
        }
        foreach (string[] arguments in NftAddCommands(port))
        {
            CommandResult result = runner.Run(NftExecutable, arguments);
            if (!result.Succeeded)
            {
                _ = runner.Run(NftExecutable, new[] { "delete", "table", "inet", table });
                throw new InvalidOperationException(
                    $"fake-TCP RST suppression failed for TCP source port {port}: nft {string.Join(' ', arguments)} failed " +
                    $"(need root or CAP_NET_ADMIN): {result.Describe()}");
            }
        }
        return new RstDropRule(port, owned: true, usedNft: true, runner);
    }
}

using System.Globalization;
using System.Net.Sockets;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Suppresses the Linux kernel's own RST for our fake-TCP source port. IPv4 uses one
/// iptables OUTPUT rule scoped to TCP, --sport PORT, --tcp-flags RST RST, the
/// project comment tag, and DROP; IPv6 uses the equivalent ip6tables rule. When the
/// matching iptables binary is absent it creates a dedicated, family-specific nft table
/// for the port instead. It never touches routes, DNS, or any other rule.
/// </summary>
/// <remarks>
/// Ownership follows upstream: if a matching tagged rule (or nft table) already
/// exists, this handle does not own it and leaves it on Dispose. Only a rule this
/// handle inserted is removed, and the match always includes every field
/// (including the comment) so an operator's untagged rule is never touched.
/// IPv4 and IPv6 nft tables have distinct names, so disposing an IPv4 handle cannot
/// remove the IPv6 suppression still in use (and vice versa).
/// Needs CAP_NET_ADMIN (usually root).
/// </remarks>
public sealed class RstDropRule : IDisposable
{
    internal const string Comment = "tsubasa-faketcp-rst-drop";
    internal const string IptablesExecutable = "iptables";
    internal const string Iptables6Executable = "ip6tables";
    internal const string NftExecutable = "nft";
    private const string NftChainSpec = "{ type filter hook output priority 0 ; }";

    private readonly ICommandRunner _runner;
    private readonly ushort _port;
    private readonly AddressFamily _family;
    private int _removed;

    private RstDropRule(ushort port, AddressFamily family, bool owned, bool usedNft, ICommandRunner runner)
    {
        _port = port;
        _family = family;
        Owned = owned;
        UsedNft = usedNft;
        _runner = runner;
    }

    public ushort Port => _port;

    /// <summary>The address family whose kernel RSTs this rule suppresses (IPv4 or IPv6).</summary>
    public AddressFamily AddressFamily => _family;

    /// <summary>True only if this instance inserted the rule/table and will remove it.</summary>
    public bool Owned { get; }

    /// <summary>True when the fallback nft table was used instead of iptables.</summary>
    public bool UsedNft { get; }

    /// <summary>Checks for or installs scoped IPv4 RST suppression for a local TCP source port.</summary>
    public static RstDropRule Acquire(ushort port) => Acquire(port, AddressFamily.InterNetwork);

    /// <summary>Checks for or installs scoped RST suppression for the given IPv4 or IPv6 source port.</summary>
    public static RstDropRule Acquire(ushort port, AddressFamily addressFamily)
    {
        if (addressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentOutOfRangeException(nameof(addressFamily), "fake-TCP RST suppression supports only IPv4 and IPv6");
        FakeTcpPlatform.EnsureLinuxSupported("fake-TCP RST suppression");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        return Acquire(port, addressFamily, ProcessCommandRunner.Instance);
    }

    internal static RstDropRule Acquire(ushort port, ICommandRunner runner) =>
        Acquire(port, AddressFamily.InterNetwork, runner);

    internal static RstDropRule Acquire(ushort port, AddressFamily family, ICommandRunner runner)
    {
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        string executable = IptablesExecutableFor(family);
        CommandResult check = runner.Run(executable, IptablesArguments("-C", port));
        if (check.Succeeded)
            return new RstDropRule(port, family, owned: false, usedNft: false, runner);
        if (!check.NotFound)
        {
            CommandResult insert = runner.Run(executable, IptablesArguments("-I", port));
            if (!insert.Succeeded)
            {
                throw new InvalidOperationException(
                    $"fake-TCP RST suppression failed for TCP source port {port}: {executable} -I could not add the DROP rule " +
                    $"(need root or CAP_NET_ADMIN): {insert.Describe()}");
            }
            return new RstDropRule(port, family, owned: true, usedNft: false, runner);
        }
        return AcquireNft(port, family, runner);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _removed, 1) != 0)
            return;
        if (!Owned)
            return;
        CommandResult result = UsedNft
            ? _runner.Run(NftExecutable, new[] { "delete", "table", NftTableFamily(_family), NftTableName(_port, _family) })
            : _runner.Run(IptablesExecutableFor(_family), IptablesArguments("-D", _port));
        if (!result.Succeeded)
        {
            throw new IOException(
                $"failed to remove the fake-TCP RST suppression rule for TCP source port {_port}: {result.Describe()}");
        }
    }

    internal static string IptablesExecutableFor(AddressFamily family) =>
        family == AddressFamily.InterNetworkV6 ? Iptables6Executable : IptablesExecutable;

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

    internal static string NftTableName(ushort port, AddressFamily family) =>
        family == AddressFamily.InterNetworkV6
            ? "tsubasa_faketcp6_" + port.ToString(CultureInfo.InvariantCulture)
            : NftTableName(port);

    internal static string NftTableFamily(AddressFamily family) =>
        family == AddressFamily.InterNetworkV6 ? "ip6" : "inet";

    internal static string[][] NftAddCommands(ushort port) => NftAddCommands(port, AddressFamily.InterNetwork);

    internal static string[][] NftAddCommands(ushort port, AddressFamily family)
    {
        string nftFamily = NftTableFamily(family);
        string table = NftTableName(port, family);
        string portText = port.ToString(CultureInfo.InvariantCulture);
        return
        [
            new[] { "add", "table", nftFamily, table },
            new[] { "add", "chain", nftFamily, table, "out", NftChainSpec },
            new[] { "add", "rule", nftFamily, table, "out", "tcp", "sport", portText, "tcp", "flags", "&", "rst", "==", "rst", "drop" },
        ];
    }

    private static RstDropRule AcquireNft(ushort port, AddressFamily family, ICommandRunner runner)
    {
        string nftFamily = NftTableFamily(family);
        string table = NftTableName(port, family);
        CommandResult list = runner.Run(NftExecutable, new[] { "list", "table", nftFamily, table });
        if (list.Succeeded)
            return new RstDropRule(port, family, owned: false, usedNft: true, runner);
        if (list.NotFound)
        {
            throw new InvalidOperationException(
                $"fake-TCP RST suppression needs iptables or nftables, but neither executable was found (for TCP source port {port}); " +
                "install one, or run where the required CAP_NET_ADMIN capability is available");
        }
        foreach (string[] arguments in NftAddCommands(port, family))
        {
            CommandResult result = runner.Run(NftExecutable, arguments);
            if (!result.Succeeded)
            {
                _ = runner.Run(NftExecutable, new[] { "delete", "table", nftFamily, table });
                throw new InvalidOperationException(
                    $"fake-TCP RST suppression failed for TCP source port {port}: nft {string.Join(' ', arguments)} failed " +
                    $"(need root or CAP_NET_ADMIN): {result.Describe()}");
            }
        }
        return new RstDropRule(port, family, owned: true, usedNft: true, runner);
    }
}

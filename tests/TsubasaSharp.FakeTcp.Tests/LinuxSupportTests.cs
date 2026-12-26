using System.Net.Sockets;
using System.Runtime.InteropServices;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>
/// Portable checks for the Linux raw transport's policy pieces: RST-suppression rule
/// ownership with a scripted command runner, the classic-BPF port filter, the server
/// peer table, and the platform guard.
/// </summary>
public sealed class LinuxSupportTests
{
    private static CommandResult Ok() => new(0, string.Empty, string.Empty, false);
    private static CommandResult Fail(string stderr, int exitCode = 1) => new(exitCode, string.Empty, stderr, false);
    private static CommandResult Missing() => new(-1, string.Empty, "No such file or directory", true);

    private sealed class ScriptedRunner : ICommandRunner
    {
        private readonly Func<string, IReadOnlyList<string>, CommandResult> _handler;
        public List<(string File, string[] Args)> Calls { get; } = [];

        public ScriptedRunner(Func<string, IReadOnlyList<string>, CommandResult> handler) => _handler = handler;

        public CommandResult Run(string fileName, IReadOnlyList<string> arguments)
        {
            string[] args = arguments.ToArray();
            Calls.Add((fileName, args));
            return _handler(fileName, args);
        }
    }

    private static ScriptedRunner IptablesRunner(Func<string, string[], CommandResult> handler) =>
        new((file, args) => file == "iptables" ? handler(file, args.ToArray()) : throw new InvalidOperationException("unexpected executable " + file));

    [Fact]
    public void RstRule_ExistingTaggedRule_IsNotOwnedAndNotRemoved()
    {
        ScriptedRunner runner = IptablesRunner((_, _) => Ok());
        RstDropRule rule = RstDropRule.Acquire(4433, runner);
        Assert.False(rule.Owned);
        Assert.False(rule.UsedNft);
        Assert.Equal((ushort)4433, rule.Port);
        Assert.Single(runner.Calls);
        Assert.Equal("iptables", runner.Calls[0].File);
        Assert.Equal(RstDropRule.IptablesArguments("-C", 4433), runner.Calls[0].Args);

        rule.Dispose();
        rule.Dispose();
        Assert.Single(runner.Calls); // never deleted a rule this handle did not insert
    }

    [Fact]
    public void RstRule_InsertsExactScopedIptablesRule_AndDeletesOnlyOnDispose()
    {
        ScriptedRunner runner = IptablesRunner((_, args) => args[1] switch
        {
            "-C" => Fail("iptables: Bad rule (does a matching rule exist in that chain?)."),
            "-I" => Ok(),
            "-D" => Ok(),
            _ => throw new InvalidOperationException("unexpected iptables op " + args[1]),
        });
        RstDropRule rule = RstDropRule.Acquire(4433, runner);
        Assert.True(rule.Owned);
        Assert.False(rule.UsedNft);
        Assert.Equal(2, runner.Calls.Count);

        string[] insert = runner.Calls[1].Args;
        Assert.Equal(new[]
        {
            "-w", "-I", "OUTPUT", "-p", "tcp", "--sport", "4433", "--tcp-flags", "RST", "RST",
            "-m", "comment", "--comment", "tsubasa-faketcp-rst-drop", "-j", "DROP",
        }, insert);
        Assert.Equal("OUTPUT", insert[2]);
        Assert.Equal("4433", insert[6]);
        Assert.Equal("RST", insert[8]);
        Assert.Equal("RST", insert[9]);
        Assert.Equal("DROP", insert[^1]);

        rule.Dispose();
        Assert.Equal(3, runner.Calls.Count);
        string[] delete = runner.Calls[2].Args;
        Assert.Equal(RstDropRule.IptablesArguments("-D", 4433), delete);
        Assert.Equal(insert[..1].Concat(insert[2..]), delete[..1].Concat(delete[2..]));
        rule.Dispose();
        Assert.Equal(3, runner.Calls.Count);
    }

    [Fact]
    public void RstRule_InsertFailure_ExplainsMissingPrivileges()
    {
        ScriptedRunner runner = IptablesRunner((_, args) => args[1] switch
        {
            "-C" => Fail("iptables: Bad rule (does a matching rule exist in that chain?)."),
            "-I" => Fail("iptables v1.8.7 (legacy): Permission denied (you must be root)"),
            _ => throw new InvalidOperationException("unexpected delete after failed insert"),
        });
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RstDropRule.Acquire(4433, runner));
        Assert.Contains("4433", ex.Message);
        Assert.Contains("CAP_NET_ADMIN", ex.Message);
        Assert.Contains("Permission denied", ex.Message);
        Assert.Contains("iptables -I", ex.Message);
        Assert.Equal(2, runner.Calls.Count);
        Assert.DoesNotContain(runner.Calls, call => call.Args.Contains("-D"));
    }

    private static ScriptedRunner NftRunner(Func<string[], CommandResult> nft, bool iptablesMissing = true)
    {
        return new ScriptedRunner((file, args) =>
        {
            if (file == "iptables")
                return iptablesMissing ? Missing() : Fail("Bad rule");
            if (file == "nft")
                return nft(args.ToArray());
            throw new InvalidOperationException("unexpected executable " + file);
        });
    }

    [Fact]
    public void RstRule_FallsBackToDedicatedNftTable_WhenIptablesIsMissing()
    {
        ScriptedRunner runner = NftRunner(args => args[0] == "list"
            ? Fail("Error: No such file or directory")
            : Ok());
        RstDropRule rule = RstDropRule.Acquire(4433, runner);
        Assert.True(rule.Owned);
        Assert.True(rule.UsedNft);
        Assert.Equal("tsubasa_faketcp_4433", RstDropRule.NftTableName(4433));

        // iptables -C (not found), nft list table (not found), then exactly the three add commands.
        Assert.Equal(5, runner.Calls.Count);
        Assert.Equal("iptables", runner.Calls[0].File);
        Assert.Equal("nft", runner.Calls[1].File);
        Assert.Equal(new[] { "list", "table", "inet", "tsubasa_faketcp_4433" }, runner.Calls[1].Args);
        string[][] adds = RstDropRule.NftAddCommands(4433);
        for (int i = 0; i < adds.Length; i++)
            Assert.Equal(adds[i], runner.Calls[2 + i].Args);
        Assert.Equal(new[] { "add", "table", "inet", "tsubasa_faketcp_4433" }, adds[0]);
        Assert.Equal(new[] { "add", "chain", "inet", "tsubasa_faketcp_4433", "out", "{ type filter hook output priority 0 ; }" }, adds[1]);
        Assert.Equal(new[]
        {
            "add", "rule", "inet", "tsubasa_faketcp_4433", "out", "tcp", "sport", "4433", "tcp", "flags", "&", "rst", "==", "rst", "drop",
        }, adds[2]);

        rule.Dispose();
        Assert.Equal(6, runner.Calls.Count);
        Assert.Equal("nft", runner.Calls[5].File);
        Assert.Equal(new[] { "delete", "table", "inet", "tsubasa_faketcp_4433" }, runner.Calls[5].Args);
        rule.Dispose();
        Assert.Equal(6, runner.Calls.Count);
    }

    [Fact]
    public void RstRule_ExistingNftTable_IsNotOwnedAndNotRemoved()
    {
        ScriptedRunner runner = NftRunner(args => args[0] == "list" ? Ok() : throw new InvalidOperationException("must not add/delete a pre-existing table"));
        RstDropRule rule = RstDropRule.Acquire(4433, runner);
        Assert.False(rule.Owned);
        Assert.True(rule.UsedNft);
        Assert.Equal(2, runner.Calls.Count);
        rule.Dispose();
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public void RstRule_NeitherToolIsAvailable_ThrowsClearError()
    {
        ScriptedRunner runner = NftRunner(_ => Missing());
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RstDropRule.Acquire(4433, runner));
        Assert.Contains("needs iptables or nftables", ex.Message);
        Assert.Contains("4433", ex.Message);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public void RstRule_NftAddFailure_RollsBackOwnTableAndReports()
    {
        ScriptedRunner runner = NftRunner(args =>
        {
            if (args[0] == "list")
                return Fail("Error: No such file or directory");
            if (args[0] == "add" && args[1] == "rule")
                return Fail("Error: Could not process rule: Operation not permitted");
            return Ok();
        });
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RstDropRule.Acquire(4433, runner));
        Assert.Contains("4433", ex.Message);
        Assert.Contains("CAP_NET_ADMIN", ex.Message);
        Assert.Contains("Operation not permitted", ex.Message);
        Assert.Contains("add rule inet tsubasa_faketcp_4433", ex.Message);
        Assert.Equal(6, runner.Calls.Count);
        Assert.Equal(new[] { "delete", "table", "inet", "tsubasa_faketcp_4433" }, runner.Calls[5].Args);
    }

    [Fact]
    public void RstRule_DisposeFailure_ThrowsIOExceptionOnceWithPortAndStderr()
    {
        ScriptedRunner runner = IptablesRunner((_, args) => args[1] switch
        {
            "-C" => Fail("Bad rule"),
            "-I" => Ok(),
            "-D" => Fail("iptables: Permission denied (you must be root)"),
            _ => throw new InvalidOperationException("unexpected op"),
        });
        RstDropRule rule = RstDropRule.Acquire(4433, runner);
        IOException ex = Assert.Throws<IOException>(() => rule.Dispose());
        Assert.Contains("4433", ex.Message);
        Assert.Contains("failed to remove", ex.Message);
        Assert.Contains("Permission denied", ex.Message);
        rule.Dispose();
        Assert.Equal(3, runner.Calls.Count);
    }

    private static ScriptedRunner Ip6tablesRunner(Func<string, string[], CommandResult> handler) =>
        new((file, args) => file == "ip6tables" ? handler(file, args.ToArray()) : throw new InvalidOperationException("unexpected executable " + file));

    [Fact]
    public void RstRule_Ipv6ExistingTaggedRule_IsNotOwnedAndNotRemoved()
    {
        ScriptedRunner runner = Ip6tablesRunner((_, _) => Ok());
        RstDropRule rule = RstDropRule.Acquire(4433, AddressFamily.InterNetworkV6, runner);
        Assert.False(rule.Owned);
        Assert.False(rule.UsedNft);
        Assert.Equal(AddressFamily.InterNetworkV6, rule.AddressFamily);
        Assert.Equal((ushort)4433, rule.Port);
        Assert.Single(runner.Calls);
        Assert.Equal("ip6tables", runner.Calls[0].File);
        Assert.Equal(RstDropRule.IptablesArguments("-C", 4433), runner.Calls[0].Args);

        rule.Dispose();
        rule.Dispose();
        Assert.Single(runner.Calls); // an existing IPv6 rule is not ours to delete
    }

    [Fact]
    public void RstRule_Ipv6InsertsScopedIp6tablesRule_AndDeletesOnlyThatRule()
    {
        ScriptedRunner runner = Ip6tablesRunner((_, args) => args[1] switch
        {
            "-C" => Fail("ip6tables: Bad rule (does a matching rule exist in that chain?)."),
            "-I" => Ok(),
            "-D" => Ok(),
            _ => throw new InvalidOperationException("unexpected ip6tables op " + args[1]),
        });
        RstDropRule rule = RstDropRule.Acquire(4433, AddressFamily.InterNetworkV6, runner);
        Assert.True(rule.Owned);
        Assert.False(rule.UsedNft);
        Assert.Equal(AddressFamily.InterNetworkV6, rule.AddressFamily);
        Assert.Equal(2, runner.Calls.Count);
        Assert.All(runner.Calls, call => Assert.Equal("ip6tables", call.File));
        Assert.Equal(RstDropRule.IptablesArguments("-I", 4433), runner.Calls[1].Args);

        rule.Dispose();
        Assert.Equal(3, runner.Calls.Count);
        Assert.Equal("ip6tables", runner.Calls[2].File);
        Assert.Equal(RstDropRule.IptablesArguments("-D", 4433), runner.Calls[2].Args);
        rule.Dispose();
        Assert.Equal(3, runner.Calls.Count);
    }

    [Fact]
    public void RstRule_Ipv6InsertFailure_MentionsIp6tablesAndPrivilege()
    {
        ScriptedRunner runner = Ip6tablesRunner((_, args) => args[1] switch
        {
            "-C" => Fail("Bad rule"),
            "-I" => Fail("ip6tables v1.8.7 (legacy): Permission denied (you must be root)"),
            _ => throw new InvalidOperationException("unexpected delete after failed insert"),
        });
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RstDropRule.Acquire(4433, AddressFamily.InterNetworkV6, runner));
        Assert.Contains("4433", ex.Message);
        Assert.Contains("ip6tables -I", ex.Message);
        Assert.Contains("CAP_NET_ADMIN", ex.Message);
        Assert.Contains("Permission denied", ex.Message);
        Assert.Equal(2, runner.Calls.Count);
        Assert.DoesNotContain(runner.Calls, call => call.Args.Contains("-D"));
    }

    [Fact]
    public void RstRule_Ipv6FallsBackToIp6NftTable_AndDeletesOnlyOwnTable()
    {
        ScriptedRunner runner = new((file, args) =>
        {
            if (file == "ip6tables")
            {
                if (args[1] == "-C")
                    return Missing();
                throw new InvalidOperationException("unexpected ip6tables op " + args[1]);
            }
            if (file == "nft")
            {
                if (args[0] == "list")
                    return Fail("Error: No such file or directory");
                if (args[0] is "add" or "delete")
                    return Ok();
            }
            throw new InvalidOperationException("unexpected executable or nft op");
        });
        RstDropRule rule = RstDropRule.Acquire(4433, AddressFamily.InterNetworkV6, runner);
        Assert.True(rule.Owned);
        Assert.True(rule.UsedNft);
        Assert.Equal(AddressFamily.InterNetworkV6, rule.AddressFamily);
        Assert.Equal("tsubasa_faketcp6_4433", RstDropRule.NftTableName(4433, AddressFamily.InterNetworkV6));
        Assert.Equal(5, runner.Calls.Count);
        Assert.Equal("ip6tables", runner.Calls[0].File);
        Assert.Equal(RstDropRule.IptablesArguments("-C", 4433), runner.Calls[0].Args);
        Assert.Equal(new[] { "list", "table", "ip6", "tsubasa_faketcp6_4433" }, runner.Calls[1].Args);
        string[][] adds = RstDropRule.NftAddCommands(4433, AddressFamily.InterNetworkV6);
        Assert.Equal(3, adds.Length);
        for (int i = 0; i < adds.Length; i++)
        {
            Assert.Equal(adds[i], runner.Calls[2 + i].Args);
            Assert.Equal("ip6", adds[i][2]);
            Assert.Equal("tsubasa_faketcp6_4433", adds[i][3]);
        }

        rule.Dispose();
        Assert.Equal(6, runner.Calls.Count);
        Assert.Equal("nft", runner.Calls[5].File);
        Assert.Equal(new[] { "delete", "table", "ip6", "tsubasa_faketcp6_4433" }, runner.Calls[5].Args);
        rule.Dispose();
        Assert.Equal(6, runner.Calls.Count);
    }

    [Fact]
    public void RstRule_Ipv6ExistingNftTable_IsNotOwnedAndNotRemoved()
    {
        ScriptedRunner runner = new((file, args) =>
        {
            if (file == "ip6tables")
            {
                Assert.Equal("-C", args[1]);
                return Missing();
            }
            if (file == "nft" && args[0] == "list")
                return Ok();
            throw new InvalidOperationException("must not add or delete a pre-existing IPv6 table");
        });
        RstDropRule rule = RstDropRule.Acquire(4433, AddressFamily.InterNetworkV6, runner);
        Assert.False(rule.Owned);
        Assert.True(rule.UsedNft);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(new[] { "list", "table", "ip6", "tsubasa_faketcp6_4433" }, runner.Calls[1].Args);
        rule.Dispose();
        Assert.Equal(2, runner.Calls.Count);
    }

    private static uint RunBpf(SockFilter[] program, byte[] packet)
    {
        uint a = 0, x = 0;
        int pc = 0;
        while (pc < program.Length)
        {
            SockFilter ins = program[pc];
            switch (ins.Code)
            {
                case BpfFilter.BpfLoadByteAbsolute:
                    a = packet[(int)ins.K];
                    pc++;
                    break;
                case BpfFilter.BpfLoadHalfAbsolute:
                    a = (uint)((packet[(int)ins.K] << 8) | packet[(int)ins.K + 1]);
                    pc++;
                    break;
                case BpfFilter.BpfAndConstant:
                    a &= ins.K;
                    pc++;
                    break;
                case BpfFilter.BpfShiftLeftConstant:
                    a <<= (int)ins.K;
                    pc++;
                    break;
                case BpfFilter.BpfTax:
                    x = a;
                    pc++;
                    break;
                case BpfFilter.BpfLoadHalfIndirect:
                    a = (uint)((packet[(int)(x + ins.K)] << 8) | packet[(int)(x + ins.K + 1)]);
                    pc++;
                    break;
                case BpfFilter.BpfJumpEqualConstant:
                    pc += ((a == ins.K ? ins.Jt : ins.Jf) + 1);
                    break;
                case BpfFilter.BpfReturnConstant:
                    return ins.K;
                default:
                    throw new InvalidOperationException($"unexpected BPF opcode 0x{ins.Code:X2}");
            }
        }
        return 0;
    }

    [Fact]
    public void BpfFilter_MatchesTcpDestinationPortAtFixedAndOptionBearingIhl()
    {
        SockFilter[] filter = BpfFilter.BuildPortFilter(443);
        Assert.Equal(8, filter.Length);
        Assert.Equal(8, Marshal.SizeOf<SockFilter>());
        Assert.Equal(BpfFilter.BpfLoadByteAbsolute, filter[0].Code);
        Assert.Equal(BpfFilter.BpfReturnConstant, filter[6].Code);
        Assert.Equal(BpfFilter.AcceptAll, filter[6].K);
        Assert.Equal(0u, filter[7].K);

        byte[] syn = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, srcPort: 40000, dstPort: 443, fromClient: true);
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, syn));
        Assert.Equal(0u, RunBpf(BpfFilter.BuildPortFilter(8443), syn));
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, TestHelpers.WithIpv4Options(syn)));
        byte[] data = TestHelpers.BuildPacket(TcpFlags.Ack | TcpFlags.Psh, 1, 2, "abc"u8, srcPort: 40000, dstPort: 443, fromClient: true);
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, TestHelpers.WithIpv4Options(data)));

        // The filter narrows only by the local port: peer port and protocol are user-space checks.
        byte[] otherPeer = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, srcPort: 5555, dstPort: 443, fromClient: true);
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, otherPeer));
        byte[] otherDst = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, srcPort: 40000, dstPort: 8443, fromClient: true);
        Assert.Equal(0u, RunBpf(filter, otherDst));
        byte[] udp = syn.ToArray();
        udp[9] = 17; // IPv4 protocol = UDP: the port-only BPF still accepts, user space rejects it
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, udp));
        Assert.False(Ipv4Tcp.TryParse(udp, out ParsedTcpPacket _, out FakeTcpParseError error));
        Assert.Equal(FakeTcpParseError.NotTcp, error);
    }

    [Fact]
    public void BpfFilter6_MatchesTcpDestinationPortAtOffsetTwo()
    {
        SockFilter[] filter = BpfFilter.BuildPortFilter6(443);
        Assert.Equal(4, filter.Length);
        Assert.Equal(BpfFilter.BpfLoadHalfAbsolute, filter[0].Code);
        Assert.Equal(2u, filter[0].K);
        Assert.Equal(BpfFilter.BpfJumpEqualConstant, filter[1].Code);
        Assert.Equal(443u, filter[1].K);
        Assert.Equal(BpfFilter.BpfReturnConstant, filter[2].Code);
        Assert.Equal(BpfFilter.AcceptAll, filter[2].K);
        Assert.Equal(BpfFilter.BpfReturnConstant, filter[3].Code);
        Assert.Equal(0u, filter[3].K);

        byte[] syn = TestHelpers.BuildIpv6Packet(TcpFlags.Syn, 1000, 0, srcPort: 40000, dstPort: 443, fromClient: true);
        byte[] synSegment = syn[40..]; // raw IPv6/TCP sockets deliver the TCP segment without its IPv6 header
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, synSegment));
        Assert.Equal(0u, RunBpf(BpfFilter.BuildPortFilter6(8443), synSegment));

        byte[] withOptions = TestHelpers.BuildIpv6Packet(TcpFlags.Syn, 1000, 0, srcPort: 40000, dstPort: 443,
            options: new byte[] { 1, 1, 8, 10, 0, 0, 0, 1, 0, 0, 0, 2 });
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, withOptions[40..]));
        byte[] data = TestHelpers.BuildIpv6Packet(TcpFlags.Ack | TcpFlags.Psh, 1, 2, "abc"u8, srcPort: 40000, dstPort: 443);
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, data[40..]));

        // Only the destination port halfword is inspected; a matching source port does not pass.
        byte[] matchingSourceOnly = TestHelpers.BuildIpv6Packet(TcpFlags.Syn, 1000, 0, srcPort: 443, dstPort: 8443);
        Assert.Equal(0u, RunBpf(filter, matchingSourceOnly[40..]));
        byte[] otherPeer = TestHelpers.BuildIpv6Packet(TcpFlags.Syn, 1000, 0, srcPort: 5555, dstPort: 443);
        Assert.Equal(BpfFilter.AcceptAll, RunBpf(filter, otherPeer[40..]));
        // The synthesized IPv6 header must not be passed to this program: offset 2 is then a flow-label byte.
        Assert.Equal(0u, RunBpf(filter, syn));
    }

    [Fact]
    public void PlatformSupport_ReportsBothFamiliesEqually_AndUnknownFamilyAsUnsupported()
    {
        Assert.Equal(FakeTcpPlatform.IsSupported, FakeTcpPlatform.Supports(AddressFamily.InterNetwork));
        Assert.Equal(FakeTcpPlatform.IsSupported, FakeTcpPlatform.Supports(AddressFamily.InterNetworkV6));
        Assert.False(FakeTcpPlatform.Supports((AddressFamily)999));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(_ticks);
    }

    private static ParsedTcpPacket Parse(byte[] raw)
    {
        Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        return parsed;
    }

    private static byte[] SynFrom(ushort sourcePort) =>
        TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, srcPort: sourcePort, dstPort: 443, fromClient: true);

    [Fact]
    public void PeerTable_NonSynIsIgnored_SynCreatesAndExistingPeerIsReused()
    {
        ManualTimeProvider time = new();
        PeerTable table = new(0x1000, maxPeers: 10, peerTtl: TimeSpan.FromMinutes(5), sweepInterval: TimeSpan.FromSeconds(30), time);

        byte[] ack = TestHelpers.BuildPacket(TcpFlags.Ack, 1, 1, srcPort: 40000, dstPort: 443, fromClient: true);
        Assert.Null(table.GetOrCreate(Parse(ack)));
        Assert.Equal(0, table.Count);

        ReliableTcpChannel? first = table.GetOrCreate(Parse(SynFrom(40000)));
        Assert.NotNull(first);
        Assert.Equal(1, table.Count);
        Assert.True(first!.IsServer);
        Assert.Equal((uint)(0x1000 + 0x01000000), first.InitialSequenceNumber);
        Assert.Equal(TestHelpers.ServerIp, first.LocalEndPoint.Address);
        Assert.Equal((ushort)443, first.LocalEndPoint.Port);
        Assert.Equal(TestHelpers.ClientIp, first.RemoteEndPoint.Address);
        Assert.Equal((ushort)40000, first.RemoteEndPoint.Port);

        Assert.Same(first, table.GetOrCreate(Parse(ack))); // existing peers are refreshed even without SYN
        Assert.Same(first, table.GetOrCreate(Parse(SynFrom(40000))));
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), out ReliableTcpChannel? lookedUp));
        Assert.Same(first, lookedUp);

        ReliableTcpChannel? second = table.GetOrCreate(Parse(SynFrom(40001)));
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.Equal((uint)(0x1000 + 0x02000000), second!.InitialSequenceNumber);
        Assert.Equal(2, table.Count);
        Assert.False(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40002), out ReliableTcpChannel? _));

        table.Clear();
        Assert.Equal(0, table.Count);
        Assert.False(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), out _));
    }

    [Fact]
    public void PeerTable_MaxPeersDropsNewFlowsWithoutEvictingLiveOnes()
    {
        ManualTimeProvider time = new();
        PeerTable table = new(0, maxPeers: 2, peerTtl: TimeSpan.FromMinutes(5), sweepInterval: TimeSpan.FromSeconds(30), time);
        ReliableTcpChannel? first = table.GetOrCreate(Parse(SynFrom(40000)));
        ReliableTcpChannel? second = table.GetOrCreate(Parse(SynFrom(40001)));
        Assert.NotNull(first);
        Assert.NotNull(second);

        Assert.Null(table.GetOrCreate(Parse(SynFrom(40002))));
        Assert.Null(table.GetOrCreate(Parse(SynFrom(40002)))); // retried SYN still dropped while full
        Assert.Equal(2, table.Count);
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), out ReliableTcpChannel? keptFirst));
        Assert.Same(first, keptFirst);
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40001), out ReliableTcpChannel? keptSecond));
        Assert.Same(second, keptSecond);
    }

    [Fact]
    public void PeerTable_SweepsExpiredPeersOnNewSynAfterSweepInterval()
    {
        ManualTimeProvider time = new();
        PeerTable table = new(0, maxPeers: 2, peerTtl: TimeSpan.FromSeconds(10), sweepInterval: TimeSpan.FromSeconds(5), time);
        Assert.NotNull(table.GetOrCreate(Parse(SynFrom(40000)))); // t=0
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.NotNull(table.GetOrCreate(Parse(SynFrom(40001)))); // sweep runs; peer1 is 6s old and stays
        Assert.Equal(2, table.Count);
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), out _));

        time.Advance(TimeSpan.FromSeconds(6)); // t=12: peer1 idle 12s > 10s TTL; peer2 idle 6s; sweep interval elapsed
        ReliableTcpChannel? third = table.GetOrCreate(Parse(SynFrom(40002)));
        Assert.NotNull(third);
        Assert.Equal(2, table.Count);
        Assert.False(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), out _));
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40001), out _));
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40002), out _));
    }

    [Fact]
    public void PeerTable_ExistingPeerActivityRefreshesTtl()
    {
        ManualTimeProvider time = new();
        PeerTable table = new(0, maxPeers: 2, peerTtl: TimeSpan.FromSeconds(10), sweepInterval: TimeSpan.FromSeconds(5), time);
        ReliableTcpChannel? first = table.GetOrCreate(Parse(SynFrom(40000))); // t=0
        Assert.NotNull(first);
        time.Advance(TimeSpan.FromSeconds(6));
        byte[] data = TestHelpers.BuildPacket(TcpFlags.Ack | TcpFlags.Psh, 1001, 0, "x"u8, srcPort: 40000, dstPort: 443, fromClient: true);
        Assert.Same(first, table.GetOrCreate(Parse(data))); // refresh at t=6

        time.Advance(TimeSpan.FromSeconds(6)); // t=12: peer1 idle only 6s since refresh
        Assert.NotNull(table.GetOrCreate(Parse(SynFrom(40001)))); // triggers sweep, peer1 must survive
        Assert.Equal(2, table.Count);
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), out ReliableTcpChannel? kept));
        Assert.Same(first, kept);
    }

    [Fact]
    public void PlatformGuard_NonLinuxX64_ThrowsClearPlatformNotSupported_PortableCoreStillWorks()
    {
        if (FakeTcpPlatform.IsSupported)
            return; // this assertion is about non-Linux-x64 hosts such as the Windows build machine

        PlatformNotSupportedException acquire = Assert.Throws<PlatformNotSupportedException>(() => RstDropRule.Acquire(4433));
        Assert.Contains("Linux x64", acquire.Message);
        Assert.Contains("remain portable", acquire.Message);

        PlatformNotSupportedException bind = Assert.Throws<PlatformNotSupportedException>(() => FakeTcpListener.Bind(4433, 1));
        Assert.Contains("Linux x64", bind.Message);

        PlatformNotSupportedException dial = Assert.Throws<PlatformNotSupportedException>(() =>
            FakeTcpConnection.Dial(Ipv4Address.Parse("127.0.0.1"), 40000, Ipv4EndPoint.Parse("127.0.0.1:4433"), 1000, TimeSpan.FromMilliseconds(100)));
        Assert.Contains("Linux x64", dial.Message);

        // Portable codec + reliable endpoint remain usable on this host.
        ReliableTcpEndpoint client = new(TestHelpers.ClientIp, 40000, TestHelpers.ServerIp, 443, 1000, isServer: false);
        ReliableTcpEndpoint server = new(TestHelpers.ServerIp, 443, TestHelpers.ClientIp, 40000, 5000, isServer: true);
        TimeSpan now = TimeSpan.Zero;
        byte[]? syn = client.Open(now);
        Assert.NotNull(syn);
        server.OnPacket(syn, now);
        Assert.True(server.TryDequeueOutgoing(out byte[]? synAck) && synAck is not null);
        client.OnPacket(synAck, now);
        Assert.True(client.TryDequeueOutgoing(out byte[]? ack) && ack is not null);
        server.OnPacket(ack, now);
        Assert.True(client.Established && server.Established);
    }
    [Fact]
    public void LinuxAbiConstants_IpHeaderIncludeAndSockAddrLayout()
    {
        // Linux IP_HDRINCL is 3. Option 2 is IP_TTL on Linux (and IP_HDRINCL only on Windows);
        // using 2 here made the kernel prepend a second IPv4 header during the first E1 run.
        Assert.Equal(3, Libc.IP_HDRINCL);
        Assert.Equal(16, Marshal.SizeOf<SockAddrIn>());
        Assert.Equal(16, Marshal.SizeOf<SockFprog>());
        SockAddrIn loopback = SockAddrIn.For(Ipv4Address.Parse("127.0.0.1"), 0x1234);
        Assert.Equal((ushort)Libc.AF_INET, loopback.Family);
        Assert.Equal((ushort)0x3412, loopback.Port); // 0x1234 stored pre-swapped for network byte order
        Assert.Equal((byte)127, loopback.A);
        Assert.Equal((byte)0, loopback.B);
        Assert.Equal((byte)0, loopback.C);
        Assert.Equal((byte)1, loopback.D);
        Assert.Equal(unchecked((nuint)0), loopback.Zero);
    }

    [Fact]
    public void LinuxAbiConstants_Ipv6SockAddrAndControlMessageLayouts()
    {
        Assert.Equal(28, Marshal.SizeOf<SockAddrIn6>());
        Assert.Equal(56, Marshal.SizeOf<MsgHdr>());
        Assert.Equal(16, Marshal.SizeOf<IoVector>());
        Assert.Equal(16, Marshal.SizeOf<CmsgHdr>());
        Assert.Equal(10, Libc.AF_INET6);
        Assert.Equal(41, Libc.IPPROTO_IPV6);
        Assert.Equal(36, Libc.IPV6_HDRINCL);
        Assert.Equal(49, Libc.IPV6_RECVPKTINFO);
        Assert.Equal(50, Libc.IPV6_PKTINFO);
        Assert.Equal(0x20, Libc.MSG_TRUNC);

        Ipv6Address address = Ipv6Address.Parse("2001:db8::1");
        SockAddrIn6 endpoint = SockAddrIn6.For(address, 0x1234);
        Assert.Equal((ushort)Libc.AF_INET6, endpoint.Family);
        Assert.Equal((ushort)0x3412, endpoint.Port); // 0x1234 in network byte order on little-endian Linux
        Assert.Equal(0u, endpoint.FlowInfo);
        Assert.Equal(0u, endpoint.ScopeId);

        byte[] raw = new byte[28];
        nint buffer = Marshal.AllocHGlobal(raw.Length);
        try
        {
            Marshal.StructureToPtr(endpoint, buffer, false);
            Marshal.Copy(buffer, raw, 0, raw.Length);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        Assert.Equal((byte)10, raw[0]); // sa_family_t AF_INET6 in host byte order
        Assert.Equal((byte)0, raw[1]);
        Assert.Equal((byte)0x12, raw[2]); // sin6_port network byte order: 0x1234 is stored as 12 34
        Assert.Equal((byte)0x34, raw[3]);
        for (int i = 4; i < 8; i++)
            Assert.Equal((byte)0, raw[i]); // flowinfo
        byte[] expectedAddress = new byte[16];
        address.WriteTo(expectedAddress);
        Assert.Equal(expectedAddress, raw[8..24]);
        for (int i = 24; i < 28; i++)
            Assert.Equal((byte)0, raw[i]); // scope_id
    }

}

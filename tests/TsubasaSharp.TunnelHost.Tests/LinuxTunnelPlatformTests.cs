using System.Text.Json;
using TsubasaSharp.Tun.Runtime;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class LinuxTunnelPlatformTests
{
    private sealed class LinuxFakeState
    {
        public const string Iface = "tsubasa0";
        public const string TunnelCidr = "10.111.222.1/30";
        public const string Dns = "192.0.2.53";
        public const string Relay = "203.0.113.10";
        public const string Gateway = "192.0.2.1";
        public const string UpstreamDev = "eth0";

        public const string DefaultRoutesJson = "[{\"dst\":\"default\",\"gateway\":\"198.51.100.1\",\"dev\":\"eth9\",\"metric\":200},{\"dst\":\"default\",\"gateway\":\"192.0.2.1\",\"dev\":\"eth0\",\"metric\":100}]";

        public readonly HashSet<string> HalfRoutes = new(StringComparer.Ordinal);
        public readonly HashSet<string> AppliedBypass = new(StringComparer.Ordinal);
        public readonly HashSet<string> CoveredBypass = new(StringComparer.Ordinal) { Relay };
        public bool AddressAssigned;
        public bool DnsConfigured;
        public bool InterfaceExists = true;
        public FakeTunnelProcessRunner Runner { get; } = new();

        public LinuxFakeState() => Runner.Handler = Handle;

        private string AddressesJson() => AddressAssigned
            ? "[{\"ifname\":\"tsubasa0\",\"addr_info\":[{\"family\":\"inet\",\"local\":\"10.111.222.1\",\"prefixlen\":30}]}]"
            : "[]";

        private string ExactRoutesJson(string prefix)
        {
            if (prefix is "0.0.0.0/1" or "128.0.0.0/1")
            {
                return HalfRoutes.Contains(prefix)
                    ? "[{\"dst\":\"" + prefix + "\",\"dev\":\"tsubasa0\"}]"
                    : "[]";
            }
            string address = prefix.EndsWith("/32", StringComparison.Ordinal) ? prefix[..^3] : prefix;
            if (AppliedBypass.Contains(address) || CoveredBypass.Contains(address))
                return "[{\"dst\":\"" + address + "\",\"dev\":\"eth0\",\"gateway\":\"192.0.2.1\"}]";
            return "[]";
        }

        private static TunnelProcessResult Unexpected(string fileName, IReadOnlyList<string> arguments) =>
            new(97, string.Empty, "unexpected command: " + fileName + " " + string.Join(" ", arguments));

        private TunnelProcessResult Handle(string fileName, IReadOnlyList<string> arguments)
        {
            if (fileName == LinuxTunnelPlatform.IpExecutable)
                return HandleIp(arguments);
            if (fileName == LinuxTunnelPlatform.ResolvectlExecutable)
                return HandleResolvectl(arguments);
            return Unexpected(fileName, arguments);
        }

        private TunnelProcessResult HandleIp(IReadOnlyList<string> a)
        {
            if (a.SequenceEqual(["-j", "-4", "address", "show", "dev", Iface]))
                return FakeTunnelProcessRunner.Ok(AddressesJson());
            if (a.SequenceEqual(["-j", "-4", "route", "show", "dev", Iface, "table", "main"]))
                return FakeTunnelProcessRunner.Ok("[]");
            if (a.SequenceEqual(["-j", "-4", "route", "show", "default"]))
                return FakeTunnelProcessRunner.Ok(DefaultRoutesJson);
            if (a.Count == 6 && a[0] == "-j" && a[1] == "-4" && a[2] == "route" && a[3] == "show" && a[4] == "exact")
                return FakeTunnelProcessRunner.Ok(ExactRoutesJson(a[5]));
            if (a.SequenceEqual(["link", "set", "dev", Iface, "mtu", "1400"]))
                return FakeTunnelProcessRunner.Ok();
            if (a.SequenceEqual(["-4", "address", "add", TunnelCidr, "dev", Iface]))
            {
                AddressAssigned = true;
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["link", "set", "dev", Iface, "up"]))
                return FakeTunnelProcessRunner.Ok();
            if (a.Count == 6 && a[0] == "-4" && a[1] == "route" && a[2] == "add" && a[4] == "dev" && a[5] == Iface && a[3] is "0.0.0.0/1" or "128.0.0.0/1")
            {
                HalfRoutes.Add(a[3]);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["-4", "route", "add", Dns + "/32", "via", Gateway, "dev", UpstreamDev]))
            {
                AppliedBypass.Add(Dns);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.Count == 6 && a[0] == "-4" && a[1] == "route" && a[2] == "del" && a[4] == "dev" && a[5] == Iface && a[3] is "0.0.0.0/1" or "128.0.0.0/1")
            {
                HalfRoutes.Remove(a[3]);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["-4", "address", "del", TunnelCidr, "dev", Iface]))
            {
                AddressAssigned = false;
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["-4", "route", "del", Dns + "/32", "via", Gateway, "dev", UpstreamDev]))
            {
                AppliedBypass.Remove(Dns);
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["link", "set", "dev", Iface, "down"]))
                return FakeTunnelProcessRunner.Ok();
            return Unexpected("ip", a);
        }

        private TunnelProcessResult HandleResolvectl(IReadOnlyList<string> a)
        {
            if (a.SequenceEqual(["dns", Iface]))
                return FakeTunnelProcessRunner.Ok(DnsConfigured ? "Link 2 (tsubasa0): 192.0.2.53\n" : "Link 2 (tsubasa0):\n");
            if (a.SequenceEqual(["domain", Iface]))
                return FakeTunnelProcessRunner.Ok(DnsConfigured ? "Link 2 (tsubasa0): ~.\n" : "Link 2 (tsubasa0):\n");
            if (a.SequenceEqual(["dns", Iface, Dns]))
            {
                DnsConfigured = true;
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.SequenceEqual(["domain", Iface, "~."]) || a.SequenceEqual(["default-route", Iface, "yes"]))
                return FakeTunnelProcessRunner.Ok();
            if (a.SequenceEqual(["revert", Iface]))
            {
                DnsConfigured = false;
                return FakeTunnelProcessRunner.Ok();
            }
            return Unexpected("resolvectl", a);
        }
    }

    [Fact]
    public async Task Capture_reads_clean_interface_selects_lowest_metric_default_and_records_bypass_coverage_only()
    {
        var state = new LinuxFakeState();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists);
        TunnelPlatformRequest request = TestPlatformRequests.Create();

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        Assert.Equal(LinuxTunnelPlatform.PlatformName, platform.Id);
        Assert.Equal(LinuxTunnelPlatform.PlatformName, snapshot.PlatformId);
        Assert.Equal(LinuxFakeState.Iface, snapshot.InterfaceName);
        JsonElement original = snapshot.OriginalState;
        Assert.Equal(LinuxFakeState.Gateway, original.GetProperty("upstreamGateway").GetString());
        Assert.Equal(LinuxFakeState.UpstreamDev, original.GetProperty("upstreamInterface").GetString());
        Assert.Equal(2, original.GetProperty("defaultRoutes").GetArrayLength());
        JsonElement bypass = original.GetProperty("bypass");
        Assert.Equal(2, bypass.GetArrayLength());
        Assert.False(bypass[0].GetProperty("covered").GetBoolean());
        Assert.Equal(LinuxFakeState.Dns, bypass[0].GetProperty("address").GetString());
        Assert.True(bypass[1].GetProperty("covered").GetBoolean());
        Assert.Equal(LinuxFakeState.Relay, bypass[1].GetProperty("address").GetString());
        Assert.Equal(0, original.GetProperty("addresses").GetArrayLength());
        Assert.Equal(0, original.GetProperty("dnsServers").GetArrayLength());
        Assert.Equal(0, original.GetProperty("dnsDomains").GetArrayLength());

        TestPlatformRequests.AssertCommands(state.Runner,
            "ip -j -4 address show dev tsubasa0",
            "ip -j -4 route show dev tsubasa0 table main",
            "resolvectl dns tsubasa0",
            "resolvectl domain tsubasa0",
            "ip -j -4 route show default",
            "ip -j -4 route show exact 192.0.2.53/32",
            "ip -j -4 route show exact 203.0.113.10/32");
        Assert.Equal(new[] { "-j", "-4", "address", "show", "dev", "tsubasa0" }, state.Runner.Calls[0].Arguments);
    }

    [Fact]
    public async Task Capture_rejects_dirty_interface_and_missing_usable_default_route_before_any_mutation()
    {
        var runner = new FakeTunnelProcessRunner
        {
            Handler = (_, _) => FakeTunnelProcessRunner.Ok("[{\"ifname\":\"tsubasa0\",\"addr_info\":[{\"family\":\"inet\",\"local\":\"10.0.0.9\",\"prefixlen\":24}]}]"),
        };
        var platform = new LinuxTunnelPlatform(runner, _ => true);

        TunnelPlatformException dirty = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.CaptureAsync(TestPlatformRequests.Create()));
        Assert.Equal(LinuxTunnelPlatform.PlatformName, dirty.PlatformId);
        Assert.Contains("already has IPv4 addresses", dirty.Message);
        Assert.Single(runner.Calls);

        var cleanRunner = new FakeTunnelProcessRunner();
        cleanRunner.Handler = (file, args) =>
        {
            string command = string.Join(" ", args);
            if (file == LinuxTunnelPlatform.ResolvectlExecutable)
                return FakeTunnelProcessRunner.Ok("Link 2 (tsubasa0):\n");
            if (command.EndsWith("route show default", StringComparison.Ordinal))
                return FakeTunnelProcessRunner.Ok("[{\"dst\":\"default\",\"nexthop\":[{\"gateway\":\"192.0.2.1\",\"dev\":\"eth0\"}]}]");
            return FakeTunnelProcessRunner.Ok("[]");
        };
        var cleanPlatform = new LinuxTunnelPlatform(cleanRunner, _ => true);
        TunnelPlatformException noDefault = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await cleanPlatform.CaptureAsync(TestPlatformRequests.Create()));
        Assert.Contains("No supported IPv4 default route", noDefault.Message);
        Assert.Equal(5, cleanRunner.Calls.Count);
        Assert.DoesNotContain(cleanRunner.Calls, call => call.Arguments.Contains("add") || call.Arguments.Contains("del") || call.Arguments.Contains("set"));
    }

    [Fact]
    public async Task Apply_and_restore_use_ordered_argument_arrays_and_leave_covered_bypass_untouched()
    {
        var state = new LinuxFakeState();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists);
        TunnelPlatformRequest request = TestPlatformRequests.Create();
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        state.Runner.Calls.Clear();

        await platform.ApplyAsync(snapshot, request);

        TestPlatformRequests.AssertCommands(state.Runner,
            "ip link set dev tsubasa0 mtu 1400",
            "ip -4 address add 10.111.222.1/30 dev tsubasa0",
            "ip link set dev tsubasa0 up",
            "ip -4 route add 192.0.2.53/32 via 192.0.2.1 dev eth0",
            "ip -4 route add 0.0.0.0/1 dev tsubasa0",
            "ip -4 route add 128.0.0.0/1 dev tsubasa0",
            "resolvectl dns tsubasa0 192.0.2.53",
            "resolvectl domain tsubasa0 ~.",
            "resolvectl default-route tsubasa0 yes");
        Assert.True(state.AddressAssigned);
        Assert.True(state.DnsConfigured);
        Assert.Equal(new[] { "0.0.0.0/1", "128.0.0.0/1" }, state.HalfRoutes.OrderBy(static value => value, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { LinuxFakeState.Dns }, state.AppliedBypass.ToArray());
        Assert.Equal(new[] { LinuxFakeState.Relay }, state.CoveredBypass.ToArray());

        state.Runner.Calls.Clear();
        await platform.RestoreAsync(snapshot, request);

        TestPlatformRequests.AssertCommands(state.Runner,
            "ip -j -4 route show exact 0.0.0.0/1",
            "ip -4 route del 0.0.0.0/1 dev tsubasa0",
            "ip -j -4 route show exact 128.0.0.0/1",
            "ip -4 route del 128.0.0.0/1 dev tsubasa0",
            "ip -j -4 address show dev tsubasa0",
            "ip -4 address del 10.111.222.1/30 dev tsubasa0",
            "resolvectl revert tsubasa0",
            "ip link set dev tsubasa0 down",
            "ip -j -4 route show exact 192.0.2.53/32",
            "ip -4 route del 192.0.2.53/32 via 192.0.2.1 dev eth0");
        Assert.False(state.AddressAssigned);
        Assert.False(state.DnsConfigured);
        Assert.Empty(state.HalfRoutes);
        Assert.Empty(state.AppliedBypass);
        Assert.Equal(new[] { LinuxFakeState.Relay }, state.CoveredBypass.ToArray());
        Assert.DoesNotContain(state.Runner.Calls, call => call.Arguments.Contains("del") && call.Arguments.Contains("203.0.113.10/32"));
    }

    [Fact]
    public async Task Restore_after_interface_disappearance_still_removes_uncovered_bypass_routes_only()
    {
        var state = new LinuxFakeState();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists);
        TunnelPlatformRequest request = TestPlatformRequests.Create();
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        await platform.ApplyAsync(snapshot, request);
        state.Runner.Calls.Clear();
        state.InterfaceExists = false;

        await platform.RestoreAsync(snapshot, request);

        TestPlatformRequests.AssertCommands(state.Runner,
            "ip -j -4 route show exact 192.0.2.53/32",
            "ip -4 route del 192.0.2.53/32 via 192.0.2.1 dev eth0");
        Assert.Empty(state.AppliedBypass);
        Assert.Equal(new[] { LinuxFakeState.Relay }, state.CoveredBypass.ToArray());
        Assert.DoesNotContain(state.Runner.Calls, call => call.Arguments.Contains("down") || call.Arguments.Contains("revert"));
    }

    [Fact]
    public async Task Invalid_interface_is_rejected_before_any_process_is_started_and_nonzero_exit_is_a_platform_failure()
    {
        var state = new LinuxFakeState();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists);

        await Assert.ThrowsAsync<ArgumentException>(async () => await platform.CaptureAsync(TestPlatformRequests.Create("tsubasa0; touch marker")));
        Assert.Empty(state.Runner.Calls);

        var failing = new FakeTunnelProcessRunner { Handler = (_, _) => new TunnelProcessResult(2, string.Empty, "permission denied\nfor operation") };
        var failingPlatform = new LinuxTunnelPlatform(failing, _ => true);
        TunnelPlatformException error = await Assert.ThrowsAsync<TunnelPlatformException>(async () => await failingPlatform.CaptureAsync(TestPlatformRequests.Create()));
        Assert.Contains("capture failed", error.Message);
        Assert.Contains("exited with code 2", error.Message);
        Assert.Equal("permission denied for operation", error.Message[(error.Message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]);
        Assert.Single(failing.Calls);
    }

    [Fact]
    public async Task Default_resolvectl_backend_snapshot_builds_an_interface_bound_protector_and_rejects_a_resolvconf_request()
    {
        var state = new LinuxFakeState();
        var platform = new LinuxTunnelPlatform(state.Runner, _ => state.InterfaceExists);
        TunnelPlatformRequest request = TestPlatformRequests.Create();
        Assert.True(platform.SupportsSocketProtection);

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        TunnelPlatformSnapshot snapshotAgain = await platform.CaptureAsync(request);

        var protector = Assert.IsType<LinuxInterfaceSocketProtector>(platform.CreateSocketProtector(snapshot, request));
        Assert.Equal(LinuxFakeState.UpstreamDev, protector.UpstreamInterface);
        Assert.Equal(LinuxFakeState.UpstreamDev, Assert.IsType<LinuxInterfaceSocketProtector>(platform.CreateSocketProtector(snapshotAgain, request)).UpstreamInterface);
        Assert.StartsWith("{", snapshot.OriginalState.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("originalResolvConf", snapshot.OriginalState.GetRawText(), StringComparison.Ordinal);

        state.Runner.Calls.Clear();
        TunnelPlatformRequest resolvConf = request with { LinuxDnsBackend = LinuxDnsBackend.ResolvConf };
        await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.CaptureAsync(resolvConf));
        TunnelPlatformException protectError = Assert.Throws<TunnelPlatformException>(() => platform.CreateSocketProtector(snapshot, resolvConf));
        Assert.Contains("DNS backend does not match", protectError.Message);
        await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.ApplyAsync(snapshot, resolvConf));
        await Assert.ThrowsAsync<TunnelPlatformException>(async () => await platform.RestoreAsync(snapshot, resolvConf));
        Assert.Empty(state.Runner.Calls);
    }
}

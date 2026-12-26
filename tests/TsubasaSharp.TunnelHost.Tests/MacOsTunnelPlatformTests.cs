using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class MacOsTunnelPlatformTests
{
    private const string Iface = "utun4";
    private const string UpstreamIface = "en0";
    private const string Gateway4 = "192.168.1.10";
    private const string Gateway6 = "fe80::1";
    private const string Dns4 = "192.0.2.53";
    private const string Relay4 = "203.0.113.10";
    private const string Dns6 = "2001:db8::53";
    private const string Relay6 = "2001:db8:1::10";
    private const string TunnelRouteLink = "link#12";

    private sealed record FakeRoute(AddressFamily Family, string Interface, string? Gateway, IPAddress Network, int Prefix, string Flags);

    private sealed class MacOsFakeState
    {
        public readonly FakeTunnelProcessRunner Runner = new();
        public readonly List<FakeRoute> Routes = new();
        public readonly Dictionary<string, string[]> Enabled = new(StringComparer.Ordinal)
        {
            ["Wi-Fi"] = ["192.168.1.1"],
            ["Ethernet"] = [],
        };
        public readonly Dictionary<string, string[]> Disabled = new(StringComparer.Ordinal);
        public readonly List<string> Mutations = new();
        public int? Mtu { get; private set; }
        public bool HasV4 { get; private set; }
        public bool HasV6 { get; private set; }
        public string? InterfaceOverride { get; set; }
        public bool DenyTunnelDelete { get; set; }
        public bool InterfacePresent { get; set; } = true;

        public MacOsFakeState(bool ipv6 = true)
        {
            Runner.Handler = Handle;
            AddRoute(UpstreamIface, Gateway4, "0.0.0.0/0", "UP,GATEWAY,DONE,STATIC");
            if (ipv6)
                AddRoute(UpstreamIface, Gateway6 + "%" + UpstreamIface, "::/0", "UP,GATEWAY,DONE,STATIC");
        }

        public FakeRoute AddRoute(string iface, string? gateway, string cidr, string flags)
        {
            (IPAddress network, int prefix) = ParseCidr(cidr);
            var route = new FakeRoute(network.AddressFamily, iface, gateway, network, prefix, flags);
            Routes.Add(route);
            return route;
        }

        public void RemoveRouteDirect(string iface, string cidr)
        {
            (IPAddress network, int prefix) = ParseCidr(cidr);
            Routes.RemoveAll(r => r.Interface == iface && r.Prefix == prefix && r.Network.Equals(network));
        }

        public bool HasRoute(string iface, string cidr)
        {
            (IPAddress network, int prefix) = ParseCidr(cidr);
            return Routes.Any(r => r.Interface == iface && r.Prefix == prefix && r.Network.Equals(network));
        }

        public int CountRoutes(string iface) => Routes.Count(r => r.Interface == iface);

        public string[] Commands() => Runner.Calls.Select(static c => c.Render()).ToArray();

        private static TunnelProcessResult Unexpected(string file, IReadOnlyList<string> arguments) =>
            new(97, string.Empty, "unexpected command: " + file + " " + string.Join(" ", arguments));

        private TunnelProcessResult Handle(string file, IReadOnlyList<string> arguments) => file switch
        {
            MacOsTunnelPlatform.IfconfigExecutable => HandleIfconfig(arguments),
            MacOsTunnelPlatform.RouteExecutable => HandleRoute(arguments),
            MacOsTunnelPlatform.NetworkSetupExecutable => HandleNetworkSetup(arguments),
            _ => Unexpected(file, arguments),
        };

        private TunnelProcessResult HandleIfconfig(IReadOnlyList<string> a)
        {
            if (!InterfacePresent)
                return new TunnelProcessResult(1, string.Empty, "ifconfig: interface " + Iface + " does not exist\n");
            if (a.Count == 1 && a[0] == Iface)
                return FakeTunnelProcessRunner.Ok(InterfaceOutput());
            if (a.Count == 3 && a[0] == Iface && a[1] == "mtu")
            {
                Mtu = int.Parse(a[2], CultureInfo.InvariantCulture);
                Mutations.Add("ifconfig " + string.Join(" ", a));
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.Count >= 3 && a[0] == Iface && a[1] == "inet")
            {
                HasV4 = true;
                Mutations.Add("ifconfig " + string.Join(" ", a));
                return FakeTunnelProcessRunner.Ok();
            }
            if (a.Count >= 3 && a[0] == Iface && a[1] == "inet6")
            {
                HasV6 = true;
                Mutations.Add("ifconfig " + string.Join(" ", a));
                return FakeTunnelProcessRunner.Ok();
            }
            return Unexpected(MacOsTunnelPlatform.IfconfigExecutable, a);
        }

        private string InterfaceOutput()
        {
            if (InterfaceOverride is not null)
                return InterfaceOverride;
            var output = new StringBuilder();
            output.Append(Iface).Append(": flags=8051 mtu ").Append((Mtu ?? 1500).ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (HasV4)
                output.Append("\tinet 10.111.222.1 --> 10.111.222.1 netmask 0xfffffffc\n");
            if (HasV6)
                output.Append("\tinet6 fd00:111:222::1 prefixlen 126\n");
            else
                output.Append("\tinet6 fe80::abcd%utun4 prefixlen 64 tentative\n");
            return output.ToString();
        }

        private TunnelProcessResult HandleRoute(IReadOnlyList<string> a)
        {
            if (a.Count == 4 && a[0] == "-n" && a[1] == "get")
                return HandleRouteGet(a[2], a[3]);
            if (a.Count >= 5 && a[0] == "-n" && a[1] == "add")
                return HandleRouteAdd(a);
            if (a.Count >= 5 && a[0] == "-n" && a[1] == "delete")
                return HandleRouteDelete(a);
            return Unexpected(MacOsTunnelPlatform.RouteExecutable, a);
        }

        private TunnelProcessResult HandleRouteGet(string familyFlag, string destination)
        {
            AddressFamily family = AddressFamilyFromFlag(familyFlag);
            int maxPrefix = MaxPrefix(family);
            bool isDefault = destination == "default";
            FakeRoute? match;
            if (isDefault)
            {
                match = Routes.FirstOrDefault(r => r.Family == family && r.Prefix == 0);
            }
            else
            {
                IPAddress address = StripZone(destination);
                match = Routes.Where(r => r.Family == family && Contains(r.Network, r.Prefix, address))
                    .OrderByDescending(static r => r.Prefix)
                    .FirstOrDefault();
            }
            if (match is null)
                return MissingRoute();
            bool synthesized = !isDefault && match.Prefix < maxPrefix;
            string shownDestination = isDefault ? "default" : destination;
            string mask = isDefault ? "default" : FullMask(family);
            string flags = synthesized ? AddFlags(match.Flags, "HOST", "WASCLONED") : match.Flags;
            var output = new StringBuilder();
            output.Append("   route to: ").Append(shownDestination).Append('\n');
            output.Append("destination: ").Append(shownDestination).Append('\n');
            output.Append("       mask: ").Append(mask).Append('\n');
            if (match.Gateway is not null)
                output.Append("    gateway: ").Append(match.Gateway).Append('\n');
            output.Append("  interface: ").Append(match.Interface).Append('\n');
            output.Append("      flags: <").Append(flags).Append(">\n");
            return FakeTunnelProcessRunner.Ok(output.ToString());
        }

        private TunnelProcessResult HandleRouteAdd(IReadOnlyList<string> a)
        {
            AddressFamily family = AddressFamilyFromFlag(a[2]);
            int maxPrefix = MaxPrefix(family);
            bool host = a[3] == "-host";
            string destination = a[4];
            IPAddress network;
            int prefix;
            if (host)
            {
                network = IPAddress.Parse(destination);
                prefix = maxPrefix;
            }
            else
            {
                (network, prefix) = ParseCidr(destination);
            }
            string? gateway;
            string iface;
            if (a.Count == 7 && a[5] == "-interface")
            {
                iface = a[6];
                gateway = TunnelRouteLink;
            }
            else if (a.Count == 6)
            {
                gateway = a[5];
                iface = InferInterface(gateway);
            }
            else
            {
                return Unexpected(MacOsTunnelPlatform.RouteExecutable, a);
            }
            if (Routes.Any(r => r.Family == family && r.Prefix == prefix && r.Network.Equals(network)))
                return new TunnelProcessResult(1, string.Empty, "route: writing to routing socket: File exists\n");
            Routes.Add(new FakeRoute(family, iface, gateway, network, prefix, host ? "UP,HOST,DONE,STATIC" : "UP,STATIC"));
            Mutations.Add("route " + string.Join(" ", a));
            return FakeTunnelProcessRunner.Ok();
        }

        private TunnelProcessResult HandleRouteDelete(IReadOnlyList<string> a)
        {
            AddressFamily family = AddressFamilyFromFlag(a[2]);
            int maxPrefix = MaxPrefix(family);
            if (a[3] == "-net")
            {
                if (DenyTunnelDelete)
                    return new TunnelProcessResult(2, string.Empty, "route: writing to routing socket: Operation not permitted\n");
                if (a.Count != 7 || a[5] != "-interface")
                    return Unexpected(MacOsTunnelPlatform.RouteExecutable, a);
                (IPAddress network, int prefix) = ParseCidr(a[4]);
                string iface = a[6];
                int removed = Routes.RemoveAll(r => r.Family == family && r.Prefix == prefix && r.Network.Equals(network) && r.Interface == iface);
                if (removed == 0)
                    return MissingRoute();
                Mutations.Add("route " + string.Join(" ", a));
                return FakeTunnelProcessRunner.Ok();
            }
            if (a[3] == "-host")
            {
                IPAddress address = IPAddress.Parse(a[4]);
                string? gateway = null;
                string? iface = null;
                if (a.Count == 7 && a[5] == "-interface")
                    iface = a[6];
                else if (a.Count == 6)
                    gateway = a[5];
                else
                    return Unexpected(MacOsTunnelPlatform.RouteExecutable, a);
                FakeRoute? existing = Routes.FirstOrDefault(r => r.Family == family && r.Prefix == maxPrefix && r.Network.Equals(address)
                    && (iface is null ? r.Gateway == gateway : r.Interface == iface));
                if (existing is null)
                    return MissingRoute();
                Routes.Remove(existing);
                Mutations.Add("route " + string.Join(" ", a));
                return FakeTunnelProcessRunner.Ok();
            }
            return Unexpected(MacOsTunnelPlatform.RouteExecutable, a);
        }

        private static TunnelProcessResult MissingRoute() =>
            new(1, string.Empty, "route: writing to routing socket: not in table\n");

        private string InferInterface(string gateway)
        {
            int zone = gateway.IndexOf('%');
            if (zone >= 0)
                return gateway[(zone + 1)..];
            return Routes.FirstOrDefault(r => r.Gateway == gateway)?.Interface ?? UpstreamIface;
        }

        private TunnelProcessResult HandleNetworkSetup(IReadOnlyList<string> a)
        {
            if (a.Count == 1 && a[0] == "-listallnetworkservices")
            {
                var output = new StringBuilder("An asterisk (*) denotes that a network service is disabled.\n");
                foreach (string service in Enabled.Keys)
                    output.Append(service).Append('\n');
                foreach (string service in Disabled.Keys)
                    output.Append('*').Append(service).Append('\n');
                return FakeTunnelProcessRunner.Ok(output.ToString());
            }
            if (a.Count == 2 && a[0] == "-getdnsservers")
            {
                if (!TryGetService(a[1], out string[]? servers))
                    return new TunnelProcessResult(1, string.Empty, "** Error: " + a[1] + " is not a recognized network service.\n");
                if (servers.Length == 0)
                    return FakeTunnelProcessRunner.Ok($"There aren't any DNS Servers set on {a[1]}.\n");
                return FakeTunnelProcessRunner.Ok(string.Join('\n', servers));
            }
            if (a.Count >= 2 && a[0] == "-setdnsservers")
            {
                if (!TryGetService(a[1], out _))
                    return new TunnelProcessResult(1, string.Empty, "** Error: " + a[1] + " is not a recognized network service.\n");
                string[] servers = a.Skip(2).ToArray();
                if (servers.Length == 1 && string.Equals(servers[0], "empty", StringComparison.OrdinalIgnoreCase))
                    servers = [];
                else
                {
                    foreach (string server in servers)
                    {
                        if (!IPAddress.TryParse(server, out _))
                            return new TunnelProcessResult(1, string.Empty, "** Error: invalid DNS server " + server + ".\n");
                    }
                }
                if (Enabled.ContainsKey(a[1]))
                    Enabled[a[1]] = servers;
                else
                    Disabled[a[1]] = servers;
                Mutations.Add("networksetup " + string.Join(" ", a));
                return FakeTunnelProcessRunner.Ok();
            }
            return Unexpected(MacOsTunnelPlatform.NetworkSetupExecutable, a);
        }

        private bool TryGetService(string service, out string[] servers)
        {
            if (Enabled.TryGetValue(service, out servers!) || Disabled.TryGetValue(service, out servers!))
                return true;
            servers = [];
            return false;
        }

        private static (IPAddress Network, int Prefix) ParseCidr(string cidr)
        {
            string[] parts = cidr.Split('/');
            IPAddress address = IPAddress.Parse(parts[0]);
            int prefix = parts.Length == 2 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : address.GetAddressBytes().Length * 8;
            return (MaskAddress(address, prefix), prefix);
        }

        private static bool Contains(IPAddress network, int prefix, IPAddress address)
        {
            if (network.AddressFamily != address.AddressFamily)
                return false;
            return MaskAddress(address, prefix).Equals(network);
        }

        private static IPAddress MaskAddress(IPAddress address, int prefix)
        {
            byte[] bytes = address.GetAddressBytes();
            int remaining = prefix;
            for (int i = 0; i < bytes.Length; i++)
            {
                if (remaining >= 8)
                {
                    remaining -= 8;
                    continue;
                }
                bytes[i] = remaining <= 0 ? (byte)0 : (byte)(bytes[i] & (0xFF << (8 - remaining)));
                remaining = 0;
            }
            return new IPAddress(bytes);
        }

        private static string FullMask(AddressFamily family) => family == AddressFamily.InterNetworkV6
            ? "ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff"
            : "255.255.255.255";

        private static int MaxPrefix(AddressFamily family) => family == AddressFamily.InterNetworkV6 ? 128 : 32;

        private static AddressFamily AddressFamilyFromFlag(string flag) => flag == "-inet6"
            ? AddressFamily.InterNetworkV6
            : flag == "-inet" ? AddressFamily.InterNetwork
            : throw new InvalidOperationException("unexpected family flag " + flag);

        private static IPAddress StripZone(string text)
        {
            int zone = text.IndexOf('%');
            return IPAddress.Parse(zone < 0 ? text : text[..zone]);
        }

        private static string AddFlags(string flags, params string[] added)
        {
            var parts = flags.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
            foreach (string flag in added)
            {
                if (!parts.Contains(flag, StringComparer.Ordinal))
                    parts.Add(flag);
            }
            return string.Join(',', parts);
        }
    }

    private static (MacOsTunnelPlatform Platform, MacOsFakeState State) CreatePlatform(bool ipv6 = true)
    {
        var state = new MacOsFakeState(ipv6);
        return (new MacOsTunnelPlatform(state.Runner), state);
    }

    [Fact]
    public async Task Capture_records_clean_utun_upstream_bypass_coverage_and_dns_without_mutating_os_state()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        state.AddRoute(UpstreamIface, Gateway4, Relay4 + "/32", "UP,HOST,DONE,STATIC");
        TunnelPlatformRequest request = TestPlatformRequests.Create(Iface);

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        Assert.Equal(MacOsTunnelPlatform.PlatformName, platform.Id);
        Assert.Equal(MacOsTunnelPlatform.PlatformName, snapshot.PlatformId);
        Assert.Equal(Iface, snapshot.InterfaceName);
        JsonElement original = snapshot.OriginalState;
        Assert.Equal(Iface, original.GetProperty("interfaceName").GetString());
        Assert.Equal(Gateway4, original.GetProperty("upstreamIpv4").GetProperty("gateway").GetString());
        Assert.Equal(UpstreamIface, original.GetProperty("upstreamIpv4").GetProperty("interface").GetString());
        JsonValueKind upstreamIpv6Kind = original.TryGetProperty("upstreamIpv6", out JsonElement upstreamIpv6)
            ? upstreamIpv6.ValueKind
            : JsonValueKind.Undefined;
        Assert.True(upstreamIpv6Kind is JsonValueKind.Null or JsonValueKind.Undefined);
        JsonElement bypass = original.GetProperty("bypassRoutes");
        Assert.Equal(2, bypass.GetArrayLength());
        Assert.Equal(Dns4, bypass[0].GetProperty("address").GetString());
        Assert.True(bypass[0].GetProperty("needsPinnedRoute").GetBoolean());
        Assert.Equal(Relay4, bypass[1].GetProperty("address").GetString());
        Assert.False(bypass[1].GetProperty("needsPinnedRoute").GetBoolean());
        JsonElement dns = original.GetProperty("dns");
        Assert.Equal(new[] { "Wi-Fi", "Ethernet" },
            dns.GetProperty("services").EnumerateArray().Select(static e => e.GetProperty("service").GetString()!).ToArray());
        JsonElement wifi = dns.GetProperty("services")[0];
        Assert.True(wifi.GetProperty("hadExplicitServers").GetBoolean());
        Assert.Equal(new[] { "192.168.1.1" },
            wifi.GetProperty("servers").EnumerateArray().Select(static e => e.GetString()!).ToArray());
        JsonElement ethernet = dns.GetProperty("services")[1];
        Assert.False(ethernet.GetProperty("hadExplicitServers").GetBoolean());
        Assert.Equal(0, ethernet.GetProperty("servers").GetArrayLength());
        Assert.Equal(new[] { Dns4 },
            dns.GetProperty("appliedServers").EnumerateArray().Select(static e => e.GetString()!).ToArray());

        Assert.Empty(state.Mutations);
        Assert.Null(state.Mtu);
        Assert.False(state.HasV4);
        Assert.False(state.HasV6);
        Assert.Contains("/sbin/route -n get -inet default", state.Commands());
        Assert.Contains("/sbin/route -n get -inet " + Dns4, state.Commands());
        Assert.Contains("/usr/sbin/networksetup -getdnsservers Wi-Fi", state.Commands());
    }

    [Fact]
    public async Task Apply_and_restore_ipv4_configure_interface_pin_bypasses_install_half_routes_and_restore_dns_before_routes()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        TunnelPlatformRequest request = TestPlatformRequests.Create(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        await platform.ApplyAsync(snapshot, request);

        Assert.Equal(1400, state.Mtu);
        Assert.True(state.HasV4);
        Assert.False(state.HasV6);
        Assert.True(state.HasRoute(UpstreamIface, Dns4 + "/32"));
        Assert.True(state.HasRoute(UpstreamIface, Relay4 + "/32"));
        Assert.True(state.HasRoute(Iface, "0.0.0.0/1"));
        Assert.True(state.HasRoute(Iface, "128.0.0.0/1"));
        Assert.Equal([Dns4], state.Enabled["Wi-Fi"]);
        Assert.Equal([Dns4], state.Enabled["Ethernet"]);
        string[] applied = state.Commands();
        Assert.Contains("/sbin/route -n add -inet -host " + Dns4 + " " + Gateway4, applied);
        Assert.Contains("/sbin/route -n add -inet -net 0.0.0.0/1 -interface " + Iface, applied);
        Assert.Contains("/sbin/ifconfig " + Iface + " inet 10.111.222.1 10.111.222.1 netmask 255.255.255.252 up", applied);

        int restoreBoundary = state.Runner.Calls.Count;
        await platform.RestoreAsync(snapshot, request);

        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Enabled["Ethernet"]);
        Assert.Equal(0, state.CountRoutes(Iface));
        Assert.False(state.HasRoute(UpstreamIface, Dns4 + "/32"));
        Assert.False(state.HasRoute(UpstreamIface, Relay4 + "/32"));
        Assert.True(state.HasRoute(UpstreamIface, "0.0.0.0/0"));
        Assert.True(state.HasV4);
        string[] restore = state.Commands().Skip(restoreBoundary).ToArray();
        int lastDnsWrite = Array.FindLastIndex(restore, static c => c.StartsWith("/usr/sbin/networksetup -setdnsservers", StringComparison.Ordinal));
        int firstRouteDelete = Array.FindIndex(restore, static c => c.StartsWith("/sbin/route -n delete", StringComparison.Ordinal));
        Assert.True(lastDnsWrite >= 0 && firstRouteDelete > lastDnsWrite, "DNS must be restored before routes are deleted.");
        Assert.Contains("/sbin/route -n delete -inet -net 128.0.0.0/1 -interface " + Iface, restore);
        Assert.Contains("/sbin/route -n delete -inet -host " + Relay4 + " " + Gateway4, restore);
    }

    [Fact]
    public async Task Apply_and_restore_ipv6_assign_address_install_half_and_scoped_routes_and_pin_link_local_gateway_bypasses()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        state.AddRoute(UpstreamIface, Gateway6 + "%" + UpstreamIface, Relay6 + "/128", "UP,HOST,DONE,STATIC");
        TunnelPlatformRequest request = TestPlatformRequests.CreateIpv6(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        JsonElement bypass = snapshot.OriginalState.GetProperty("bypassRoutes");
        Assert.Equal(4, bypass.GetArrayLength());
        Assert.Equal([true, true, true, false], bypass.EnumerateArray().Select(static b => b.GetProperty("needsPinnedRoute").GetBoolean()).ToArray());
        Assert.Equal(Gateway6 + "%" + UpstreamIface, snapshot.OriginalState.GetProperty("upstreamIpv6").GetProperty("gateway").GetString());

        await platform.ApplyAsync(snapshot, request);

        Assert.True(state.HasV6);
        foreach (string cidr in new[] { "::/1", "8000::/1", "2000::/4", "3000::/4", "fc00::/7" })
            Assert.True(state.HasRoute(Iface, cidr), "missing tunnel route " + cidr);
        Assert.True(state.HasRoute(UpstreamIface, Dns6 + "/128"));
        Assert.True(state.HasRoute(UpstreamIface, Relay6 + "/128"));
        Assert.Equal([Dns4, Dns6], state.Enabled["Wi-Fi"]);
        Assert.Contains("/sbin/route -n add -inet6 -host " + Dns6 + " " + Gateway6 + "%" + UpstreamIface, state.Commands());
        Assert.Contains("/sbin/ifconfig " + Iface + " inet6 fd00:111:222::1 prefixlen 126 alias up", state.Commands());
        int beforeRestore = state.Runner.Calls.Count;

        await platform.RestoreAsync(snapshot, request);

        Assert.Equal(0, state.CountRoutes(Iface));
        Assert.False(state.HasRoute(UpstreamIface, Dns6 + "/128"));
        Assert.True(state.HasRoute(UpstreamIface, Relay6 + "/128"));
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Enabled["Ethernet"]);
        string[] restore = state.Commands().Skip(beforeRestore).ToArray();
        Assert.Contains("/sbin/route -n delete -inet6 -net fc00::/7 -interface " + Iface, restore);
        Assert.Contains("/sbin/route -n delete -inet6 -host " + Dns6 + " " + Gateway6 + "%" + UpstreamIface, restore);
    }

    [Fact]
    public async Task Restore_handles_partial_apply_restores_temporarily_disabled_service_and_preserves_third_party_dns()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        TunnelPlatformRequest request = TestPlatformRequests.Create(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        await platform.ApplyAsync(snapshot, request);

        state.RemoveRouteDirect(Iface, "128.0.0.0/1");
        state.RemoveRouteDirect(UpstreamIface, Dns4 + "/32");
        state.Enabled["Wi-Fi"] = ["9.9.9.9"];
        state.Disabled["Ethernet"] = state.Enabled["Ethernet"];
        state.Enabled.Remove("Ethernet");

        await platform.RestoreAsync(snapshot, request);

        Assert.Equal(["9.9.9.9"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Disabled["Ethernet"]);
        Assert.Equal(0, state.CountRoutes(Iface));
        Assert.False(state.HasRoute(UpstreamIface, Relay4 + "/32"));
        Assert.Contains("/usr/sbin/networksetup -setdnsservers Ethernet empty", state.Commands());

        int secondRestore = state.Runner.Calls.Count;
        int mutationCount = state.Mutations.Count;
        await platform.RestoreAsync(snapshot, request);
        string[] repeat = state.Commands().Skip(secondRestore).ToArray();
        Assert.Equal(mutationCount, state.Mutations.Count);
        Assert.DoesNotContain(repeat, static c => c.Contains(" -setdnsservers ", StringComparison.Ordinal));
        Assert.Equal(["9.9.9.9"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Disabled["Ethernet"]);
    }

    [Fact]
    public async Task Apply_fails_closed_when_enabled_services_change_after_capture()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        TunnelPlatformRequest request = TestPlatformRequests.Create(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        state.Enabled["USB LAN"] = [];

        TunnelPlatformException ex = await Assert.ThrowsAsync<TunnelPlatformException>(() => platform.ApplyAsync(snapshot, request).AsTask());

        Assert.Contains("enabled network services changed", ex.Message);
        Assert.Null(state.Mtu);
        Assert.False(state.HasV4);
        Assert.Equal(0, state.CountRoutes(Iface));
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Enabled["Ethernet"]);
        Assert.Empty(state.Enabled["USB LAN"]);
    }

    [Fact]
    public async Task Existing_half_route_makes_apply_fail_and_restore_removes_only_tunnel_owned_state()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        state.AddRoute(UpstreamIface, Gateway4, "0.0.0.0/1", "UP,GATEWAY,DONE,STATIC");
        TunnelPlatformRequest request = TestPlatformRequests.Create(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);

        TunnelPlatformException ex = await Assert.ThrowsAsync<TunnelPlatformException>(() => platform.ApplyAsync(snapshot, request).AsTask());
        Assert.Contains("could not add route 0.0.0.0/1", ex.Message);
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Enabled["Ethernet"]);

        await platform.RestoreAsync(snapshot, request);

        Assert.True(state.HasRoute(UpstreamIface, "0.0.0.0/1"));
        Assert.False(state.HasRoute(Iface, "0.0.0.0/1"));
        Assert.Equal(0, state.CountRoutes(Iface));
        Assert.False(state.HasRoute(UpstreamIface, Dns4 + "/32"));
        Assert.False(state.HasRoute(UpstreamIface, Relay4 + "/32"));
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
    }

    [Fact]
    public async Task Restore_route_delete_errors_fail_closed_instead_of_being_treated_as_missing()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        TunnelPlatformRequest request = TestPlatformRequests.Create(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        await platform.ApplyAsync(snapshot, request);
        state.DenyTunnelDelete = true;

        TunnelPlatformException ex = await Assert.ThrowsAsync<TunnelPlatformException>(() => platform.RestoreAsync(snapshot, request).AsTask());

        Assert.Contains("could not remove route", ex.Message);
        Assert.Contains("Operation not permitted", ex.Message);
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
        Assert.True(state.HasRoute(Iface, "fc00::/7") || state.HasRoute(Iface, "0.0.0.0/1"));
    }

    [Fact]
    public async Task Restore_after_interface_disappears_skips_tunnel_routes_and_releases_upstream_state()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        TunnelPlatformRequest request = TestPlatformRequests.CreateIpv6(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        await platform.ApplyAsync(snapshot, request);
        state.InterfacePresent = false;
        foreach (string cidr in new[] { "0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1", "2000::/4", "3000::/4", "fc00::/7" })
            state.RemoveRouteDirect(Iface, cidr);
        state.Mutations.Clear();

        await platform.RestoreAsync(snapshot, request);

        Assert.DoesNotContain(state.Mutations, static c => c.StartsWith("route -n delete -inet -net", StringComparison.Ordinal)
            || c.StartsWith("route -n delete -inet6 -net", StringComparison.Ordinal));
        Assert.False(state.HasRoute(UpstreamIface, Dns4 + "/32"));
        Assert.False(state.HasRoute(UpstreamIface, Relay4 + "/32"));
        Assert.False(state.HasRoute(UpstreamIface, Dns6 + "/128"));
        Assert.False(state.HasRoute(UpstreamIface, Relay6 + "/128"));
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Enabled["Ethernet"]);

        state.Mutations.Clear();
        await platform.RestoreAsync(snapshot, request);
        Assert.Empty(state.Mutations);
    }

    [Fact]
    public async Task Restore_leaves_routes_of_a_reused_interface_name_alone()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        TunnelPlatformRequest request = TestPlatformRequests.Create(Iface);
        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        await platform.ApplyAsync(snapshot, request);
        foreach (string cidr in new[] { "0.0.0.0/1", "128.0.0.0/1" })
            state.RemoveRouteDirect(Iface, cidr);
        state.InterfaceOverride = "utun4: flags=8051 mtu 1500\n\tinet 10.99.99.1 --> 10.99.99.1 netmask 0xfffffffc\n";
        state.AddRoute(Iface, TunnelRouteLink, "0.0.0.0/1", "UP,STATIC");
        state.Mutations.Clear();

        await platform.RestoreAsync(snapshot, request);

        Assert.True(state.HasRoute(Iface, "0.0.0.0/1"));
        Assert.DoesNotContain(state.Mutations, static c => c.StartsWith("route -n delete -inet -net", StringComparison.Ordinal)
            || c.StartsWith("route -n delete -inet6 -net", StringComparison.Ordinal));
        Assert.False(state.HasRoute(UpstreamIface, Dns4 + "/32"));
        Assert.False(state.HasRoute(UpstreamIface, Relay4 + "/32"));
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
    }

    [Fact]
    public async Task Capture_rejects_dirty_interface_and_missing_ipv6_default_without_starting_mutation_commands()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform();
        state.InterfaceOverride = "utun4: flags=8051 mtu 1500\n\tinet 10.0.0.2 netmask 0xffffff00\n";
        TunnelPlatformException dirty = await Assert.ThrowsAsync<TunnelPlatformException>(() => platform.CaptureAsync(TestPlatformRequests.Create(Iface)).AsTask());
        Assert.Contains("already has an IPv4 address", dirty.Message);
        Assert.Empty(state.Mutations);

        (MacOsTunnelPlatform noV6Platform, MacOsFakeState noV6State) = CreatePlatform(ipv6: false);
        TunnelPlatformException noV6 = await Assert.ThrowsAsync<TunnelPlatformException>(() =>
            noV6Platform.CaptureAsync(TestPlatformRequests.CreateIpv6(Iface)).AsTask());
        Assert.Contains("route -n get -inet6 default", noV6.Message);
        Assert.Empty(noV6State.Mutations);
    }

    [Fact]
    public async Task BlockIpv6_without_upstream_v6_installs_half_and_tunnel_routes_without_v6_identity_or_dns()
    {
        (MacOsTunnelPlatform platform, MacOsFakeState state) = CreatePlatform(ipv6: false);
        state.AddRoute(UpstreamIface, Gateway4, Relay4 + "/32", "UP,HOST,DONE,STATIC");
        TunnelPlatformRequest request = TestPlatformRequests.CreateIpv6(Iface) with
        {
            BlockIpv6 = true,
            DnsServers = [IPAddress.Parse(Dns4)],
            BypassAddresses = [IPAddress.Parse(Dns4), IPAddress.Parse(Relay4)],
        };

        TunnelPlatformSnapshot snapshot = await platform.CaptureAsync(request);
        Assert.False(snapshot.OriginalState.TryGetProperty("upstreamIpv6", out JsonElement upstream6) && upstream6.ValueKind != JsonValueKind.Null);
        Assert.Empty(state.Mutations);

        await platform.ApplyAsync(snapshot, request);

        Assert.False(state.HasV6);
        foreach (string cidr in new[] { "::/1", "8000::/1", "2000::/4", "3000::/4", "fc00::/7" })
            Assert.True(state.HasRoute(Iface, cidr), "missing tunnel route " + cidr);
        Assert.Equal([Dns4], state.Enabled["Wi-Fi"]);
        Assert.DoesNotContain(state.Commands(), static c => c.Contains(" inet6 ", StringComparison.Ordinal));
        Assert.DoesNotContain(state.Commands(), static c => c.Contains("-inet6 -host", StringComparison.Ordinal));
        Assert.True(state.HasRoute(UpstreamIface, Dns4 + "/32"));

        await platform.RestoreAsync(snapshot, request);

        Assert.Equal(0, state.CountRoutes(Iface));
        Assert.False(state.HasV6);
        Assert.False(state.HasRoute(UpstreamIface, Dns4 + "/32"));
        Assert.True(state.HasRoute(UpstreamIface, Relay4 + "/32"));
        Assert.Equal(["192.168.1.1"], state.Enabled["Wi-Fi"]);
        Assert.Empty(state.Enabled["Ethernet"]);
    }
}

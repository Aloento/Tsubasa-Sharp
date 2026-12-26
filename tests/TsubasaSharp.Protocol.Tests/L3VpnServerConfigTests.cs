using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Share;

namespace TsubasaSharp.Protocol.Tests;

public sealed class L3VpnServerConfigTests
{
    [Fact]
    public void ServerConfig_ExplicitVpnSettings_RoundTripStrictly()
    {
        using var directory = new TempDirectory();
        ShareProfile profile = CreateProfile();
        var vpn = new ServerVpnConfigFile(
            ClientNetworks: ["10.44.0.0/24", "fd44::/64"],
            AllowedNetworks: ["192.0.2.0/24", "2001:db8::/32"],
            LocalAddresses: ["10.44.0.254", "fd44::254"],
            Forwarder: ServerVpnConfigFile.UserspaceForwarder,
            Mtu: 1280,
            MaxPacketBytes: 8500,
            MaxSessions: 8,
            EnableIcmpEcho: false,
            EnableIpv6: false,
            DnsUpstream: ["192.0.2.53"]);
        string path = Path.Combine(directory.Path, "server-l3.json");
        ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Udp, vpn).Save(path, overwrite: false);

        ServerConfigFile loaded = ServerConfigFile.Load(path);
        Assert.Equal(CarrierSelectionMode.Udp, loaded.Transport);
        ServerVpnConfigFile stored = Assert.IsType<ServerVpnConfigFile>(loaded.Vpn);
        Assert.Equal(vpn.ClientNetworks, stored.ClientNetworks);
        Assert.Equal(vpn.AllowedNetworks, stored.AllowedNetworks);
        Assert.Equal(vpn.LocalAddresses, stored.LocalAddresses);
        Assert.Equal(ServerVpnConfigFile.UserspaceForwarder, stored.Forwarder);
        Assert.Equal(1280, stored.Mtu);
        Assert.Equal(8500, stored.MaxPacketBytes);
        Assert.Equal(8, stored.MaxSessions);
        Assert.False(stored.EnableIcmpEcho);
        Assert.False(stored.EnableIpv6);
        Assert.Equal(new[] { "192.0.2.53" }, stored.DnsUpstream);

        L3VpnGatewayOptions gateway = stored.ToGatewayOptions();
        Assert.Equal(2, gateway.ClientNetworks.Count);
        Assert.Equal(2, gateway.AllowedNetworks.Count);
        Assert.Equal(2, gateway.LocalAddresses.Count);
        Assert.Equal(IPAddress.Parse("10.44.0.254"), gateway.LocalAddresses[0]);
        Assert.Equal(IPAddress.Parse("fd44::254"), gateway.LocalAddresses[1]);
        Assert.Equal(1280, gateway.Mtu);
        Assert.Equal(8500, gateway.MaxPacketBytes);
        Assert.Equal(8, gateway.MaxSessions);
        Assert.False(gateway.EnableIcmpEcho);
        Assert.False(gateway.EnableIpv6);
        gateway.Validate();

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            JsonElement vpnElement = document.RootElement.GetProperty("vpn");
            Assert.Equal("userspace", vpnElement.GetProperty("forwarder").GetString());
            Assert.Equal("10.44.0.0/24", vpnElement.GetProperty("clientNetworks")[0].GetString());
            Assert.Equal("192.0.2.0/24", vpnElement.GetProperty("allowedNetworks")[0].GetString());
            Assert.Equal("10.44.0.254", vpnElement.GetProperty("localAddresses")[0].GetString());
            Assert.Equal(1280, vpnElement.GetProperty("mtu").GetInt32());
            Assert.Equal(8500, vpnElement.GetProperty("maxPacketBytes").GetInt32());
            Assert.Equal(8, vpnElement.GetProperty("maxSessions").GetInt32());
            Assert.False(vpnElement.GetProperty("enableIcmpEcho").GetBoolean());
            Assert.False(vpnElement.GetProperty("enableIpv6").GetBoolean());
            Assert.Equal("192.0.2.53", vpnElement.GetProperty("dnsUpstream")[0].GetString());
        }
    }

    [Fact]
    public void ServerConfig_CreateWithoutVpn_WritesReadyToUseDefaultLayer3Gateway()
    {
        using var directory = new TempDirectory();
        ShareProfile profile = CreateProfile();
        string path = Path.Combine(directory.Path, "server-default.json");
        ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Auto).Save(path, overwrite: false);

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            JsonElement vpn = document.RootElement.GetProperty("vpn");
            Assert.Equal("userspace", vpn.GetProperty("forwarder").GetString());
            Assert.Equal(new[] { "10.111.222.0/24", "fd74:7375:6261::/64" }, vpn.GetProperty("clientNetworks").EnumerateArray().Select(e => e.GetString()).ToArray());
            Assert.Equal(new[] { "0.0.0.0/0", "::/0" }, vpn.GetProperty("allowedNetworks").EnumerateArray().Select(e => e.GetString()).ToArray());
            Assert.Equal(new[] { "10.111.222.2", "fd74:7375:6261::2" }, vpn.GetProperty("localAddresses").EnumerateArray().Select(e => e.GetString()).ToArray());
            Assert.Equal(L3VpnProtocol.DefaultMtu, vpn.GetProperty("mtu").GetInt32());
            Assert.Equal(L3VpnProtocol.MaxPacketBytes, vpn.GetProperty("maxPacketBytes").GetInt32());
            Assert.Equal(64, vpn.GetProperty("maxSessions").GetInt32());
            Assert.True(vpn.GetProperty("enableIcmpEcho").GetBoolean());
            Assert.True(vpn.GetProperty("enableIpv6").GetBoolean());
            Assert.Equal(new[] { "1.1.1.1", "9.9.9.9" }, vpn.GetProperty("dnsUpstream").EnumerateArray().Select(e => e.GetString()).ToArray());
        }

        ServerConfigFile loaded = ServerConfigFile.Load(path);
        ServerVpnConfigFile stored = Assert.IsType<ServerVpnConfigFile>(loaded.Vpn);
        Assert.Equal(ServerVpnConfigFile.DefaultClientNetworks, stored.ClientNetworks);
        Assert.Equal(ServerVpnConfigFile.DefaultAllowedNetworks, stored.AllowedNetworks);
        Assert.Equal(ServerVpnConfigFile.DefaultLocalAddresses, stored.LocalAddresses);
        Assert.Equal(ServerVpnConfigFile.DefaultDnsUpstream, stored.DnsUpstream);
        Assert.True(stored.EnableIpv6);
        L3VpnGatewayOptions gateway = stored.ToGatewayOptions();
        Assert.True(gateway.EnableIpv6);
        Assert.Contains(gateway.ClientNetworks, c => c.ToString() == "10.111.222.0/24");
        Assert.Contains(gateway.ClientNetworks, c => c.ToString() == "fd74:7375:6261::/64");
        Assert.Contains(gateway.AllowedNetworks, c => c.ToString() == "0.0.0.0/0");
        Assert.Contains(gateway.AllowedNetworks, c => c.ToString() == "::/0");
        gateway.Validate();
    }

    [Fact]
    public void ServerConfig_LegacyConfigWithoutVpn_IsUpgradedToDefaultGatewayOnLoad()
    {
        using var directory = new TempDirectory();
        ShareProfile profile = CreateProfile();
        string path = Path.Combine(directory.Path, "server-legacy.json");
        ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Auto).Save(path, overwrite: false);
        JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(json.Remove("vpn"));
        File.WriteAllText(path, json.ToJsonString());

        ServerConfigFile loaded = ServerConfigFile.Load(path);
        ServerVpnConfigFile upgraded = Assert.IsType<ServerVpnConfigFile>(loaded.Vpn);
        Assert.Equal(ServerVpnConfigFile.DefaultClientNetworks, upgraded.ClientNetworks);
        Assert.Equal(ServerVpnConfigFile.DefaultAllowedNetworks, upgraded.AllowedNetworks);
        Assert.Equal(ServerVpnConfigFile.DefaultLocalAddresses, upgraded.LocalAddresses);
        Assert.True(upgraded.EnableIpv6);
        Assert.Equal(ServerVpnConfigFile.DefaultDnsUpstream, upgraded.DnsUpstream);
        upgraded.Validate();
    }

    [Fact]
    public void ServerConfig_VpnBlockWithoutOptionalIpv6OrDnsFields_DefaultsToIpv6EnabledAndDefaultDns()
    {
        using var directory = new TempDirectory();
        ShareProfile profile = CreateProfile();
        string path = Path.Combine(directory.Path, "server-legacy-vpn.json");
        var vpn = new ServerVpnConfigFile(
            ClientNetworks: ["10.44.0.0/24"],
            AllowedNetworks: ["192.0.2.0/24"],
            LocalAddresses: ["10.44.0.254"]);
        ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Auto, vpn).Save(path, overwrite: false);
        JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(json["vpn"]!.AsObject().Remove("enableIpv6"));
        json["vpn"]!.AsObject().Remove("dnsUpstream");
        File.WriteAllText(path, json.ToJsonString());

        ServerVpnConfigFile stored = Assert.IsType<ServerVpnConfigFile>(ServerConfigFile.Load(path).Vpn);
        Assert.True(stored.EnableIpv6);
        Assert.Null(stored.DnsUpstream);
        Assert.True(stored.EnableIcmpEcho);
        stored.Validate();
    }

    [Fact]
    public void ServerConfig_InvalidVpnObjects_AreRejectedAsInvalidConfig()
    {
        (Action<JsonObject> Mutate, string Expected)[] cases =
        [
            (json => json["vpn"]!.AsObject()["unexpected"] = true, "vpn"),
            (json => json["vpn"]!.AsObject().Remove("allowedNetworks"), "allowedNetworks"),
            (json => json["vpn"]!.AsObject()["allowedNetworks"] = new JsonArray(), "invalid"),
            (json => json["vpn"]!.AsObject()["forwarder"] = "kernel", "userspace"),
            (json => json["vpn"]!.AsObject()["mtu"] = 100, "invalid"),
            (json => json["vpn"]!.AsObject()["clientNetworks"] = new JsonArray("not-a-cidr"), "invalid"),
            (json => json["vpn"]!.AsObject()["localAddresses"] = new JsonArray("224.0.0.1"), "invalid"),
            (json => json["vpn"]!.AsObject()["maxSessions"] = 0, "invalid"),
            (json => json["vpn"]!.AsObject()["enableIcmpEcho"] = "yes", "enableIcmpEcho"),
            (json => json["vpn"]!.AsObject()["enableIpv6"] = "yes", "enableIpv6"),
            (json => json["vpn"]!.AsObject()["dnsUpstream"] = new JsonArray("not-an-ip"), "invalid"),
            (json => json["vpn"]!.AsObject()["dnsUpstream"] = new JsonArray(), "invalid"),
        ];

        foreach ((Action<JsonObject> mutate, string expected) in cases)
        {
            using var directory = new TempDirectory();
            ShareProfile profile = CreateProfile();
            var vpn = new ServerVpnConfigFile(
                ClientNetworks: ["10.44.0.0/24"],
                AllowedNetworks: ["192.0.2.0/24"],
                LocalAddresses: ["10.44.0.254"]);
            string path = Path.Combine(directory.Path, "server.json");
            ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Auto, vpn).Save(path, overwrite: false);
            JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            mutate(json);
            File.WriteAllText(path, json.ToJsonString());

            CliOperationException ex = Assert.Throws<CliOperationException>(() => ServerConfigFile.Load(path));
            Assert.Equal("E_SERVER_CONFIG_INVALID", ex.Code);
            Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static ShareProfile CreateProfile() => new()
    {
        Name = "l3-config-server",
        ServerHost = "127.0.0.1",
        ServerPort = 43000,
        FecGeneration = 16,
        FecRepairs = 0,
        Harq = false,
        Reorder = false,
        ObfsPrefix = ObfsPrefix.Off,
        Password = SharePassword.Generate(32),
    };

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = Directory.CreateTempSubdirectory("tsubasa-l3-config-").FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

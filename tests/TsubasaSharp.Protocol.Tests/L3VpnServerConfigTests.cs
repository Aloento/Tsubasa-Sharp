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
    public void ServerConfig_VpnRoundTrips_AndLegacyConfigStaysWithoutVpn()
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
            EnableIcmpEcho: false);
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
        }

        string legacyPath = Path.Combine(directory.Path, "server-legacy.json");
        ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Auto).Save(legacyPath, overwrite: false);
        using (JsonDocument legacyDocument = JsonDocument.Parse(File.ReadAllBytes(legacyPath)))
        {
            Assert.False(legacyDocument.RootElement.TryGetProperty("vpn", out _));
        }
        Assert.Null(ServerConfigFile.Load(legacyPath).Vpn);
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

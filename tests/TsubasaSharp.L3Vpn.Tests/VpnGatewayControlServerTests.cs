using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class VpnGatewayControlServerTests
{
    private const string Quote = "\"";
    private static ValueTask<VpnReloadResult> NoReload(CancellationToken _) =>
        ValueTask.FromResult(new VpnReloadResult([], [], [], 0, []));

    private static HttpClient NewClient(VpnGatewayControlServer server) =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = server.BaseAddress,
            Timeout = TimeSpan.FromSeconds(20),
        };

    private static string[] PropertyNames(JsonElement element) =>
        [.. element.EnumerateObject().Select(p => p.Name)];

    private static string[] Strings(JsonElement array) =>
        [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static byte[] DeriveForControl(string password) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("ctl:" + password));

    private static void AssertNoKeys(string text)
    {
        for (int i = 1; i <= 3; i++)
        {
            Assert.DoesNotContain(Convert.ToHexString(VpnTestKit.Key(i)), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String(VpnTestKit.Key(i)), text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("192.0.2.1")]
    [InlineData("10.1.2.3")]
    [InlineData("fe80::1")]
    [InlineData("2001:db8::1")]
    public async Task Constructor_RejectsNonLoopbackBindAddresses(string text)
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        ArgumentException exception = Assert.Throws<ArgumentException>(() => new VpnGatewayControlServer(core, NoReload, IPAddress.Parse(text)));
        Assert.Contains("loopback", exception.Message);
    }

    [Fact]
    public async Task Constructor_ValidatesDependenciesAndPort()
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        Assert.Throws<ArgumentNullException>(() => new VpnGatewayControlServer(null!, NoReload));
        Assert.Throws<ArgumentNullException>(() => new VpnGatewayControlServer(core, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VpnGatewayControlServer(core, NoReload, port: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VpnGatewayControlServer(core, NoReload, port: 65536));
    }

    [Fact]
    public async Task Endpoints_ReportUsersStatusAndFlows_WithoutKeyMaterial()
    {
        var time = new ManualTimeProvider();
        await using VpnGatewayCore core = VpnTestKit.CreateCore(
            new VpnGatewayPolicy { EnableClientToClient = true },
            [VpnTestKit.Peer("alice", 1, "10.9.0.2/32"), VpnTestKit.Peer("bob", 2, "10.9.0.3/32"), VpnTestKit.StreamsOnly("browser", 3)],
            time: time);
        await using var server = new VpnGatewayControlServer(core, NoReload);
        using HttpClient client = NewClient(server);
        Assert.True(server.BaseAddress.IsLoopback);
        Assert.Equal("http", server.BaseAddress.Scheme);
        Assert.Equal(server.EndPoint.Port, server.BaseAddress.Port);
        Assert.Equal(AddressFamily.InterNetwork, server.EndPoint.AddressFamily);
        Assert.Equal(IPAddress.Loopback, server.EndPoint.Address);

        VpnGatewaySession alice = core.AdmitSession(VpnTestKit.Credential(core, 1), new RecordingSink());
        VpnGatewaySession bob = core.AdmitSession(VpnTestKit.Credential(core, 2), new RecordingSink());
        VpnGatewaySession browser = core.AdmitSession(VpnTestKit.Credential(core, 3), new RecordingSink());
        byte[] alicePacket = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5000, VpnTestKit.GatewayDest, 53, "from alice"u8);
        byte[] bobPacket = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 5001, VpnTestKit.AliceV4, 53, "from bob"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(alice, alicePacket));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bob, bobPacket));
        Assert.Equal(VpnPacketResult.DroppedStreamsOnlyClient, await core.HandleClientPacketAsync(browser, alicePacket));
        Assert.Equal(VpnPacketResult.DroppedSourceNotAllowed, await core.HandleClientPacketAsync(alice, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 5002, VpnTestKit.AliceV4, 53, "spoof"u8)));
        Assert.Equal(VpnPacketResult.DroppedMalformed, await core.HandleClientPacketAsync(alice, new byte[] { 1, 2, 3 }));
        Assert.Equal(VpnPacketResult.DroppedOversized, await core.HandleClientPacketAsync(bob, new byte[65536]));

        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(3, status.ActiveSessions);
        Assert.Equal(2UL, status.PacketsFromClients);
        Assert.Equal((ulong)(alicePacket.Length + bobPacket.Length), status.BytesFromClients);
        Assert.Equal(1UL, status.PacketsToClients);
        Assert.Equal((ulong)bobPacket.Length, status.BytesToClients);
        Assert.Equal(1UL, status.DroppedGatewayDisabled);
        Assert.Equal(1UL, status.DroppedStreamsOnly);
        Assert.Equal(1UL, status.DroppedSourceNotAllowed);
        Assert.Equal(1UL, status.DroppedMalformed);
        Assert.Equal(1UL, status.DroppedOversized);

        using HttpResponseMessage statusResponse = await client.GetAsync("/v1/status");
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        Assert.Equal("application/json; charset=utf-8", statusResponse.Content.Headers.ContentType?.ToString());
        Assert.True(statusResponse.Headers.CacheControl?.NoStore);
        string statusText = await statusResponse.Content.ReadAsStringAsync();
        AssertNoKeys(statusText);
        using JsonDocument statusDoc = JsonDocument.Parse(statusText);
        JsonElement s = statusDoc.RootElement;
        string[] expectedStatusFields =
        [
            "active_sessions", "clients", "keys", "has_shared_key",
            "enable_gateway", "enable_client_to_client", "enable_streams", "enable_ipv6",
            "packets_from_clients", "bytes_from_clients", "packets_to_clients", "bytes_to_clients",
            "dropped_malformed", "dropped_oversized", "dropped_streams_only", "dropped_source_not_allowed",
            "dropped_client_to_client_disabled", "dropped_gateway_disabled", "dropped_gateway_not_allowed",
            "dropped_ipv6_disabled", "dropped_session_closed", "dropped_unknown_destination",
            "send_failures", "sessions_opened", "sessions_closed", "sessions_rejected_limit", "peer_reloads",
        ];
        Assert.Equal(expectedStatusFields.Order(StringComparer.Ordinal).ToArray(), PropertyNames(s).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(status.ActiveSessions, s.GetProperty("active_sessions").GetInt32());
        Assert.Equal(status.Clients, s.GetProperty("clients").GetInt32());
        Assert.Equal(status.Keys, s.GetProperty("keys").GetInt32());
        Assert.False(s.GetProperty("has_shared_key").GetBoolean());
        Assert.False(s.GetProperty("enable_gateway").GetBoolean());
        Assert.True(s.GetProperty("enable_client_to_client").GetBoolean());
        Assert.True(s.GetProperty("enable_streams").GetBoolean());
        Assert.True(s.GetProperty("enable_ipv6").GetBoolean());
        Assert.Equal(status.PacketsFromClients, s.GetProperty("packets_from_clients").GetUInt64());
        Assert.Equal(status.BytesFromClients, s.GetProperty("bytes_from_clients").GetUInt64());
        Assert.Equal(status.PacketsToClients, s.GetProperty("packets_to_clients").GetUInt64());
        Assert.Equal(status.BytesToClients, s.GetProperty("bytes_to_clients").GetUInt64());
        Assert.Equal(status.DroppedMalformed, s.GetProperty("dropped_malformed").GetUInt64());
        Assert.Equal(status.DroppedOversized, s.GetProperty("dropped_oversized").GetUInt64());
        Assert.Equal(status.DroppedStreamsOnly, s.GetProperty("dropped_streams_only").GetUInt64());
        Assert.Equal(status.DroppedSourceNotAllowed, s.GetProperty("dropped_source_not_allowed").GetUInt64());
        Assert.Equal(status.DroppedClientToClientDisabled, s.GetProperty("dropped_client_to_client_disabled").GetUInt64());
        Assert.Equal(status.DroppedGatewayDisabled, s.GetProperty("dropped_gateway_disabled").GetUInt64());
        Assert.Equal(status.DroppedGatewayNotAllowed, s.GetProperty("dropped_gateway_not_allowed").GetUInt64());
        Assert.Equal(status.DroppedIpv6Disabled, s.GetProperty("dropped_ipv6_disabled").GetUInt64());
        Assert.Equal(status.DroppedSessionClosed, s.GetProperty("dropped_session_closed").GetUInt64());
        Assert.Equal(status.DroppedUnknownDestination, s.GetProperty("dropped_unknown_destination").GetUInt64());
        Assert.Equal(status.SendFailures, s.GetProperty("send_failures").GetUInt64());
        Assert.Equal(status.SessionsOpened, s.GetProperty("sessions_opened").GetUInt64());
        Assert.Equal(status.SessionsClosed, s.GetProperty("sessions_closed").GetUInt64());
        Assert.Equal(status.SessionsRejectedLimit, s.GetProperty("sessions_rejected_limit").GetUInt64());
        Assert.Equal(status.PeerReloads, s.GetProperty("peer_reloads").GetUInt64());
        Assert.Equal(2UL, s.GetProperty("packets_from_clients").GetUInt64());
        Assert.Equal(1UL, s.GetProperty("packets_to_clients").GetUInt64());
        Assert.Equal(3UL, s.GetProperty("sessions_opened").GetUInt64());

        using HttpResponseMessage usersResponse = await client.GetAsync("/v1/users");
        Assert.Equal(HttpStatusCode.OK, usersResponse.StatusCode);
        string usersText = await usersResponse.Content.ReadAsStringAsync();
        AssertNoKeys(usersText);
        using JsonDocument usersDoc = JsonDocument.Parse(usersText);
        JsonElement users = usersDoc.RootElement;
        Assert.Equal(JsonValueKind.Array, users.ValueKind);
        VpnUserStat[] expectedUsers = [.. core.GetUsers()];
        Assert.Equal(3, users.GetArrayLength());
        Assert.Equal(expectedUsers.Select(u => u.Name).ToArray(), users.EnumerateArray().Select(u => u.GetProperty("name").GetString()).ToArray());
        Assert.Equal(new[] { "alice", "bob", "browser" }, users.EnumerateArray().Select(u => u.GetProperty("name").GetString()).ToArray());
        int index = 0;
        foreach (JsonElement user in users.EnumerateArray())
        {
            VpnUserStat expected = expectedUsers[index++];
            Assert.Equal(new[] { "name", "sessions", "flows", "bytes_from_client", "bytes_to_client", "since" }, PropertyNames(user));
            Assert.Equal(expected.Name, user.GetProperty("name").GetString());
            Assert.Equal(expected.Sessions, user.GetProperty("sessions").GetInt32());
            Assert.Equal(expected.Flows, user.GetProperty("flows").GetInt32());
            Assert.Equal(0, user.GetProperty("flows").GetInt32());
            Assert.Equal(expected.BytesFromClient, user.GetProperty("bytes_from_client").GetUInt64());
            Assert.Equal(expected.BytesToClient, user.GetProperty("bytes_to_client").GetUInt64());
            Assert.Equal("2026-03-01T12:00:00Z", user.GetProperty("since").GetString());
            Assert.Equal(expected.Since, new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        }
        JsonElement aliceRow = users.EnumerateArray().Single(u => u.GetProperty("name").GetString() == "alice");
        Assert.Equal(1, aliceRow.GetProperty("sessions").GetInt32());
        Assert.Equal((ulong)alicePacket.Length, aliceRow.GetProperty("bytes_from_client").GetUInt64());
        Assert.Equal((ulong)bobPacket.Length, aliceRow.GetProperty("bytes_to_client").GetUInt64());
        JsonElement bobRow = users.EnumerateArray().Single(u => u.GetProperty("name").GetString() == "bob");
        Assert.Equal(1, bobRow.GetProperty("sessions").GetInt32());
        Assert.Equal((ulong)bobPacket.Length, bobRow.GetProperty("bytes_from_client").GetUInt64());
        Assert.Equal(0UL, bobRow.GetProperty("bytes_to_client").GetUInt64());
        JsonElement browserRow = users.EnumerateArray().Single(u => u.GetProperty("name").GetString() == "browser");
        Assert.Equal(1, browserRow.GetProperty("sessions").GetInt32());
        Assert.Equal(0UL, browserRow.GetProperty("bytes_from_client").GetUInt64());
        Assert.Equal(0UL, browserRow.GetProperty("bytes_to_client").GetUInt64());

        using HttpResponseMessage flowsResponse = await client.GetAsync("/v1/flows");
        Assert.Equal(HttpStatusCode.OK, flowsResponse.StatusCode);
        Assert.Equal("application/json", flowsResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("[]", await flowsResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UnknownRoutesAndWrongMethods_ReturnJsonErrors_WithAllowHeader()
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        await using var server = new VpnGatewayControlServer(core, NoReload);
        using HttpClient client = NewClient(server);

        using HttpResponseMessage missing = await client.GetAsync("/v1/nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.True(missing.Headers.CacheControl?.NoStore);
        Assert.Equal("application/json; charset=utf-8", missing.Content.Headers.ContentType?.ToString());
        using (JsonDocument doc = JsonDocument.Parse(await missing.Content.ReadAsStringAsync()))
            Assert.Equal("not found", doc.RootElement.GetProperty("error").GetString());

        using HttpResponseMessage postStatus = await client.PostAsync("/v1/status", new ByteArrayContent([]));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postStatus.StatusCode);
        Assert.Contains("GET", postStatus.Content.Headers.Allow);
        using (JsonDocument doc = JsonDocument.Parse(await postStatus.Content.ReadAsStringAsync()))
            Assert.Equal("method not allowed", doc.RootElement.GetProperty("error").GetString());

        using HttpResponseMessage getReload = await client.GetAsync("/v1/reload");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, getReload.StatusCode);
        Assert.Equal(new[] { "POST" }, getReload.Content.Headers.Allow.ToArray());

        using HttpResponseMessage putFlows = await client.PutAsync("/v1/flows", new ByteArrayContent([]));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, putFlows.StatusCode);
        Assert.Equal(new[] { "GET" }, putFlows.Content.Headers.Allow.ToArray());

        using HttpResponseMessage postUsers = await client.PostAsync("/v1/users", new ByteArrayContent([]));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, postUsers.StatusCode);
        Assert.Equal(new[] { "GET" }, postUsers.Content.Headers.Allow.ToArray());

        // Ordinary reads still work after the rejected requests.
        using HttpResponseMessage ok = await client.GetAsync("/v1/flows");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task ReloadEndpoint_AppliesPeersFile_DiffsAndFinalCounters()
    {
        using var folder = new TempPeersFolder();
        string path = folder.PathOf("peers.conf");
        await using VpnGatewayCore core = VpnTestKit.CreateCore(
            new VpnGatewayPolicy { EnableClientToClient = true },
            [VpnTestKit.Peer("bootstrap", 98, "10.99.0.1/32")]);
        var reloader = new VpnPeerFileReloader(path, core, DeriveForControl);
        await using var server = new VpnGatewayControlServer(core, reloader.ReloadAsync);
        using HttpClient client = NewClient(server);

        string first = $$"""
        [alice]
        password = {{Quote}}alice-pw{{Quote}}
        ips = ["10.9.0.2"]

        [bob]
        password = {{Quote}}bob-pw{{Quote}}
        ips = ["10.9.0.3"]
        """;
        folder.Write("peers.conf", first);
        using (HttpResponseMessage firstResponse = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
            string firstText = await firstResponse.Content.ReadAsStringAsync();
            AssertNoKeys(firstText);
            using JsonDocument doc = JsonDocument.Parse(firstText);
            JsonElement r = doc.RootElement;
            Assert.Equal(new[] { "added", "changed", "removed", "sessions_closed", "final" }, PropertyNames(r));
            Assert.Equal(new[] { "alice", "bob" }, Strings(r.GetProperty("added")));
            Assert.Empty(Strings(r.GetProperty("changed")));
            Assert.Equal(new[] { "bootstrap" }, Strings(r.GetProperty("removed")));
            Assert.Equal(0, r.GetProperty("sessions_closed").GetInt32());
            JsonElement final = r.GetProperty("final");
            Assert.Equal(1, final.GetArrayLength());
            Assert.Equal(new[] { "name", "bytes_from_client", "bytes_to_client" }, PropertyNames(final[0]));
            Assert.Equal("bootstrap", final[0].GetProperty("name").GetString());
            Assert.Equal(0UL, final[0].GetProperty("bytes_from_client").GetUInt64());
            Assert.Equal(0UL, final[0].GetProperty("bytes_to_client").GetUInt64());
        }

        Assert.True(core.Directory.TryAuthenticate(DeriveForControl("alice-pw"), out VpnPeer? alicePeer));
        Assert.True(core.Directory.TryAuthenticate(DeriveForControl("bob-pw"), out VpnPeer? bobPeer));
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alicePeer!, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bobPeer!, bobSink);
        byte[] alicePacket = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.GatewayDest, 53, "dns"u8);
        byte[] bobPacket = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 5353, VpnTestKit.AliceV4, 53, "to alice"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, alicePacket));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobPacket));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobPacket));

        using (JsonDocument users = JsonDocument.Parse(await client.GetStringAsync("/v1/users")))
        {
            JsonElement alice = users.RootElement.EnumerateArray().Single(u => u.GetProperty("name").GetString() == "alice");
            Assert.Equal(1, alice.GetProperty("sessions").GetInt32());
            Assert.Equal(0, alice.GetProperty("flows").GetInt32());
            Assert.Equal((ulong)alicePacket.Length, alice.GetProperty("bytes_from_client").GetUInt64());
            Assert.Equal((ulong)(2 * bobPacket.Length), alice.GetProperty("bytes_to_client").GetUInt64());
            JsonElement bob = users.RootElement.EnumerateArray().Single(u => u.GetProperty("name").GetString() == "bob");
            Assert.Equal(1, bob.GetProperty("sessions").GetInt32());
            Assert.Equal((ulong)(2 * bobPacket.Length), bob.GetProperty("bytes_from_client").GetUInt64());
            Assert.Equal(0UL, bob.GetProperty("bytes_to_client").GetUInt64());
        }

        // Rotating Alice's password and adding Carol: only Alice's session is closed.
        string second = $$"""
        [alice]
        password = {{Quote}}alice-pw2{{Quote}}
        ips = ["10.9.0.2"]

        [bob]
        password = {{Quote}}bob-pw{{Quote}}
        ips = ["10.9.0.3"]

        [carol]
        password = {{Quote}}carol-pw{{Quote}}
        ips = ["10.9.0.4"]
        """;
        folder.Write("peers.conf", second);
        using (HttpResponseMessage secondResponse = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync());
            JsonElement r = doc.RootElement;
            Assert.Equal(new[] { "carol" }, Strings(r.GetProperty("added")));
            Assert.Equal(new[] { "alice" }, Strings(r.GetProperty("changed")));
            Assert.Empty(Strings(r.GetProperty("removed")));
            Assert.Equal(1, r.GetProperty("sessions_closed").GetInt32());
            Assert.Empty(r.GetProperty("final").EnumerateArray().ToArray());
        }
        Assert.False(aliceSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerChanged }, aliceSink.Closes.ToArray());
        Assert.True(bobSession.IsOpen);
        Assert.Empty(bobSink.Closes);

        // Removing Bob reports his final counters.
        string third = $$"""
        [alice]
        password = {{Quote}}alice-pw2{{Quote}}
        ips = ["10.9.0.2"]

        [carol]
        password = {{Quote}}carol-pw{{Quote}}
        ips = ["10.9.0.4"]
        """;
        folder.Write("peers.conf", third);
        using (HttpResponseMessage thirdResponse = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.OK, thirdResponse.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await thirdResponse.Content.ReadAsStringAsync());
            JsonElement r = doc.RootElement;
            Assert.Empty(Strings(r.GetProperty("added")));
            Assert.Empty(Strings(r.GetProperty("changed")));
            Assert.Equal(new[] { "bob" }, Strings(r.GetProperty("removed")));
            Assert.Equal(1, r.GetProperty("sessions_closed").GetInt32());
            JsonElement bobFinal = Assert.Single(r.GetProperty("final").EnumerateArray().ToArray());
            Assert.Equal("bob", bobFinal.GetProperty("name").GetString());
            Assert.Equal((ulong)(2 * bobPacket.Length), bobFinal.GetProperty("bytes_from_client").GetUInt64());
            Assert.Equal(0UL, bobFinal.GetProperty("bytes_to_client").GetUInt64());
        }
        Assert.False(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerRemoved }, bobSink.Closes.ToArray());

        using JsonDocument usersAfter = JsonDocument.Parse(await client.GetStringAsync("/v1/users"));
        Assert.Equal(new[] { "alice", "carol" }, usersAfter.RootElement.EnumerateArray().Select(u => u.GetProperty("name").GetString()).ToArray());
        JsonElement aliceAfter = usersAfter.RootElement.EnumerateArray().Single(u => u.GetProperty("name").GetString() == "alice");
        Assert.Equal(0, aliceAfter.GetProperty("sessions").GetInt32());
        Assert.Equal((ulong)alicePacket.Length, aliceAfter.GetProperty("bytes_from_client").GetUInt64());
        Assert.Equal((ulong)(2 * bobPacket.Length), aliceAfter.GetProperty("bytes_to_client").GetUInt64());
        JsonElement carolAfter = usersAfter.RootElement.EnumerateArray().Single(u => u.GetProperty("name").GetString() == "carol");
        Assert.Equal(0, carolAfter.GetProperty("sessions").GetInt32());

        Assert.Equal(3, reloader.ReloadsSucceeded);
        Assert.Equal(0, reloader.ReloadsRejected);
        Assert.Equal(3UL, core.GetStatus().PeerReloads);
    }

    [Fact]
    public async Task ReloadEndpoint_OnInvalidFiles_ReturnsBadRequest_AndKeepsRunningPeers()
    {
        using var folder = new TempPeersFolder();
        string path = folder.PathOf("peers.conf");
        await using VpnGatewayCore core = VpnTestKit.CreateCore(
            new VpnGatewayPolicy { EnableClientToClient = true },
            [VpnTestKit.Peer("bootstrap", 98, "10.99.0.1/32")]);
        var reloader = new VpnPeerFileReloader(path, core, DeriveForControl);
        await using var server = new VpnGatewayControlServer(core, reloader.ReloadAsync);
        using HttpClient client = NewClient(server);
        string valid = $$"""
        [alice]
        password = {{Quote}}alice-pw{{Quote}}
        ips = ["10.9.0.2"]

        [bob]
        password = {{Quote}}bob-pw{{Quote}}
        ips = ["10.9.0.3"]
        """;
        folder.Write("peers.conf", valid);
        using (HttpResponseMessage initial = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.True(core.Directory.TryAuthenticate(DeriveForControl("alice-pw"), out VpnPeer? alicePeer));
        Assert.True(core.Directory.TryAuthenticate(DeriveForControl("bob-pw"), out VpnPeer? bobPeer));
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alicePeer!, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bobPeer!, bobSink);
        byte[] alicePacket = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.GatewayDest, 53, "dns"u8);
        byte[] bobPacket = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 5353, VpnTestKit.AliceV4, 53, "to alice"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, alicePacket));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobPacket));
        VpnPeerDirectory directoryBefore = core.Directory;
        VpnGatewayStatus statusBefore = core.GetStatus();

        string invalid = $$"""
        [alice]
        password = {{Quote}}CONTROL-SECRET-TOKEN{{Quote}}
        ips = ["10.9.0.3/24"]

        [bob]
        password = {{Quote}}bob-pw{{Quote}}
        ips = ["10.9.0.3"]
        """;
        folder.Write("peers.conf", invalid);
        using (HttpResponseMessage rejected = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            string rejectedText = await rejected.Content.ReadAsStringAsync();
            Assert.DoesNotContain("CONTROL-SECRET-TOKEN", rejectedText);
            Assert.DoesNotContain("bob-pw", rejectedText);
            using JsonDocument doc = JsonDocument.Parse(rejectedText);
            Assert.Equal(new[] { "error" }, PropertyNames(doc.RootElement));
            string error = doc.RootElement.GetProperty("error").GetString()!;
            Assert.Contains("did you mean 10.9.0.0/24?", error);
        }
        Assert.Same(directoryBefore, core.Directory);
        Assert.Equal(statusBefore, core.GetStatus());
        Assert.True(aliceSession.IsOpen);
        Assert.True(bobSession.IsOpen);
        Assert.Equal(1, reloader.ReloadsRejected);
        Assert.Equal(1, reloader.ReloadsSucceeded);

        // Two clients cannot share one pre-shared key.
        string duplicateKeys = $$"""
        [alice]
        password = {{Quote}}DUP-SECRET-TOKEN{{Quote}}
        ips = ["10.9.0.2"]

        [bob]
        password = {{Quote}}DUP-SECRET-TOKEN{{Quote}}
        ips = ["10.9.0.3"]
        """;
        folder.Write("peers.conf", duplicateKeys);
        using (HttpResponseMessage duplicateRejected = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, duplicateRejected.StatusCode);
            string duplicateText = await duplicateRejected.Content.ReadAsStringAsync();
            Assert.DoesNotContain("DUP-SECRET-TOKEN", duplicateText);
            using JsonDocument doc = JsonDocument.Parse(duplicateText);
            Assert.NotEmpty(doc.RootElement.GetProperty("error").GetString()!);
        }
        Assert.Same(directoryBefore, core.Directory);
        Assert.Equal(statusBefore, core.GetStatus());
        Assert.True(aliceSession.IsOpen);
        Assert.True(bobSession.IsOpen);
        Assert.Equal(2, reloader.ReloadsRejected);
        Assert.Equal(1, reloader.ReloadsSucceeded);

        // Fixing the file with a new inner prefix for Bob rolls over only Bob.
        folder.Write("peers.conf", valid.Replace("10.9.0.3", "10.9.1.3", StringComparison.Ordinal));
        using (HttpResponseMessage fixedResponse = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.OK, fixedResponse.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await fixedResponse.Content.ReadAsStringAsync());
            JsonElement r = doc.RootElement;
            Assert.Empty(Strings(r.GetProperty("added")));
            Assert.Equal(new[] { "bob" }, Strings(r.GetProperty("changed")));
            Assert.Empty(Strings(r.GetProperty("removed")));
            Assert.Equal(1, r.GetProperty("sessions_closed").GetInt32());
        }
        Assert.True(aliceSession.IsOpen);
        Assert.False(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerChanged }, bobSink.Closes.ToArray());
        Assert.Equal(2, reloader.ReloadsSucceeded);
        Assert.Equal(2, reloader.ReloadsRejected);
        Assert.Equal(2UL, core.GetStatus().PeerReloads);
    }

    [Fact]
    public async Task ReloadEndpoint_WrapsDelegateFailures_AsShortSanitizedJson()
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        Func<CancellationToken, ValueTask<VpnReloadResult>> failing = _ =>
            throw new InvalidOperationException("first line\nsecond line\t" + new string('x', 600));
        await using var server = new VpnGatewayControlServer(core, failing);
        using HttpClient client = NewClient(server);
        using (HttpResponseMessage response = await client.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            string error = doc.RootElement.GetProperty("error").GetString()!;
            Assert.Equal(512, error.Length);
            Assert.Equal("first line second line " + new string('x', 489), error);
            Assert.DoesNotContain('\n', error);
            Assert.DoesNotContain('\t', error);
        }

        await using var emptyServer = new VpnGatewayControlServer(core, _ => throw new Exception(string.Empty));
        using HttpClient emptyClient = NewClient(emptyServer);
        using (HttpResponseMessage emptyResponse = await emptyClient.PostAsync("/v1/reload", new ByteArrayContent([])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, emptyResponse.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await emptyResponse.Content.ReadAsStringAsync());
            Assert.Equal("reload failed", doc.RootElement.GetProperty("error").GetString());
        }

        // The control interface still answers after a failed reload.
        using HttpResponseMessage statusResponse = await client.GetAsync("/v1/status");
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
    }

    [Fact]
    public async Task ReloadEndpoint_SerializesConcurrentReloads()
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        int active = 0, maxActive = 0, completed = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<VpnReloadResult> Reload(CancellationToken cancellationToken)
        {
            int now = Interlocked.Increment(ref active);
            int seen;
            while ((seen = Volatile.Read(ref maxActive)) < now)
            {
                if (Interlocked.CompareExchange(ref maxActive, now, seen) == seen) break;
            }
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
            Interlocked.Increment(ref completed);
            return new VpnReloadResult(["alice"], [], [], 0, []);
        }

        await using var server = new VpnGatewayControlServer(core, Reload);
        using HttpClient client = NewClient(server);
        Task<HttpResponseMessage> first = client.PostAsync("/v1/reload", new ByteArrayContent([]));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task<HttpResponseMessage> second = client.PostAsync("/v1/reload", new ByteArrayContent([]));
        try
        {
            await Task.Delay(250);
            Assert.Equal(1, Volatile.Read(ref maxActive));
            Assert.Equal(0, Volatile.Read(ref completed));
        }
        finally
        {
            release.TrySetResult();
        }

        using HttpResponseMessage firstResponse = await first.WaitAsync(TimeSpan.FromSeconds(10));
        using HttpResponseMessage secondResponse = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(1, maxActive);
        Assert.Equal(2, completed);
        foreach (HttpResponseMessage response in new[] { firstResponse, secondResponse })
        {
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "alice" }, Strings(doc.RootElement.GetProperty("added")));
        }
    }

    private sealed record RawResponse(int Status, Dictionary<string, string> Headers, string Body);

    private static async Task<RawResponse> SendRawAsync(IPEndPoint endPoint, string request, bool halfClose = false)
    {
        using var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(endPoint);
        try
        {
            await socket.SendAsync(Encoding.Latin1.GetBytes(request), SocketFlags.None);
        }
        catch (SocketException)
        {
            // The server may already have answered an oversized request and closed the connection.
        }
        if (halfClose) socket.Shutdown(SocketShutdown.Send);

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            int n;
            try
            {
                n = await socket.ReceiveAsync(chunk, SocketFlags.None, timeout.Token);
            }
            catch (SocketException)
            {
                break;
            }
            if (n == 0) break;
            buffer.Write(chunk, 0, n);
        }

        string raw = Encoding.Latin1.GetString(buffer.ToArray());
        int split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(split >= 0, "response has no header terminator: " + raw);
        string[] lines = raw[..split].Split("\r\n");
        string[] statusParts = lines[0].Split(' ', 3);
        Assert.Equal("HTTP/1.1", statusParts[0]);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            Assert.True(colon > 0, "malformed response header: " + line);
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return new RawResponse(int.Parse(statusParts[1], CultureInfo.InvariantCulture), headers, raw[(split + 4)..]);
    }

    [Fact]
    public async Task RawHttp_HandlesHttp10QueryStringsAndMalformedOrOversizedRequests()
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        await using var server = new VpnGatewayControlServer(core, NoReload);
        IPEndPoint endpoint = server.EndPoint;

        RawResponse flows10 = await SendRawAsync(endpoint, "GET /v1/flows HTTP/1.0\r\n\r\n");
        Assert.Equal(200, flows10.Status);
        Assert.Equal("[]", flows10.Body);
        Assert.Equal("application/json; charset=utf-8", flows10.Headers["Content-Type"]);
        Assert.Equal("no-store", flows10.Headers["Cache-Control"]);
        Assert.Equal("close", flows10.Headers["Connection"]);
        Assert.Equal(flows10.Body.Length.ToString(CultureInfo.InvariantCulture), flows10.Headers["Content-Length"]);

        RawResponse statusQuery = await SendRawAsync(endpoint, "GET /v1/status?verbose=1 HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.Equal(200, statusQuery.Status);
        using (JsonDocument doc = JsonDocument.Parse(statusQuery.Body))
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);

        RawResponse lfOnly = await SendRawAsync(endpoint, "GET /v1/flows HTTP/1.1\nHost: localhost\n\n");
        Assert.Equal(200, lfOnly.Status);
        Assert.Equal("[]", lfOnly.Body);

        RawResponse unknown = await SendRawAsync(endpoint, "GET /v1/missing HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.Equal(404, unknown.Status);
        using (JsonDocument doc = JsonDocument.Parse(unknown.Body))
            Assert.Equal("not found", doc.RootElement.GetProperty("error").GetString());

        RawResponse methodNotAllowed = await SendRawAsync(endpoint, "GET /v1/reload HTTP/1.1\r\nHost: localhost\r\n\r\n");
        Assert.Equal(405, methodNotAllowed.Status);
        Assert.Equal("POST", methodNotAllowed.Headers["Allow"]);
        using (JsonDocument doc = JsonDocument.Parse(methodNotAllowed.Body))
            Assert.Equal("method not allowed", doc.RootElement.GetProperty("error").GetString());

        (string Request, int Status, string Message)[] rejected =
        [
            ("GET /v1/status\r\n\r\n", 400, "Malformed request line."),
            ("GET /v1/status HTTP/2.0\r\n\r\n", 400, "Unsupported HTTP version."),
            ("get /v1/status HTTP/1.1\r\n\r\n", 400, "Malformed request method."),
            ("POST /v1/reload HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n", 400, "Chunked request bodies are not supported."),
            ("POST /v1/reload HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\nContent-Length: 5\r\n\r\n", 400, "Invalid Content-Length header."),
            ("POST /v1/reload HTTP/1.1\r\nHost: x\r\nContent-Length: abc\r\n\r\n", 400, "Invalid Content-Length header."),
            ("POST /v1/reload HTTP/1.1\r\nHost: x\r\nContent-Length: -1\r\n\r\n", 400, "Invalid Content-Length header."),
            ("GET /v1/status HTTP/1.1\r\nHost: x\r\n folded: y\r\n\r\n", 400, "Folded request headers are not supported."),
            ("GET /v1/status HTTP/1.1\r\nHost: x\r\nBadHeader\r\n\r\n", 400, "Malformed request header."),
            ("GET /v1/status#frag HTTP/1.1\r\nHost: x\r\n\r\n", 400, "Malformed request target."),
            ("POST /v1/reload HTTP/1.1\r\nHost: x\r\nContent-Length: 65537\r\n\r\n", 413, "The request body is too large."),
        ];
        for (int i = 0; i < rejected.Length; i++)
        {
            (string request, int expectedStatus, string message) = rejected[i];
            RawResponse raw = await SendRawAsync(endpoint, request);
            Assert.True(expectedStatus == raw.Status, $"case {i}: status {raw.Status} body <{raw.Body}>");
            Assert.True(raw.Body.Length > 0, $"case {i}: empty body, status {raw.Status}, headers {string.Join("; ", raw.Headers.Select(h => h.Key + "=" + h.Value))}");
            using JsonDocument doc = JsonDocument.Parse(raw.Body);
            Assert.Equal(message, doc.RootElement.GetProperty("error").GetString());
        }

        RawResponse empty = await SendRawAsync(endpoint, string.Empty, halfClose: true);
        Assert.Equal(400, empty.Status);
        Assert.Contains("ended before a complete request", empty.Body);

        RawResponse shortBody = await SendRawAsync(endpoint, "POST /v1/reload HTTP/1.1\r\nHost: x\r\nContent-Length: 10\r\n\r\nabc", halfClose: true);
        Assert.Equal(400, shortBody.Status);
        Assert.Contains("body ended early", shortBody.Body);

        // One byte past the 16 KiB header limit: the request never reaches routing.
        string oversized = "GET /v1/status HTTP/1.1\r\nX-Big: " + new string('a', 16349) + "\r\n\r\n";
        Assert.Equal(16 * 1024 + 1, oversized.Length);
        RawResponse tooLarge = await SendRawAsync(endpoint, oversized);
        Assert.Equal(431, tooLarge.Status);
        using (JsonDocument doc = JsonDocument.Parse(tooLarge.Body))
            Assert.Equal("The request headers are too large.", doc.RootElement.GetProperty("error").GetString());

        // The server keeps serving normally afterwards.
        RawResponse finallyOk = await SendRawAsync(endpoint, "GET /v1/flows HTTP/1.1\r\nHost: x\r\n\r\n");
        Assert.Equal(200, finallyOk.Status);
    }

    [Fact]
    public async Task Ipv6Loopback_CanServeRequests()
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        VpnGatewayControlServer server;
        try
        {
            server = new VpnGatewayControlServer(core, NoReload, IPAddress.IPv6Loopback);
        }
        catch (SocketException)
        {
            return; // The host has no IPv6 loopback.
        }
        await using (server)
        {
            Assert.Equal(AddressFamily.InterNetworkV6, server.EndPoint.AddressFamily);
            Assert.Equal(IPAddress.IPv6Loopback, server.EndPoint.Address);
            Assert.NotEqual(0, server.EndPoint.Port);
            Assert.True(server.BaseAddress.IsLoopback);
            Assert.Equal(server.EndPoint.Port, server.BaseAddress.Port);
            using HttpClient client = NewClient(server);
            using HttpResponseMessage response = await client.GetAsync("/v1/flows");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("[]", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task DisposeAsync_StopsListening_AndIsIdempotent()
    {
        await using VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), sharedKey: 50);
        var server = new VpnGatewayControlServer(core, NoReload);
        using HttpClient client = NewClient(server);
        using (HttpResponseMessage ok = await client.GetAsync("/v1/flows"))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        IPEndPoint endpoint = server.EndPoint;
        await server.DisposeAsync();
        await server.DisposeAsync();
        using var probe = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<SocketException>(() => probe.ConnectAsync(endpoint, timeout.Token).AsTask());
        // The gateway remains usable after its control interface is gone.
        Assert.Equal(1, core.GetStatus().Keys);
    }
}

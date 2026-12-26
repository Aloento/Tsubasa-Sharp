using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class VpnGatewayCoreTests
{
    [Fact]
    public async Task Admission_AcceptsOnlyCurrentUnrefusedKeys_AndIsolatesClients()
    {
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnPeer browser = VpnTestKit.StreamsOnly("browser", 3);
        VpnPeer carol = new("carol", VpnTestKit.Key(4), [VpnTestKit.Prefix("10.9.0.4/32")], refuseReason: "expired");
        VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy(), [alice, bob, browser, carol], sharedKey: 99);
        var aliceSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(VpnTestKit.Credential(core, 1), aliceSink);
        var bobSink = new RecordingSink();
        VpnGatewaySession bobSession = core.AdmitSession(VpnTestKit.Credential(core, 2), bobSink);
        var sharedSink = new RecordingSink();
        VpnGatewaySession sharedSession = core.AdmitSession(VpnTestKit.Credential(core, 99), sharedSink);
        var browserSink = new RecordingSink();
        VpnGatewaySession browserSession = core.AdmitSession(VpnTestKit.Credential(core, 3), browserSink);
        Assert.Equal("alice", aliceSession.UserName);
        Assert.Equal(string.Empty, sharedSession.UserName);
        Assert.True(aliceSession.IsOpen);
        Assert.NotEqual(aliceSession.Id, bobSession.Id);

        // A credential nobody issued, or one carrying a valid key under another name, is refused.
        var stranger = new VpnPeer("alice", VpnTestKit.Key(55), [VpnTestKit.Prefix("10.9.0.2/32")]);
        VpnGatewayAdmissionException notAuthorized = Assert.Throws<VpnGatewayAdmissionException>(() => core.AdmitSession(stranger, new RecordingSink()));
        Assert.Equal(VpnAdmissionFailure.NotAuthorized, notAuthorized.Failure);
        var impostor = new VpnPeer("bob", VpnTestKit.Key(1), [VpnTestKit.Prefix("10.9.0.2/32")]);
        Assert.Equal(VpnAdmissionFailure.NotAuthorized, Assert.Throws<VpnGatewayAdmissionException>(() => core.AdmitSession(impostor, new RecordingSink())).Failure);
        VpnGatewayAdmissionException refused = Assert.Throws<VpnGatewayAdmissionException>(() => core.AdmitSession(VpnTestKit.Credential(core, 4), new RecordingSink()));
        Assert.Equal(VpnAdmissionFailure.Refused, refused.Failure);
        Assert.DoesNotContain("expired", refused.Message, StringComparison.OrdinalIgnoreCase);

        // The streams-only client is admitted, yet none of its inner traffic is served and it holds no address.
        byte[] browserPacket = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1234, VpnTestKit.GatewayDest, 53, "browser"u8);
        Assert.Equal(VpnPacketResult.DroppedStreamsOnlyClient, await core.HandleClientPacketAsync(browserSession, browserPacket));
        Assert.Empty(browserSink.Packets);
        core.DeclareClientAddresses(browserSession, AddressFamily.InterNetwork, [VpnTestKit.AliceV4]);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
        Assert.Empty(browserSink.Packets);

        // Alice's first accepted packet claims her source; return traffic reaches only her sink.
        byte[] aliceOut = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5000, VpnTestKit.GatewayDest, 53, "out"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, aliceOut));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
        Assert.Single(aliceSink.Packets);
        Assert.Empty(bobSink.Packets);
        Assert.Empty(sharedSink.Packets);
        Assert.Empty(browserSink.Packets);

        var users = core.GetUsers();
        Assert.Equal(new[] { "", "alice", "bob", "browser", "carol" }, users.Select(u => u.Name).ToArray());
        Assert.Equal(0, users.Single(u => u.Name == "carol").Sessions);
        Assert.Equal(1, users.Single(u => u.Name == "alice").Sessions);
        Assert.Equal(1, users.Single(u => u.Name == "browser").Sessions);
        Assert.Equal(1, users.Single(u => u.Name == "").Sessions);
        Assert.All(users, u => Assert.Equal(0, u.Flows));

        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(4, status.ActiveSessions);
        Assert.Equal(5, status.Clients);
        Assert.Equal(5, status.Keys);
        Assert.True(status.HasSharedKey);
        Assert.Equal(4UL, status.SessionsOpened);
        Assert.Equal(0UL, status.SessionsClosed);
        Assert.Equal(1UL, status.DroppedStreamsOnly);
        Assert.Equal(1UL, status.DroppedGatewayDisabled);
        Assert.Equal(0UL, status.SessionsRejectedLimit);

        await core.DisposeAsync();
        Assert.False(aliceSession.IsOpen);
        Assert.False(bobSession.IsOpen);
        Assert.False(sharedSession.IsOpen);
        Assert.False(browserSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.GatewayStopped }, aliceSink.Closes.ToArray());
        Assert.Equal(new[] { VpnSessionCloseReason.GatewayStopped }, bobSink.Closes.ToArray());
        Assert.Equal(new[] { VpnSessionCloseReason.GatewayStopped }, sharedSink.Closes.ToArray());
        Assert.Equal(new[] { VpnSessionCloseReason.GatewayStopped }, browserSink.Closes.ToArray());
    }

    [Fact]
    public async Task ClientToClient_DeliversBetweenRegisteredSessions_WhenEnabled()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        var forwarder = new RecordingForwarder();
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob], forwarder: forwarder);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);

        // A destination nobody has spoken from yet is not a client route; with no gateway it is dropped.
        byte[] firstFromBob = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "first"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(bobSession, firstFromBob));
        Assert.Empty(aliceSink.Packets);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.Single(bobSink.Packets);

        byte[] aliceToBob = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, "hello"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(aliceSession, aliceToBob));
        Assert.Equal(2, bobSink.Packets.Count);
        Assert.Equal(aliceToBob, bobSink.Packets[^1]);
        Assert.Empty(aliceSink.Packets);

        byte[] bobToAlice = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "world"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobToAlice));
        Assert.Equal(bobToAlice, Assert.Single(aliceSink.Packets));
        Assert.Empty(forwarder.Packets);

        // Traffic addressed to the sender itself, and traffic to an unknown destination, never become return traffic.
        byte[] toSelf = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 6000, VpnTestKit.AliceV4, 6001, "self"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, toSelf));
        byte[] toUnknown = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 6000, VpnTestKit.GatewayDest, 80, "out"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, toUnknown));
        Assert.Single(aliceSink.Packets);
        Assert.Empty(forwarder.Packets);

        var users = core.GetUsers().ToDictionary(u => u.Name);
        Assert.Equal((ulong)(firstFromBob.Length + bobToAlice.Length), users["bob"].BytesFromClient);
        Assert.Equal((ulong)(aliceToBob.Length + toSelf.Length + toUnknown.Length), users["alice"].BytesFromClient);
        Assert.Equal((ulong)bobToAlice.Length, users["alice"].BytesToClient);
        Assert.Equal((ulong)(VpnTestKit.Reply(VpnTestKit.BobV4).Length + aliceToBob.Length), users["bob"].BytesToClient);

        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(5UL, status.PacketsFromClients);
        Assert.Equal(3UL, status.PacketsToClients);
        Assert.Equal(3UL, status.DroppedGatewayDisabled);
        Assert.Equal(0UL, status.DroppedClientToClientDisabled);
        Assert.Equal(0UL, status.DroppedUnknownDestination);
        Assert.Equal(0UL, status.SendFailures);
    }

    [Fact]
    public async Task ClientToClient_Disabled_DropsPeerTraffic_WithoutLeakingToGateway()
    {
        var policy = new VpnGatewayPolicy
        {
            EnableGateway = true,
            EnableClientToClient = false,
            GatewayAllowedNetworks = [VpnTestKit.Prefix("0.0.0.0/0")],
        };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        var forwarder = new RecordingForwarder();
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob], forwarder: forwarder);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);

        byte[] bobOut = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.GatewayDest, 80, "bob-out"u8);
        byte[] aliceOut = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.GatewayDest, 80, "alice-out"u8);
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(bobSession, bobOut));
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, aliceOut));
        Assert.Equal(2, forwarder.Packets.Count);

        byte[] bobToAlice = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "peer"u8);
        Assert.Equal(VpnPacketResult.DroppedClientToClientDisabled, await core.HandleClientPacketAsync(bobSession, bobToAlice));
        Assert.Empty(aliceSink.Packets);
        byte[] aliceToBob = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, "peer"u8);
        Assert.Equal(VpnPacketResult.DroppedClientToClientDisabled, await core.HandleClientPacketAsync(aliceSession, aliceToBob));
        Assert.Empty(bobSink.Packets);
        Assert.Equal(2, forwarder.Packets.Count);

        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.Single(aliceSink.Packets);
        Assert.Single(bobSink.Packets);
        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(4UL, status.PacketsFromClients);
        Assert.Equal(2UL, status.PacketsToClients);
        Assert.Equal(2UL, status.DroppedClientToClientDisabled);
        Assert.Equal(0UL, status.DroppedGatewayNotAllowed);
    }

    [Fact]
    public async Task ClientToClient_Enabled_TakesPrecedenceOverAnAllowAllGateway()
    {
        var policy = new VpnGatewayPolicy
        {
            EnableGateway = true,
            EnableClientToClient = true,
            GatewayAllowedNetworks = [VpnTestKit.Prefix("0.0.0.0/0")],
        };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        var forwarder = new RecordingForwarder();
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob], forwarder: forwarder);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);

        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.GatewayDest, 80, "a"u8)));
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(bobSession, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 1, VpnTestKit.GatewayDest, 80, "b"u8)));
        Assert.Equal(2, forwarder.Packets.Count);

        byte[] bobToAlice = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "direct"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobToAlice));
        Assert.Equal(bobToAlice, Assert.Single(aliceSink.Packets));
        Assert.Equal(2, forwarder.Packets.Count);
        Assert.Equal(0UL, core.GetStatus().DroppedClientToClientDisabled);
    }

    [Fact]
    public async Task SourceAdmission_DropsSpoofedSourcesFromBoundKeysAndSharedCredential()
    {
        var policy = new VpnGatewayPolicy
        {
            EnableGateway = true,
            GatewayAllowedNetworks = [VpnTestKit.Prefix("0.0.0.0/0"), VpnTestKit.Prefix("::/0")],
        };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32", "fd00::2/128");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        var forwarder = new RecordingForwarder();
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob], sharedKey: 99, forwarder: forwarder);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        var sharedSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        VpnGatewaySession sharedSession = core.AdmitSession(VpnTestKit.Credential(core, 99), sharedSink);

        Assert.Equal(VpnPacketResult.DroppedSourceNotAllowed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.GatewayDest, 80, "spoof"u8)));
        Assert.Equal(VpnPacketResult.DroppedSourceNotAllowed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.BobV4, 8080, "spoof-self"u8)));
        Assert.Equal(VpnPacketResult.DroppedSourceNotAllowed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.BobV6, 40000, VpnTestKit.GatewayDest6, 80, "spoof6"u8)));
        Assert.Empty(forwarder.Packets);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV6)));
        Assert.Empty(bobSink.Packets);
        Assert.Empty(aliceSink.Packets);
        Assert.Equal((ulong)0, core.GetUsers().Single(u => u.Name == "alice").BytesFromClient);

        byte[] legit = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 40000, VpnTestKit.GatewayDest, 80, "legit"u8);
        byte[] legit6 = L3VpnTestPackets.Udp(VpnTestKit.AliceV6, 40000, VpnTestKit.GatewayDest6, 80, "legit6"u8);
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, legit));
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, legit6));
        Assert.Equal(legit, forwarder.Packets[0]);
        Assert.Equal(legit6, forwarder.Packets[1]);

        // The shared credential cannot borrow an address any named key holds, but may use unclaimed ones.
        Assert.Equal(VpnPacketResult.DroppedSourceNotAllowed, await core.HandleClientPacketAsync(sharedSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.GatewayDest, 80, "shared-spoof"u8)));
        Assert.Equal(VpnPacketResult.DroppedSourceNotAllowed, await core.HandleClientPacketAsync(sharedSession, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 1, VpnTestKit.GatewayDest, 80, "shared-spoof"u8)));
        byte[] sharedLegit = L3VpnTestPackets.Udp(IPAddress.Parse("192.0.2.55"), 1, VpnTestKit.GatewayDest, 80, "shared"u8);
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(sharedSession, sharedLegit));
        Assert.Equal(3, forwarder.Packets.Count);

        byte[] bobLegit = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.GatewayDest, 80, "bob"u8);
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(bobSession, bobLegit));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.Single(bobSink.Packets);
        Assert.Empty(aliceSink.Packets);
        Assert.Empty(sharedSink.Packets);

        // Alice's packet to Bob's owned address is peer traffic, dropped while client-to-client is off.
        byte[] aliceToBob = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.BobV4, 2, "peer"u8);
        Assert.Equal(VpnPacketResult.DroppedClientToClientDisabled, await core.HandleClientPacketAsync(aliceSession, aliceToBob));
        Assert.Equal(4, forwarder.Packets.Count);

        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(5UL, status.DroppedSourceNotAllowed);
        Assert.Equal(1UL, status.DroppedClientToClientDisabled);
        Assert.Equal(5UL, status.PacketsFromClients);
        Assert.Equal(1UL, status.PacketsToClients);
        Assert.Equal(2UL, status.DroppedUnknownDestination);
        var users = core.GetUsers().ToDictionary(u => u.Name);
        Assert.Equal((ulong)(legit.Length + legit6.Length + aliceToBob.Length), users["alice"].BytesFromClient);
        Assert.Equal((ulong)bobLegit.Length, users["bob"].BytesFromClient);
        Assert.Equal((ulong)sharedLegit.Length, users[""].BytesFromClient);
        Assert.Equal((ulong)VpnTestKit.Reply(VpnTestKit.BobV4).Length, users["bob"].BytesToClient);
        Assert.Equal((ulong)0, users["alice"].BytesToClient);
    }

    [Fact]
    public async Task Gateway_AppliesAllowAndDenyLists_AndForwarderFailuresAreCounted()
    {
        var policy = new VpnGatewayPolicy
        {
            EnableGateway = true,
            EnableClientToClient = true,
            GatewayAllowedNetworks = [VpnTestKit.Prefix("10.0.0.0/8"), VpnTestKit.Prefix("198.51.100.0/24"), VpnTestKit.Prefix("2001:db8::/32")],
            GatewayDeniedNetworks = [VpnTestKit.Prefix("10.1.0.0/16"), VpnTestKit.Prefix("2001:db8:1::/48")],
        };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.0/24", "fd00::/64");
        var forwarder = new RecordingForwarder();
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice], forwarder: forwarder);
        VpnGatewaySession aliceSession = core.AdmitSession(alice, new RecordingSink());

        byte[] allowed = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, IPAddress.Parse("10.2.3.4"), 80, "allowed"u8);
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, allowed));
        Assert.Equal(VpnPacketResult.DroppedGatewayDestinationNotAllowed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, IPAddress.Parse("10.1.2.3"), 80, "denied"u8)));
        Assert.Equal(VpnPacketResult.DroppedGatewayDestinationNotAllowed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, IPAddress.Parse("8.8.8.8"), 80, "outside"u8)));
        byte[] allowed6 = L3VpnTestPackets.Udp(VpnTestKit.AliceV6, 1000, IPAddress.Parse("2001:db8:2::1"), 80, "allowed6"u8);
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, allowed6));
        Assert.Equal(VpnPacketResult.DroppedGatewayDestinationNotAllowed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV6, 1000, IPAddress.Parse("2001:db8:1::1"), 80, "denied6"u8)));
        Assert.Equal(2, forwarder.Packets.Count);
        Assert.Equal(allowed, forwarder.Packets[0]);
        Assert.Equal(allowed6, forwarder.Packets[1]);
        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(3UL, status.DroppedGatewayNotAllowed);
        Assert.Equal(5UL, status.PacketsFromClients);
        Assert.Equal(0UL, status.SendFailures);

        // With the gateway off nothing is forwarded, even to an allowed destination.
        var offForwarder = new RecordingForwarder();
        VpnGatewayCore off = VpnTestKit.CreateCore(policy with { EnableGateway = false }, [alice], forwarder: offForwarder);
        VpnGatewaySession offSession = off.AdmitSession(alice, new RecordingSink());
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await off.HandleClientPacketAsync(offSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, IPAddress.Parse("10.2.3.4"), 80, "off"u8)));
        Assert.Empty(offForwarder.Packets);

        // An empty allow list forwards nothing.
        var closedForwarder = new RecordingForwarder();
        VpnGatewayCore closed = VpnTestKit.CreateCore(new VpnGatewayPolicy { EnableGateway = true }, [alice], forwarder: closedForwarder);
        VpnGatewaySession closedSession = closed.AdmitSession(alice, new RecordingSink());
        Assert.Equal(VpnPacketResult.DroppedGatewayDestinationNotAllowed, await closed.HandleClientPacketAsync(closedSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, VpnTestKit.GatewayDest, 80, "closed"u8)));
        Assert.Empty(closedForwarder.Packets);

        // A forwarder failure is reported once per packet and does not end the session.
        forwarder.Failure = new IOException("tun is down");
        Assert.Equal(VpnPacketResult.SendFailed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, IPAddress.Parse("10.2.3.5"), 80, "fail"u8)));
        Assert.Equal(1UL, core.GetStatus().SendFailures);
        Assert.Equal(2, forwarder.Packets.Count);
        forwarder.Failure = null;
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, IPAddress.Parse("10.2.3.6"), 80, "ok"u8)));
        Assert.Equal(3, forwarder.Packets.Count);
        Assert.Equal(1UL, core.GetStatus().SendFailures);
    }

    [Fact]
    public void Policy_Validation_AndConstructorPreconditions()
    {
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        Assert.ThrowsAny<ArgumentException>(() => new VpnGatewayPolicy { MaxSessions = 0 }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new VpnGatewayPolicy { MaxSessions = 100_001 }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new VpnGatewayPolicy { IdleTimeout = TimeSpan.Zero }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new VpnGatewayPolicy { IdleTimeout = TimeSpan.FromSeconds(-1) }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new VpnGatewayPolicy { MaxPacketBytes = 19 }.Validate());
        Assert.ThrowsAny<ArgumentException>(() => new VpnGatewayPolicy { MaxPacketBytes = 65536 }.Validate());
        new VpnGatewayPolicy { IdleTimeout = Timeout.InfiniteTimeSpan, MaxSessions = 100_000, MaxPacketBytes = 20 }.Validate();
        new VpnGatewayPolicy { GatewayAllowedNetworks = [VpnTestKit.Prefix("10.0.0.0/8"), VpnTestKit.Prefix("10.1.0.0/16")], GatewayDeniedNetworks = [VpnTestKit.Prefix("10.2.0.0/16")] }.Validate();
        Assert.Throws<ArgumentNullException>(() => new VpnGatewayPolicy { GatewayAllowedNetworks = null! }.Validate());

        Assert.Throws<ArgumentException>(() => new VpnGatewayCore(new VpnGatewayPolicy(), VpnPeerDirectory.Create([alice], streamsEnabled: false)));
        Assert.Throws<ArgumentException>(() => new VpnGatewayCore(new VpnGatewayPolicy { EnableGateway = true }, VpnPeerDirectory.Create([alice])));
        Assert.Throws<ArgumentNullException>(() => new VpnGatewayCore(null!, VpnPeerDirectory.Create([alice])));
        Assert.Throws<ArgumentNullException>(() => new VpnGatewayCore(new VpnGatewayPolicy(), null!));
    }

    [Fact]
    public async Task Ipv6_RoutesBetweenClients_AndCanBeDisabledWithoutAffectingIpv4()
    {
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32", "fd00::2/128");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32", "fd00::3/128");
        var policy = new VpnGatewayPolicy { EnableClientToClient = true, EnableIpv6 = true };
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob]);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);

        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV6, 5353, VpnTestKit.GatewayDest6, 80, "reg-a6"u8)));
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(bobSession, L3VpnTestPackets.Udp(VpnTestKit.BobV6, 40000, VpnTestKit.GatewayDest6, 80, "reg-b6"u8)));
        byte[] bobV6ToAlice = L3VpnTestPackets.Udp(VpnTestKit.BobV6, 40000, VpnTestKit.AliceV6, 5353, "v6-hello"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobV6ToAlice));
        Assert.Equal(bobV6ToAlice, Assert.Single(aliceSink.Packets));
        byte[] aliceV6ToBob = L3VpnTestPackets.Udp(VpnTestKit.AliceV6, 5353, VpnTestKit.BobV6, 40000, "v6-reply"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(aliceSession, aliceV6ToBob));
        Assert.Equal(aliceV6ToBob, Assert.Single(bobSink.Packets));

        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [VpnTestKit.AliceV4]);
        core.DeclareClientAddresses(bobSession, AddressFamily.InterNetwork, [VpnTestKit.BobV4]);
        byte[] aliceV4ToBob = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, "v4"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(aliceSession, aliceV4ToBob));
        Assert.Equal(aliceV4ToBob, bobSink.Packets[^1]);

        // With IPv6 disabled, the IPv6 packet is refused before admission while IPv4 still flows.
        VpnGatewayCore off = VpnTestKit.CreateCore(policy with { EnableIpv6 = false }, [alice, bob]);
        var offAliceSink = new RecordingSink();
        var offBobSink = new RecordingSink();
        VpnGatewaySession offAlice = off.AdmitSession(alice, offAliceSink);
        VpnGatewaySession offBob = off.AdmitSession(bob, offBobSink);
        off.DeclareClientAddresses(offAlice, AddressFamily.InterNetwork, [VpnTestKit.AliceV4]);
        off.DeclareClientAddresses(offBob, AddressFamily.InterNetwork, [VpnTestKit.BobV4]);
        Assert.Equal(VpnPacketResult.DroppedIpv6Disabled, await off.HandleClientPacketAsync(offAlice, L3VpnTestPackets.Udp(VpnTestKit.AliceV6, 1, VpnTestKit.BobV6, 2, "off6"u8)));
        Assert.Empty(offBobSink.Packets);
        Assert.False(await off.DeliverFromGatewayAsync(L3VpnTestPackets.Udp(VpnTestKit.GatewayDest6, 53, VpnTestKit.AliceV6, 40000, "reply6"u8)));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await off.HandleClientPacketAsync(offAlice, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.BobV4, 2, "v4off"u8)));
        Assert.Single(offBobSink.Packets);
        VpnGatewayStatus offStatus = off.GetStatus();
        Assert.Equal(1UL, offStatus.DroppedIpv6Disabled);
        Assert.Equal(0UL, offStatus.DroppedUnknownDestination);
        Assert.Equal(0UL, offStatus.DroppedSourceNotAllowed);
    }

    [Fact]
    public async Task Gateway_Ipv6RepliesReachTheRegisteredClient()
    {
        var policy = new VpnGatewayPolicy
        {
            EnableGateway = true,
            GatewayAllowedNetworks = [VpnTestKit.Prefix("::/0")],
        };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "fd00::2/128");
        var forwarder = new RecordingForwarder();
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice], forwarder: forwarder);
        var aliceSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);

        byte[] outbound = L3VpnTestPackets.Udp(VpnTestKit.AliceV6, 40000, VpnTestKit.GatewayDest6, 53, "query"u8);
        Assert.Equal(VpnPacketResult.DeliveredToGateway, await core.HandleClientPacketAsync(aliceSession, outbound));
        Assert.Equal(outbound, Assert.Single(forwarder.Packets));
        byte[] reply = L3VpnTestPackets.Udp(VpnTestKit.GatewayDest6, 53, VpnTestKit.AliceV6, 40000, "answer"u8);
        Assert.True(await core.DeliverFromGatewayAsync(reply));
        Assert.Equal(reply, Assert.Single(aliceSink.Packets));
        Assert.False(await core.DeliverFromGatewayAsync(L3VpnTestPackets.Udp(VpnTestKit.GatewayDest6, 53, VpnTestKit.BobV6, 40000, "nobody"u8)));
        Assert.Equal(1UL, core.GetStatus().DroppedUnknownDestination);
    }

    [Fact]
    public async Task Declarations_ReplacePerFamily_IgnoreDisallowedAddresses_AndCapAtEight()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.0/24", "fd00::/64");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.1.0/24", "fd00:1::/64");
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob]);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);

        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [VpnTestKit.AliceV4, VpnTestKit.BobV4]);
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetworkV6, [VpnTestKit.AliceV6, VpnTestKit.BobV6]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV6)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV6)));
        Assert.Equal(4, aliceSink.Packets.Count);
        Assert.Empty(bobSink.Packets);

        // Replacing the IPv4 set leaves the IPv6 set alone.
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [VpnTestKit.BobV4, VpnTestKit.CarolV4]);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.CarolV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV6)));
        Assert.Equal(7, aliceSink.Packets.Count);

        // Addresses the key may not hold are ignored, so the declaration is empty and drops the old set.
        IPAddress bobAddress = IPAddress.Parse("10.9.1.7");
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [bobAddress]);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(bobAddress)));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV6)));
        Assert.Equal(8, aliceSink.Packets.Count);

        // Bob may hold his own address; Alice's attempt to declare it cannot steal the route.
        core.DeclareClientAddresses(bobSession, AddressFamily.InterNetwork, [bobAddress]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(bobAddress)));
        Assert.Single(bobSink.Packets);
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [bobAddress]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(bobAddress)));
        Assert.Equal(2, bobSink.Packets.Count);
        Assert.Equal(8, aliceSink.Packets.Count);

        // An empty v6 declaration drops both v6 routes; Bob's own v6 declaration claims his.
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetworkV6, []);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV6)));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV6)));
        IPAddress bobV6Address = IPAddress.Parse("fd00:1::3");
        core.DeclareClientAddresses(bobSession, AddressFamily.InterNetworkV6, [VpnTestKit.BobV6]);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV6)));
        core.DeclareClientAddresses(bobSession, AddressFamily.InterNetworkV6, [bobV6Address]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(bobV6Address)));
        Assert.Equal(3, bobSink.Packets.Count);

        // Nine declared addresses: only the first eight are held.
        IPAddress[] nine = [.. Enumerable.Range(0, 9).Select(i => IPAddress.Parse($"10.9.0.{10 + i}"))];
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, nine);
        for (int i = 0; i < 8; i++) Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(nine[i])));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(nine[8])));
        Assert.Equal(16, aliceSink.Packets.Count);

        // An allowed source beyond the cap is admitted but does not become a route.
        IPAddress ninth = IPAddress.Parse("10.9.0.29");
        byte[] fromNinth = L3VpnTestPackets.Udp(ninth, 1234, IPAddress.Parse("10.9.0.30"), 53, "cap"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, fromNinth));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(ninth)));
        // A source already held keeps its route.
        byte[] fromHeld = L3VpnTestPackets.Udp(nine[0], 1234, IPAddress.Parse("10.9.0.30"), 53, "held"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, fromHeld));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(nine[0])));
        Assert.Equal(17, aliceSink.Packets.Count);

        // A fresh declaration of nine replaces the old eight and still holds only eight.
        IPAddress[] fresh = [.. Enumerable.Range(0, 9).Select(i => IPAddress.Parse($"10.9.0.{30 + i}"))];
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, fresh);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(fresh[7])));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(fresh[8])));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(nine[0])));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(ninth)));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(nine[8])));
    }

    [Fact]
    public async Task UnboundKeys_LastHeardWins_AndDeclarationDropReleasesTheRoute()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = new("alice", VpnTestKit.Key(1));
        VpnPeer bob = new("bob", VpnTestKit.Key(2));
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob]);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        IPAddress shared = IPAddress.Parse("10.77.0.9");
        IPAddress other = IPAddress.Parse("10.77.0.10");

        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(shared, 40000, other, 53, "alice"u8)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(shared)));
        Assert.Single(aliceSink.Packets);
        Assert.Empty(bobSink.Packets);

        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(bobSession, L3VpnTestPackets.Udp(shared, 40000, other, 53, "bob"u8)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(shared)));
        Assert.Single(aliceSink.Packets);
        Assert.Single(bobSink.Packets);

        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [shared]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(shared)));
        Assert.Equal(2, aliceSink.Packets.Count);
        Assert.Single(bobSink.Packets);

        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, []);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(shared)));
        Assert.Equal(2, aliceSink.Packets.Count);
        Assert.Single(bobSink.Packets);
        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(3UL, status.PacketsToClients);
        Assert.Equal(1UL, status.DroppedUnknownDestination);
        Assert.Equal(0UL, status.DroppedSourceNotAllowed);
    }

    [Fact]
    public async Task Declarations_RedeclaringReclaimsRoute_FromAnotherSession()
    {
        VpnPeer alice = new("alice", VpnTestKit.Key(1));
        VpnPeer bob = new("bob", VpnTestKit.Key(2));
        VpnGatewayCore core = VpnTestKit.CreateCore(new VpnGatewayPolicy { EnableClientToClient = true }, [alice, bob]);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        IPAddress address = IPAddress.Parse("10.77.0.20");
        IPAddress otherAddress = IPAddress.Parse("10.77.0.21");

        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [address]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(address)));
        Assert.Single(aliceSink.Packets);

        core.DeclareClientAddresses(bobSession, AddressFamily.InterNetwork, [address]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(address)));
        Assert.Single(aliceSink.Packets);
        Assert.Single(bobSink.Packets);

        // Alice still has the address in her held set, so redeclaring it takes the route back.
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, [address]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(address)));
        Assert.Equal(2, aliceSink.Packets.Count);
        Assert.Single(bobSink.Packets);

        // Bob dropping it from his declaration must not disturb Alice's route.
        core.DeclareClientAddresses(bobSession, AddressFamily.InterNetwork, [otherAddress]);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(address)));
        Assert.Equal(3, aliceSink.Packets.Count);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(otherAddress)));
        Assert.Equal(2, bobSink.Packets.Count);

        // Alice dropping it removes the route; Bob no longer holds it either.
        core.DeclareClientAddresses(aliceSession, AddressFamily.InterNetwork, []);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(address)));
    }

    [Fact]
    public async Task SessionLimit_IsEnforcedPerGateway_AndReleasedOnClose()
    {
        var policy = new VpnGatewayPolicy { MaxSessions = 2 };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob]);
        VpnGatewaySession first = core.AdmitSession(alice, new RecordingSink());
        VpnGatewaySession second = core.AdmitSession(alice, new RecordingSink());

        VpnGatewayAdmissionException rejected = Assert.Throws<VpnGatewayAdmissionException>(() => core.AdmitSession(bob, new RecordingSink()));
        Assert.Equal(VpnAdmissionFailure.SessionLimitReached, rejected.Failure);
        Assert.Equal(2, core.GetStatus().ActiveSessions);
        Assert.Equal(1UL, core.GetStatus().SessionsRejectedLimit);
        Assert.Equal(2, core.GetUsers().Single(u => u.Name == "alice").Sessions);
        Assert.Equal(0, core.GetUsers().Single(u => u.Name == "bob").Sessions);
        Assert.True(first.IsOpen);
        Assert.True(second.IsOpen);

        await core.CloseSessionAsync(first);
        Assert.False(first.IsOpen);
        Assert.True(second.IsOpen);
        Assert.Equal(1, core.GetStatus().ActiveSessions);
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "alice").Sessions);

        VpnGatewaySession third = core.AdmitSession(bob, new RecordingSink());
        Assert.True(third.IsOpen);
        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(2, status.ActiveSessions);
        Assert.Equal(3UL, status.SessionsOpened);
        Assert.Equal(1UL, status.SessionsClosed);
        Assert.Equal(1UL, status.SessionsRejectedLimit);
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "alice").Sessions);
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "bob").Sessions);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task IdleReaper_ClosesOnlySessionsIdlePastTheTimeout_AndCountsThemAsActivity()
    {
        var time = new ManualTimeProvider();
        var policy = new VpnGatewayPolicy { EnableClientToClient = true, IdleTimeout = TimeSpan.FromMinutes(2) };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob], time: time);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        await core.HandleClientPacketAsync(bobSession, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "reg-bob"u8));
        await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, "reg-alice"u8));

        time.Advance(TimeSpan.FromMinutes(1));
        // Bob's packet at t+1m refreshes him only; Alice was last active at t.
        byte[] bobAtOne = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "one"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobAtOne));
        time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await core.ReapIdleSessionsAsync());
        Assert.False(aliceSession.IsOpen);
        Assert.True(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.IdleTimeout }, aliceSink.Closes.ToArray());
        Assert.Empty(bobSink.Closes);
        Assert.Equal(1UL, core.GetStatus().SessionsClosed);
        Assert.Equal(VpnPacketResult.DroppedSessionClosed, await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, "late"u8)));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));

        // At exactly the timeout a session is not yet idle; a declaration also refreshes it.
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(0, await core.ReapIdleSessionsAsync());
        time.Advance(TimeSpan.FromSeconds(30));
        core.DeclareClientAddresses(bobSession, AddressFamily.InterNetwork, [VpnTestKit.BobV4]);
        time.Advance(TimeSpan.FromSeconds(100));
        Assert.Equal(0, await core.ReapIdleSessionsAsync());
        time.Advance(TimeSpan.FromSeconds(21));
        Assert.Equal(1, await core.ReapIdleSessionsAsync());
        Assert.False(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.IdleTimeout }, bobSink.Closes.ToArray());
        Assert.Equal(0, await core.ReapIdleSessionsAsync());
        Assert.Equal(VpnPacketResult.DroppedSessionClosed, await core.HandleClientPacketAsync(bobSession, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "late"u8)));
        Assert.Equal(2UL, core.GetStatus().DroppedSessionClosed);
        Assert.Equal(2UL, core.GetStatus().SessionsClosed);
        Assert.Equal(0, core.GetUsers().Single(u => u.Name == "alice").Sessions);
        Assert.Equal(0, core.GetUsers().Single(u => u.Name == "bob").Sessions);
    }

    [Fact]
    public async Task IdleTimeout_InfiniteDisablesReaping_AndReaperLoopHonoursCancellation()
    {
        var time = new ManualTimeProvider();
        var policy = new VpnGatewayPolicy { IdleTimeout = Timeout.InfiniteTimeSpan };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice], time: time);
        var sink = new RecordingSink();
        VpnGatewaySession session = core.AdmitSession(alice, sink);
        time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0, await core.ReapIdleSessionsAsync());
        Assert.True(session.IsOpen);
        await core.RunIdleReaperAsync(TimeSpan.FromSeconds(1));
        Assert.True(session.IsOpen);

        var finite = new VpnGatewayPolicy { IdleTimeout = TimeSpan.FromSeconds(30) };
        VpnGatewayCore timed = VpnTestKit.CreateCore(finite, [alice]);
        using var cts = new CancellationTokenSource();
        Task loop = timed.RunIdleReaperAsync(TimeSpan.FromMilliseconds(5), cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => timed.RunIdleReaperAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task CloseSession_IsIdempotent_SwallowsSinkCloseFailures_AndDisposeClosesTheRest()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob]);
        var aliceSink = new RecordingSink { CloseFailure = new IOException("close failed") };
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.GatewayDest, 2, "x"u8));

        await core.CloseSessionAsync(aliceSession);
        Assert.False(aliceSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.ClientClosed }, aliceSink.Closes.ToArray());
        Assert.Equal(1, core.GetStatus().ActiveSessions);
        Assert.Equal(1UL, core.GetStatus().SessionsClosed);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));

        await core.CloseSessionAsync(aliceSession);
        Assert.Single(aliceSink.Closes);
        Assert.Equal(1UL, core.GetStatus().SessionsClosed);

        await core.DisposeAsync();
        Assert.False(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.GatewayStopped }, bobSink.Closes.ToArray());
        Assert.Equal(2UL, core.GetStatus().SessionsClosed);
        Assert.Equal(0, core.GetStatus().ActiveSessions);

        await core.DisposeAsync();
        Assert.Single(bobSink.Closes);
        Assert.Equal(0, aliceSink.Closes.Count(r => r == VpnSessionCloseReason.GatewayStopped));
        Assert.Throws<ObjectDisposedException>(() => core.AdmitSession(alice, new RecordingSink()));
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => core.CloseSessionAsync(null!).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => core.ReloadPeersAsync(core.Directory).AsTask());
    }

    [Fact]
    public async Task SinkSendFailures_AreCountedWithoutCreditingDelivery_AndRecoverOnNextPacket()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob]);
        var aliceSink = new RecordingSink { SendFailure = new IOException("send failed") };
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        await core.HandleClientPacketAsync(bobSession, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 1, VpnTestKit.AliceV4, 2, "reg-bob"u8));
        await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.BobV4, 2, "reg-alice"u8));

        byte[] failed = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 1, VpnTestKit.AliceV4, 2, "fail"u8);
        Assert.Equal(VpnPacketResult.SendFailed, await core.HandleClientPacketAsync(bobSession, failed));
        Assert.Empty(aliceSink.Packets);
        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(1UL, status.SendFailures);
        Assert.Equal(1UL, status.PacketsToClients);
        Assert.Equal((ulong)0, core.GetUsers().Single(u => u.Name == "alice").BytesToClient);

        aliceSink.SendFailure = null;
        byte[] delivered = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 1, VpnTestKit.AliceV4, 2, "ok"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, delivered));
        Assert.Equal(delivered, Assert.Single(aliceSink.Packets));
        status = core.GetStatus();
        Assert.Equal(1UL, status.SendFailures);
        Assert.Equal(2UL, status.PacketsToClients);
        Assert.Equal((ulong)delivered.Length, core.GetUsers().Single(u => u.Name == "alice").BytesToClient);
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
    }

    [Fact]
    public async Task MalformedAndOversizedPackets_AreCountedAndDoNotClaimSources()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true, MaxPacketBytes = 120 };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnGatewayCore core = VpnTestKit.CreateCore(policy, [alice, bob]);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);

        byte[] oversized = new byte[121];
        Assert.Equal(VpnPacketResult.DroppedOversized, await core.HandleClientPacketAsync(aliceSession, oversized));
        Assert.Equal(VpnPacketResult.DroppedMalformed, await core.HandleClientPacketAsync(aliceSession, new byte[20]));
        Assert.Equal(VpnPacketResult.DroppedMalformed, await core.HandleClientPacketAsync(aliceSession, ReadOnlyMemory<byte>.Empty));
        Assert.Equal(VpnPacketResult.DroppedMalformed, await core.HandleClientPacketAsync(aliceSession, new byte[19]));
        Assert.Equal(VpnPacketResult.DroppedMalformed, await core.HandleClientPacketAsync(aliceSession, new byte[] { 0x45, 0, 0 }));
        Assert.False(await core.DeliverFromGatewayAsync(new byte[20]));
        VpnGatewayStatus status = core.GetStatus();
        Assert.Equal(1UL, status.DroppedOversized);
        Assert.Equal(4UL, status.DroppedMalformed);
        Assert.Equal(0UL, status.PacketsFromClients);
        Assert.Equal(0UL, status.PacketsToClients);
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));

        // Register Bob, then Alice, then Bob again; a full-size (120 byte) packet still passes.
        byte[] bobReg = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "reg-bob"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(bobSession, bobReg));
        Assert.Empty(aliceSink.Packets);
        byte[] aliceReg = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, "reg-alice"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(aliceSession, aliceReg));
        Assert.Equal(aliceReg, Assert.Single(bobSink.Packets));
        byte[] bobAgain = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "reg-bob-2"u8);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobAgain));
        Assert.Equal(bobAgain, Assert.Single(aliceSink.Packets));
        byte[] boundary = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, new byte[92]);
        Assert.Equal(120, boundary.Length);
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(aliceSession, boundary));
        byte[] aboveBoundary = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, new byte[93]);
        Assert.Equal(121, aboveBoundary.Length);
        Assert.Equal(VpnPacketResult.DroppedOversized, await core.HandleClientPacketAsync(aliceSession, aboveBoundary));
        status = core.GetStatus();
        Assert.Equal(2UL, status.DroppedOversized);
        Assert.Equal(4UL, status.PacketsFromClients);
        Assert.Equal((ulong)(bobReg.Length + aliceReg.Length + bobAgain.Length + boundary.Length), status.BytesFromClients);
        Assert.Equal(3UL, status.PacketsToClients);
    }
}

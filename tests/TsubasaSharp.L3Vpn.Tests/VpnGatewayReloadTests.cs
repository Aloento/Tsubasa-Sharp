using TsubasaSharp.Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class VpnGatewayReloadTests
{
    [Fact]
    public async Task Reload_AppliesDiff_KeepsUnchangedSessions_ClosesChangedAndRemoved()
    {
        var time = new ManualTimeProvider();
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnPeerDirectory initial = VpnPeerDirectory.Create([alice, bob], streamsEnabled: true);
        var core = new VpnGatewayCore(policy, initial, timeProvider: time);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);

        // Register both; Bob's first packet is dropped because nobody owns Alice's address yet.
        byte[] bobFirst = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "bob-first"u8);
        byte[] aliceFirst = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.BobV4, 40000, "alice-first"u8);
        byte[] bobSecond = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "bob-second"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(bobSession, bobFirst));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(aliceSession, aliceFirst));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobSecond));
        var before = core.GetUsers().ToDictionary(u => u.Name);
        Assert.Equal((ulong)(bobFirst.Length + bobSecond.Length), before["bob"].BytesFromClient);
        Assert.Equal((ulong)aliceFirst.Length, before["bob"].BytesToClient);
        Assert.Equal((ulong)aliceFirst.Length, before["alice"].BytesFromClient);
        Assert.Equal((ulong)bobSecond.Length, before["alice"].BytesToClient);

        VpnPeer bobChanged = VpnTestKit.Peer("bob", 2, "10.9.1.0/24");
        VpnPeer carol = VpnTestKit.Peer("carol", 3, "10.9.0.4/32");
        VpnPeerDirectory next = initial.WithPeers([alice, bobChanged, carol]);
        time.Advance(TimeSpan.FromSeconds(5));
        VpnReloadResult result = await core.ReloadPeersAsync(next);
        Assert.Equal(new[] { "carol" }, result.Added);
        Assert.Equal(new[] { "bob" }, result.Changed);
        Assert.Empty(result.Removed);
        Assert.Equal(1, result.SessionsClosed);
        Assert.Empty(result.Final);
        Assert.Same(next, core.Directory);
        Assert.True(aliceSession.IsOpen);
        Assert.False(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerChanged }, bobSink.Closes.ToArray());
        Assert.Empty(aliceSink.Closes);

        var after = core.GetUsers().ToDictionary(u => u.Name);
        Assert.Equal(before["alice"], after["alice"]);
        Assert.Equal(before["bob"].BytesFromClient, after["bob"].BytesFromClient);
        Assert.Equal(before["bob"].BytesToClient, after["bob"].BytesToClient);
        Assert.Equal(before["bob"].Since, after["bob"].Since);
        Assert.Equal(0, after["bob"].Sessions);
        Assert.Equal(0, after["carol"].Sessions);
        Assert.Equal(time.GetUtcNow(), after["carol"].Since);
        Assert.Equal(1, after["alice"].Sessions);
        Assert.Equal(new[] { "alice", "bob", "carol" }, core.GetUsers().Select(u => u.Name).ToArray());
        Assert.Equal(1UL, core.GetStatus().PeerReloads);
        Assert.Equal(1, core.GetStatus().ActiveSessions);

        // Bob's routes are gone; Alice's route survives the reload.
        Assert.False(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.BobV4)));
        Assert.True(await core.DeliverFromGatewayAsync(VpnTestKit.Reply(VpnTestKit.AliceV4)));
        Assert.Equal(2, aliceSink.Packets.Count);
        Assert.Equal(VpnTestKit.Reply(VpnTestKit.AliceV4), aliceSink.Packets[^1]);

        // Bob's old credential object is no longer accepted; the same key bytes now authenticate a new credential.
        VpnGatewayAdmissionException denied = Assert.Throws<VpnGatewayAdmissionException>(() => core.AdmitSession(bob, new RecordingSink()));
        Assert.Equal(VpnAdmissionFailure.NotAuthorized, denied.Failure);
        Assert.True(core.Directory.TryAuthenticate(VpnTestKit.Key(2), out VpnPeer? newBob));
        Assert.Same(bobChanged, newBob);
        var newBobSink = new RecordingSink();
        VpnGatewaySession replacement = core.AdmitSession(newBob!, newBobSink);
        Assert.True(replacement.IsOpen);
        Assert.Equal("bob", replacement.UserName);
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "bob").Sessions);
        Assert.Equal(before["bob"].Since, core.GetUsers().Single(u => u.Name == "bob").Since);
        Assert.Equal(VpnPacketResult.DroppedSourceNotAllowed, await core.HandleClientPacketAsync(replacement, L3VpnTestPackets.Udp(VpnTestKit.BobV4, 40000, VpnTestKit.AliceV4, 5353, "old-source"u8)));

        // Removing Bob and Carol reports their final counters and closes the session that is still open.
        VpnReloadResult second = await core.ReloadPeersAsync(next.WithPeers([alice]));
        Assert.Empty(second.Added);
        Assert.Empty(second.Changed);
        Assert.Equal(new[] { "bob", "carol" }, second.Removed);
        Assert.Equal(1, second.SessionsClosed);
        Assert.Equal(new[] { "bob", "carol" }, second.Final.Select(f => f.Name).ToArray());
        Assert.Equal(before["bob"].BytesFromClient, second.Final.Single(f => f.Name == "bob").BytesFromClient);
        Assert.Equal(before["bob"].BytesToClient, second.Final.Single(f => f.Name == "bob").BytesToClient);
        Assert.Equal(0UL, second.Final.Single(f => f.Name == "carol").BytesFromClient);
        Assert.Equal(0UL, second.Final.Single(f => f.Name == "carol").BytesToClient);
        Assert.False(replacement.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerRemoved }, newBobSink.Closes.ToArray());
        Assert.True(aliceSession.IsOpen);
        Assert.Equal(new[] { "alice" }, core.GetUsers().Select(u => u.Name).ToArray());
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "alice").Sessions);
        Assert.Equal(2UL, core.GetStatus().PeerReloads);
        Assert.Equal(1, core.GetStatus().ActiveSessions);
    }

    [Fact]
    public async Task Reload_RefusalAndRename_CloseSessionsAndReportFinalCounters()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnPeerDirectory initial = VpnPeerDirectory.Create([alice, bob], streamsEnabled: true);
        var core = new VpnGatewayCore(policy, initial);
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        byte[] aliceOut = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.GatewayDest, 2, "x"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, aliceOut));

        VpnPeer aliceRefused = new("alice", VpnTestKit.Key(1), [VpnTestKit.Prefix("10.9.0.2/32")], refuseReason: "left the team");
        VpnReloadResult refused = await core.ReloadPeersAsync(initial.WithPeers([aliceRefused, bob]));
        Assert.Empty(refused.Added);
        Assert.Equal(new[] { "alice" }, refused.Changed);
        Assert.Empty(refused.Removed);
        Assert.Equal(1, refused.SessionsClosed);
        Assert.False(aliceSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerRefused }, aliceSink.Closes.ToArray());
        Assert.True(bobSession.IsOpen);
        Assert.Empty(bobSink.Closes);
        Assert.True(core.Directory.TryAuthenticate(VpnTestKit.Key(1), out VpnPeer? refusedCredential));
        Assert.True(refusedCredential!.IsRefused);
        VpnGatewayAdmissionException denied = Assert.Throws<VpnGatewayAdmissionException>(() => core.AdmitSession(refusedCredential, new RecordingSink()));
        Assert.Equal(VpnAdmissionFailure.Refused, denied.Failure);
        // A refused key still reserves its prefixes.
        Assert.False(core.Directory.MayHoldAddress(bob, VpnTestKit.AliceV4));

        var dave = VpnTestKit.Peer("dave", 1, "10.9.0.2/32");
        VpnReloadResult renamed = await core.ReloadPeersAsync(initial.WithPeers([bob, dave]));
        Assert.Equal(new[] { "dave" }, renamed.Added);
        Assert.Empty(renamed.Changed);
        Assert.Equal(new[] { "alice" }, renamed.Removed);
        Assert.Equal(0, renamed.SessionsClosed);
        VpnFinalUserStat aliceFinal = Assert.Single(renamed.Final);
        Assert.Equal("alice", aliceFinal.Name);
        Assert.Equal((ulong)aliceOut.Length, aliceFinal.BytesFromClient);
        Assert.Equal(0UL, aliceFinal.BytesToClient);
        Assert.Equal(new[] { "bob", "dave" }, core.GetUsers().Select(u => u.Name).ToArray());
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "bob").Sessions);
        Assert.Equal(0, core.GetUsers().Single(u => u.Name == "dave").Sessions);

        VpnGatewaySession daveSession = core.AdmitSession(dave, new RecordingSink());
        Assert.True(daveSession.IsOpen);
        Assert.Equal("dave", daveSession.UserName);
        Assert.True(bobSession.IsOpen);
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "bob").Sessions);
        Assert.Equal(2, core.GetStatus().ActiveSessions);
    }

    [Fact]
    public async Task Reload_RejectsChangedSharedKeyAndStreamSetting_Atomically()
    {
        var policy = new VpnGatewayPolicy { EnableClientToClient = true };
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeerDirectory initial = VpnPeerDirectory.Create([alice], VpnTestKit.Key(50), true);
        var core = new VpnGatewayCore(policy, initial);
        var aliceSink = new RecordingSink();
        var sharedSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession sharedSession = core.AdmitSession(VpnTestKit.Credential(core, 50), sharedSink);
        await core.HandleClientPacketAsync(aliceSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.GatewayDest, 2, "x"u8));
        VpnUserStat aliceBefore = core.GetUsers().Single(u => u.Name == "alice");
        VpnGatewayStatus statusBefore = core.GetStatus();
        Assert.Equal(2, statusBefore.ActiveSessions);
        Assert.Equal(0UL, statusBefore.PeerReloads);

        await Assert.ThrowsAsync<VpnPeerReloadException>(() => core.ReloadPeersAsync(VpnPeerDirectory.Create([alice], VpnTestKit.Key(51), true)).AsTask());
        Assert.Same(initial, core.Directory);
        Assert.True(aliceSession.IsOpen);
        Assert.True(sharedSession.IsOpen);
        Assert.Equal(0UL, core.GetStatus().PeerReloads);
        Assert.Equal(statusBefore.ActiveSessions, core.GetStatus().ActiveSessions);
        Assert.Empty(aliceSink.Closes);
        Assert.Empty(sharedSink.Closes);

        await Assert.ThrowsAsync<VpnPeerReloadException>(() => core.ReloadPeersAsync(VpnPeerDirectory.Create([alice], streamsEnabled: true)).AsTask());
        await Assert.ThrowsAsync<VpnPeerReloadException>(() => core.ReloadPeersAsync(VpnPeerDirectory.Create([new VpnPeer("bob", VpnTestKit.Key(2), [VpnTestKit.Prefix("10.9.0.3/32")])], VpnTestKit.Key(50), false)).AsTask());
        await Assert.ThrowsAsync<ArgumentNullException>(() => core.ReloadPeersAsync(null!).AsTask());
        Assert.Same(initial, core.Directory);
        Assert.True(aliceSession.IsOpen);
        Assert.True(sharedSession.IsOpen);
        Assert.Equal(0UL, core.GetStatus().PeerReloads);

        // An equal-but-not-identical replacement directory is accepted; unchanged sessions survive.
        VpnPeerDirectory next = initial.WithPeers([
            new VpnPeer("alice", VpnTestKit.Key(1), [VpnTestKit.Prefix("10.9.0.2/32")]),
            new VpnPeer("bob", VpnTestKit.Key(2), [VpnTestKit.Prefix("10.9.0.3/32")]),
        ]);
        VpnReloadResult result = await core.ReloadPeersAsync(next);
        Assert.Equal(new[] { "bob" }, result.Added);
        Assert.Empty(result.Changed);
        Assert.Empty(result.Removed);
        Assert.Equal(0, result.SessionsClosed);
        Assert.Empty(result.Final);
        Assert.Same(next, core.Directory);
        Assert.True(aliceSession.IsOpen);
        Assert.True(sharedSession.IsOpen);
        Assert.Equal(1UL, core.GetStatus().PeerReloads);
        Assert.Equal(aliceBefore, core.GetUsers().Single(u => u.Name == "alice"));
        Assert.Equal(2, core.GetStatus().ActiveSessions);
        Assert.True(core.Directory.TryAuthenticate(VpnTestKit.Key(50), out _));
        VpnGatewaySession bobSession = core.AdmitSession(VpnTestKit.Credential(core, 2), new RecordingSink());
        Assert.True(bobSession.IsOpen);
    }
}

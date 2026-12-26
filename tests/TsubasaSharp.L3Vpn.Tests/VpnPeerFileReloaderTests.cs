using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Crypto;
using TsubasaSharp.Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class VpnPeerFileReloaderTests
{
    private const string Quote = "\"";
    private static byte[] ExpectedKey(string password) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("test-derivation:" + password));

    private sealed class CountingDerivation
    {
        private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);

        public int Calls(string password) => _calls.TryGetValue(password, out int calls) ? calls : 0;

        public int Total => _calls.Values.Sum();

        public byte[] Derive(string password)
        {
            lock (_calls)
            {
                _calls[password] = Calls(password) + 1;
                return ExpectedKey(password);
            }
        }
    }

    private static VpnGatewayCore NewCore() =>
        new(new VpnGatewayPolicy { EnableClientToClient = true }, VpnPeerDirectory.Create([VpnTestKit.Peer("bootstrap", 98, "10.99.0.1/32")]));

    [Fact]
    public async Task Reloader_DerivesLazily_ReplacesCurrentCache_AndRollsBackInvalidFiles()
    {
        using var folder = new TempPeersFolder();
        string path = folder.PathOf("peers.conf");
        var derive = new CountingDerivation();
        var core = NewCore();
        var reloader = new VpnPeerFileReloader(path, core, derive.Derive);
        Assert.Equal(path, reloader.FilePath);

        string first = $$"""
        [alice]
        password = {{Quote}}alice-pw{{Quote}}
        ips = ["10.9.0.2"]

        [bob]
        password = {{Quote}}bob-pw{{Quote}}
        ips = ["10.9.0.3"]

        [browser]
        password = {{Quote}}browser-pw{{Quote}}
        ips = "none"
        """;
        folder.Write("peers.conf", first);
        VpnReloadResult loaded = await reloader.ReloadAsync();
        Assert.Equal(new[] { "alice", "bob", "browser" }, loaded.Added);
        Assert.Empty(loaded.Changed);
        Assert.Equal(new[] { "bootstrap" }, loaded.Removed);
        Assert.Equal(0, loaded.SessionsClosed);
        VpnFinalUserStat bootstrapFinal = Assert.Single(loaded.Final);
        Assert.Equal("bootstrap", bootstrapFinal.Name);
        Assert.Equal(0UL, bootstrapFinal.BytesFromClient);
        Assert.Equal(0UL, bootstrapFinal.BytesToClient);
        Assert.Equal(1, derive.Calls("alice-pw"));
        Assert.Equal(1, derive.Calls("bob-pw"));
        Assert.Equal(1, derive.Calls("browser-pw"));
        Assert.Equal(3, derive.Total);
        Assert.Equal(1, reloader.ReloadsSucceeded);
        Assert.Equal(0, reloader.ReloadsRejected);
        Assert.Equal(1UL, core.GetStatus().PeerReloads);

        VpnPeerDirectory loadedDirectory = core.Directory;
        Assert.Equal(3, loadedDirectory.Peers.Count);
        Assert.False(loadedDirectory.HasSharedKey);
        Assert.True(core.Directory.TryAuthenticate(ExpectedKey("alice-pw"), out VpnPeer? alice));
        Assert.Equal("alice", alice!.Name);
        Assert.Equal(new[] { "10.9.0.2/32" }, alice.AllowedInnerPrefixes.Select(p => p.ToString()).ToArray());
        Assert.True(core.Directory.TryAuthenticate(ExpectedKey("bob-pw"), out VpnPeer? bob));
        Assert.Equal("bob", bob!.Name);
        Assert.True(core.Directory.TryAuthenticate(ExpectedKey("browser-pw"), out VpnPeer? browser));
        Assert.True(browser!.StreamsOnly);
        Assert.False(core.Directory.TryAuthenticate(VpnTestKit.Key(98), out _));
        Assert.Equal(3, core.GetStatus().Keys);
        Assert.Equal(new[] { "alice", "bob", "browser" }, core.GetUsers().Select(u => u.Name).ToArray());

        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        var browserSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob, bobSink);
        VpnGatewaySession browserSession = core.AdmitSession(browser, browserSink);
        Assert.Equal(VpnPacketResult.DroppedStreamsOnlyClient, await core.HandleClientPacketAsync(browserSession, L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1, VpnTestKit.GatewayDest, 2, "streams"u8)));
        byte[] alicePacket = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 5353, VpnTestKit.GatewayDest, 53, "hello"u8);
        byte[] bobPacket = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 5353, VpnTestKit.AliceV4, 5353, "hi alice"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, alicePacket));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobPacket));
        Assert.Single(aliceSink.Packets);
        Assert.Equal(bobPacket, aliceSink.Packets[0]);

        // Re-reading an unchanged file keeps every session and does not derive the passwords again.
        VpnReloadResult again = await reloader.ReloadAsync();
        Assert.Empty(again.Added);
        Assert.Empty(again.Changed);
        Assert.Empty(again.Removed);
        Assert.Equal(0, again.SessionsClosed);
        Assert.Empty(again.Final);
        Assert.Equal(3, derive.Total);
        Assert.True(aliceSession.IsOpen);
        Assert.True(bobSession.IsOpen);
        Assert.True(browserSession.IsOpen);
        Assert.Empty(aliceSink.Closes);
        Assert.Empty(bobSink.Closes);
        Assert.Empty(browserSink.Closes);
        Assert.Equal(3, core.Directory.Peers.Count);
        Assert.Equal(2, reloader.ReloadsSucceeded);
        Assert.Equal(2UL, core.GetStatus().PeerReloads);

        // A new password for Alice closes only Alice's session.
        folder.Write("peers.conf", first.Replace("alice-pw", "alice-pw2", StringComparison.Ordinal));
        VpnReloadResult changed = await reloader.ReloadAsync();
        Assert.Empty(changed.Added);
        Assert.Equal(new[] { "alice" }, changed.Changed);
        Assert.Empty(changed.Removed);
        Assert.Equal(1, changed.SessionsClosed);
        Assert.Empty(changed.Final);
        Assert.False(aliceSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerChanged }, aliceSink.Closes.ToArray());
        Assert.True(bobSession.IsOpen);
        Assert.True(browserSession.IsOpen);
        Assert.Equal(1, derive.Calls("alice-pw2"));
        Assert.Equal(1, derive.Calls("alice-pw"));
        Assert.Equal(1, derive.Calls("bob-pw"));
        Assert.Equal(1, derive.Calls("browser-pw"));
        Assert.Equal(4, derive.Total);
        Assert.False(core.Directory.TryAuthenticate(ExpectedKey("alice-pw"), out _));
        Assert.True(core.Directory.TryAuthenticate(ExpectedKey("alice-pw2"), out VpnPeer? aliceAfterChange));
        Assert.Equal("alice", aliceAfterChange!.Name);
        Assert.Equal(0, core.GetUsers().Single(u => u.Name == "alice").Sessions);
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "bob").Sessions);
        Assert.Equal(1, core.GetUsers().Single(u => u.Name == "browser").Sessions);

        // Going back to the earlier password derives it again: only the current file's keys are cached.
        folder.Write("peers.conf", first);
        VpnReloadResult reverted = await reloader.ReloadAsync();
        Assert.Empty(reverted.Added);
        Assert.Equal(new[] { "alice" }, reverted.Changed);
        Assert.Empty(reverted.Removed);
        Assert.Equal(0, reverted.SessionsClosed);
        Assert.Equal(2, derive.Calls("alice-pw"));
        Assert.Equal(1, derive.Calls("alice-pw2"));
        Assert.Equal(1, derive.Calls("bob-pw"));
        Assert.Equal(1, derive.Calls("browser-pw"));
        Assert.Equal(5, derive.Total);
        Assert.True(core.Directory.TryAuthenticate(ExpectedKey("alice-pw"), out VpnPeer? aliceRestored));
        Assert.Equal("alice", aliceRestored!.Name);
        Assert.Equal(4, reloader.ReloadsSucceeded);

        // An invalid file changes nothing and counts as rejected.
        VpnPeerDirectory beforeInvalid = core.Directory;
        folder.Write("peers.conf", "[alice]\npassword = \"alice-pw\"\nips = [\"10.9.0.3/24\"]\n");
        VpnPeerReloadException invalid = await Assert.ThrowsAsync<VpnPeerReloadException>(() => reloader.ReloadAsync().AsTask());
        Assert.Contains("did you mean 10.9.0.0/24?", invalid.Message);
        Assert.Equal(1, reloader.ReloadsRejected);
        Assert.Equal(4, reloader.ReloadsSucceeded);
        Assert.Same(beforeInvalid, core.Directory);
        Assert.Equal(5, derive.Total);
        Assert.True(bobSession.IsOpen);
        Assert.True(browserSession.IsOpen);
        Assert.Equal(4UL, core.GetStatus().PeerReloads);

        // Removing Bob closes his session and reports his final counters.
        string withoutBob = $$"""
        [alice]
        password = {{Quote}}alice-pw{{Quote}}
        ips = ["10.9.0.2"]

        [browser]
        password = {{Quote}}browser-pw{{Quote}}
        ips = "none"
        """;
        folder.Write("peers.conf", withoutBob);
        VpnReloadResult removed = await reloader.ReloadAsync();
        Assert.Empty(removed.Added);
        Assert.Empty(removed.Changed);
        Assert.Equal(new[] { "bob" }, removed.Removed);
        Assert.Equal(1, removed.SessionsClosed);
        Assert.False(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerRemoved }, bobSink.Closes.ToArray());
        VpnFinalUserStat bobFinal = Assert.Single(removed.Final);
        Assert.Equal("bob", bobFinal.Name);
        Assert.Equal((ulong)bobPacket.Length, bobFinal.BytesFromClient);
        Assert.Equal(0UL, bobFinal.BytesToClient);
        Assert.True(browserSession.IsOpen);
        Assert.Equal(new[] { "alice", "browser" }, core.GetUsers().Select(u => u.Name).ToArray());
        Assert.Equal(1, reloader.ReloadsRejected);
        Assert.Equal(5, reloader.ReloadsSucceeded);
        Assert.Equal(5UL, core.GetStatus().PeerReloads);
    }

    [Fact]
    public async Task Reloader_InvalidFiles_LeaveGatewayStateAndSessionsUntouched()
    {
        using var folder = new TempPeersFolder();
        string path = folder.PathOf("peers.conf");
        string valid = $$"""
        [alice]
        password = {{Quote}}alice-pw{{Quote}}
        ips = ["10.9.0.2"]

        [bob]
        password = {{Quote}}bob-pw{{Quote}}
        ips = ["10.9.0.3"]
        """;
        folder.Write("peers.conf", valid);
        var derive = new CountingDerivation();
        var core = NewCore();
        var reloader = new VpnPeerFileReloader(path, core, derive.Derive);
        VpnReloadResult initial = await reloader.ReloadAsync();
        Assert.Equal(new[] { "alice", "bob" }, initial.Added);
        Assert.Equal(new[] { "bootstrap" }, initial.Removed);
        Assert.True(core.Directory.TryAuthenticate(ExpectedKey("alice-pw"), out VpnPeer? alice));
        Assert.True(core.Directory.TryAuthenticate(ExpectedKey("bob-pw"), out VpnPeer? bob));
        var aliceSink = new RecordingSink();
        var bobSink = new RecordingSink();
        VpnGatewaySession aliceSession = core.AdmitSession(alice!, aliceSink);
        VpnGatewaySession bobSession = core.AdmitSession(bob!, bobSink);
        byte[] alicePacket = L3VpnTestPackets.Udp(VpnTestKit.AliceV4, 1000, VpnTestKit.GatewayDest, 53, "payload"u8);
        byte[] bobPacket = L3VpnTestPackets.Udp(VpnTestKit.BobV4, 1000, VpnTestKit.AliceV4, 53, "payload2"u8);
        Assert.Equal(VpnPacketResult.DroppedGatewayDisabled, await core.HandleClientPacketAsync(aliceSession, alicePacket));
        Assert.Equal(VpnPacketResult.DeliveredToClient, await core.HandleClientPacketAsync(bobSession, bobPacket));

        VpnPeerDirectory directoryBefore = core.Directory;
        VpnGatewayStatus statusBefore = core.GetStatus();
        VpnUserStat[] usersBefore = core.GetUsers().ToArray();
        long succeededBefore = reloader.ReloadsSucceeded;
        long rejected = reloader.ReloadsRejected;

        (string Content, string? Fragment)[] invalidFiles =
        [
            ("[alice]\npassword = \"alice-pw\"\nips = [\"10.9.0.3/24\"]\n", "did you mean 10.9.0.0/24?"),
            ("[alice]\npassword = \"ZZ-UNIQUE-SECRET-77\"\nips = [\"10.9.0.2\"]\n\n[bob]\npassword = \"ZZ-UNIQUE-SECRET-77\"\nips = [\"10.9.0.3\"]\n", null),
            ("[alice]\npassword = \"alice-pw\"\nips = [\"10.9.0.0/24\"]\n\n[bob]\npassword = \"bob-pw\"\nips = [\"10.9.0.3\"]\n", null),
            ("[alice]\npassword = \"alice-pw\"\nips = [\"10.9.0.2\"]\n\n[bob]\npassword = \"bob-pw\"\nips = [\"10.9.0.3\"]\n\n[bob]\nips = \"10.9.0.3\"\n", "duplicate key 'ips' in [bob]"),
            ("[alice]\npassword = \"bad\\q\"\nips = [\"10.9.0.2\"]\n", "invalid escape in quoted string"),
            ("[alice]\npassword = \"alice-pw\"\n", "has no ips: give the inner addresses"),
            ("[alice]\npassword = \"alice-pw\"\nips = [\"10.9.0.2\"]\n[bob]\npassword = \"bob-pw\"\nips = [\"none\", \"10.9.0.3\"]\n", "\"none\" stands alone"),
        ];
        foreach ((string content, string? fragment) in invalidFiles)
        {
            folder.Write("peers.conf", content);
            VpnPeerReloadException exception = await Assert.ThrowsAsync<VpnPeerReloadException>(() => reloader.ReloadAsync().AsTask());
            rejected++;
            if (fragment is null) Assert.NotEmpty(exception.Message);
            else Assert.Contains(fragment, exception.Message);
            Assert.DoesNotContain("ZZ-UNIQUE-SECRET-77", exception.Message);
            Assert.DoesNotContain("alice-pw", exception.Message);
            Assert.DoesNotContain("bob-pw", exception.Message);
            Assert.StartsWith(path + ": ", exception.Message);
            Assert.Equal(rejected, reloader.ReloadsRejected);
            Assert.Equal(succeededBefore, reloader.ReloadsSucceeded);
            Assert.Same(directoryBefore, core.Directory);
            Assert.Equal(statusBefore, core.GetStatus());
            Assert.Equal(usersBefore, core.GetUsers().ToArray());
            Assert.True(aliceSession.IsOpen);
            Assert.True(bobSession.IsOpen);
            Assert.Empty(aliceSink.Closes);
            Assert.Empty(bobSink.Closes);
        }

        // Invalid UTF-8 is rejected before parsing or deriving anything.
        folder.WriteBytes("peers.conf", [.. Encoding.UTF8.GetBytes("[alice]\npassword = \"alice-pw\""), 0xFF, .. Encoding.UTF8.GetBytes("\nips = \"10.9.0.2\"\n")]);
        VpnPeerReloadException badUtf8 = await Assert.ThrowsAsync<VpnPeerReloadException>(() => reloader.ReloadAsync().AsTask());
        Assert.Contains("not valid UTF-8", badUtf8.Message);
        rejected++;

        // A missing file surfaces as the usual I/O error but still counts as a rejected reload.
        File.Delete(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => reloader.ReloadAsync().AsTask());
        rejected++;

        // A file over the size limit is rejected without being read into the peer set.
        folder.WriteBytes("peers.conf", new byte[VpnPeerFileParser.MaxFileBytes + 1]);
        VpnPeerReloadException tooBig = await Assert.ThrowsAsync<VpnPeerReloadException>(() => reloader.ReloadAsync().AsTask());
        Assert.Contains("larger than", tooBig.Message);
        rejected++;

        Assert.Equal(rejected, reloader.ReloadsRejected);
        Assert.Equal(succeededBefore, reloader.ReloadsSucceeded);
        Assert.Same(directoryBefore, core.Directory);
        Assert.Equal(statusBefore, core.GetStatus());
        Assert.Equal(usersBefore, core.GetUsers().ToArray());
        Assert.True(aliceSession.IsOpen);
        Assert.True(bobSession.IsOpen);
        Assert.Empty(aliceSink.Closes);
        Assert.Empty(bobSink.Closes);
        Assert.Equal(1, derive.Calls("alice-pw"));
        Assert.Equal(1, derive.Calls("ZZ-UNIQUE-SECRET-77"));

        // Once the file is valid again the reload applies and rolls over only what changed.
        folder.Write("peers.conf", valid.Replace("10.9.0.3", "10.9.1.3", StringComparison.Ordinal));
        VpnReloadResult changed = await reloader.ReloadAsync();
        Assert.Empty(changed.Added);
        Assert.Equal(new[] { "bob" }, changed.Changed);
        Assert.Empty(changed.Removed);
        Assert.Equal(1, changed.SessionsClosed);
        Assert.False(bobSession.IsOpen);
        Assert.Equal(new[] { VpnSessionCloseReason.PeerChanged }, bobSink.Closes.ToArray());
        Assert.True(aliceSession.IsOpen);
        Assert.Equal(2, reloader.ReloadsSucceeded);
        Assert.Equal(rejected, reloader.ReloadsRejected);
        Assert.Equal(2UL, core.GetStatus().PeerReloads);
        Assert.Equal(1, derive.Calls("alice-pw"));
        Assert.Equal(1, derive.Calls("bob-pw"));
        Assert.Equal(1, derive.Calls("ZZ-UNIQUE-SECRET-77"));
    }

    [Fact]
    public async Task Reloader_UsesArgon2idPasswordDerivationByDefault()
    {
        using var folder = new TempPeersFolder();
        string path = folder.Write("peers.conf", "[alice]\npassword = \"correct horse battery staple\"\nips = \"10.9.0.2\"\n");
        var core = NewCore();
        var reloader = new VpnPeerFileReloader(path, core);
        VpnReloadResult result = await reloader.ReloadAsync();
        Assert.Equal(new[] { "alice" }, result.Added);
        Assert.True(core.Directory.TryAuthenticate(PasswordKeyDerivation.DerivePsk("correct horse battery staple"), out VpnPeer? peer));
        Assert.Equal("alice", peer!.Name);
        Assert.Equal(1, reloader.ReloadsSucceeded);
    }

    [Fact]
    public void ReloadSignal_IsPosixOnly_AndRegistersOnlyWhereSupported()
    {
        Assert.Equal(!OperatingSystem.IsWindows(), VpnPeerReloadSignal.IsSupported);
        int calls = 0;
        IDisposable? registration = VpnPeerReloadSignal.TryRegister(_ =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.CompletedTask;
        });
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(registration);
        }
        else
        {
            using (registration) Assert.NotNull(registration);
        }
        Assert.Equal(0, calls);
    }
}

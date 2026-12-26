using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class VpnPeerDirectoryTests
{
    [Fact]
    public void TryAuthenticate_FindsNamedAndSharedKeys_AndRejectsWrongKeysAndLengths()
    {
        byte[] sharedKey = VpnTestKit.Key(900);
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnPeerDirectory directory = VpnPeerDirectory.Create([alice, bob], sharedKey, true);

        Assert.Equal(2, directory.Peers.Count);
        Assert.True(directory.HasSharedKey);
        Assert.Equal(3, directory.Keys.Count);
        Assert.True(directory.StreamsEnabled);

        Assert.True(directory.TryAuthenticate(alice.Psk.Span, out VpnPeer? found));
        Assert.Same(alice, found);
        Assert.True(directory.TryAuthenticate(bob.Psk.Span, out found));
        Assert.Same(bob, found);
        Assert.True(directory.TryAuthenticate(sharedKey, out found));
        Assert.Equal(string.Empty, found!.Name);
        Assert.False(found.StreamsOnly);
        Assert.False(found.IsBound);

        Assert.False(directory.TryAuthenticate(VpnTestKit.Key(77), out found));
        Assert.Null(found);
        Assert.False(directory.TryAuthenticate([], out _));
        Assert.False(directory.TryAuthenticate(VpnTestKit.Key(1).AsSpan(0, 31), out _));
        Assert.False(directory.TryAuthenticate([.. VpnTestKit.Key(1), (byte)0], out _));
        Assert.False(directory.TryAuthenticate([0, .. VpnTestKit.Key(1)], out _));

        Assert.True(directory.Accepts(alice));
        VpnPeer copy = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        Assert.True(directory.Accepts(copy));
        Assert.False(directory.Accepts(VpnTestKit.Peer("alice", 1, "10.9.0.3/32")));
        Assert.False(directory.Accepts(null));
    }

    [Fact]
    public void Create_RejectsDuplicateKeys_WithNamesButNoKeyMaterial()
    {
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 1, "10.9.0.3/32");
        ArgumentException shared = Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([alice, bob]));
        Assert.Contains("alice", shared.Message);
        Assert.Contains("bob", shared.Message);
        AssertNoKeyMaterial(shared, VpnTestKit.Key(1));

        ArgumentException withShared = Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([alice], VpnTestKit.Key(1)));
        Assert.Contains("shared", withShared.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("alice", withShared.Message);
        AssertNoKeyMaterial(withShared, VpnTestKit.Key(1));

        Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([alice], new byte[31]));
        Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([alice], new byte[33]));
        Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create(null));
        Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([alice, null!]));
    }

    [Fact]
    public void Create_ValidatesStreamsOnlyClients()
    {
        VpnPeer browser = VpnTestKit.StreamsOnly("browser", 3);
        ArgumentException noStreams = Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([browser], streamsEnabled: false));
        Assert.Contains("streams only", noStreams.Message);

        VpnPeerDirectory directory = VpnPeerDirectory.Create([browser], streamsEnabled: true);
        Assert.True(directory.TryAuthenticate(browser.Psk.Span, out VpnPeer? found));
        Assert.True(found!.StreamsOnly);
        Assert.False(found.IsBound);
        Assert.False(directory.MayHoldAddress(browser, VpnTestKit.AliceV4));
        Assert.False(directory.MayHoldAddress(browser, VpnTestKit.AliceV6));

        ArgumentException conflict = Assert.Throws<ArgumentException>(() =>
            new VpnPeer("x", VpnTestKit.Key(4), [VpnTestKit.Prefix("10.9.0.2/32")], streamsOnly: true));
        Assert.Contains("streams only", conflict.Message);
    }

    [Fact]
    public void Create_RejectsOverlappingPrefixesForDistinctNames_ButAllowsOneNameWithSeveralKeys()
    {
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.0/24");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.128/25");
        ArgumentException overlap = Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([alice, bob]));
        Assert.Contains("alice", overlap.Message);
        Assert.Contains("bob", overlap.Message);
        Assert.Contains("10.9.0.128/25", overlap.Message);

        VpnPeer aliceSecondKey = VpnTestKit.Peer("alice", 3, "10.9.0.0/24");
        VpnPeerDirectory sameName = VpnPeerDirectory.Create([alice, aliceSecondKey]);
        Assert.Equal(2, sameName.Peers.Count);
        Assert.Equal(2, sameName.ReservedPrefixes.Count);
        Assert.True(sameName.TryAuthenticate(aliceSecondKey.Psk.Span, out VpnPeer? second));
        Assert.Equal("alice", second!.Name);

        VpnPeer v6 = VpnTestKit.Peer("bob", 5, "fd00::/64");
        VpnPeerDirectory mixed = VpnPeerDirectory.Create([VpnTestKit.Peer("alice", 4, "10.9.0.0/24"), v6]);
        Assert.Equal(2, mixed.Peers.Count);

        VpnPeerDirectory adjacent = VpnPeerDirectory.Create([VpnTestKit.Peer("a", 6, "10.0.0.0/25"), VpnTestKit.Peer("b", 7, "10.0.0.128/25")]);
        Assert.Equal(2, adjacent.Peers.Count);

        VpnPeer nested6 = VpnTestKit.Peer("carol", 8, "fd00::/80");
        Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create([v6, nested6]));
    }

    [Fact]
    public void Create_SupportsMoreThan64Clients_AndEnforcesTheKeyLimit()
    {
        var peers = new VpnPeer[100];
        for (int i = 0; i < peers.Length; i++)
            peers[i] = new VpnPeer($"user{i}", VpnTestKit.Key(1000 + i), [VpnTestKit.Prefix($"10.9.0.{i}/32")]);

        VpnPeerDirectory directory = VpnPeerDirectory.Create(peers, streamsEnabled: true);
        Assert.Equal(100, directory.Peers.Count);
        Assert.Equal(100, directory.ReservedPrefixes.Count);
        for (int i = 0; i < peers.Length; i++)
        {
            Assert.True(directory.TryAuthenticate(VpnTestKit.Key(1000 + i), out VpnPeer? credential));
            Assert.Equal($"user{i}", credential!.Name);
        }
        Assert.False(directory.TryAuthenticate(VpnTestKit.Key(1100), out _));

        var max = new VpnPeer[VpnPeerDirectory.MaxKeys];
        for (int i = 0; i < max.Length; i++) max[i] = new VpnPeer($"u{i}", VpnTestKit.Key(2000 + i));
        VpnPeerDirectory full = VpnPeerDirectory.Create(max);
        Assert.Equal(VpnPeerDirectory.MaxKeys, full.Peers.Count);
        Assert.True(full.TryAuthenticate(VpnTestKit.Key(2000 + VpnPeerDirectory.MaxKeys - 1), out VpnPeer? last));
        Assert.Equal($"u{VpnPeerDirectory.MaxKeys - 1}", last!.Name);

        var over = new VpnPeer[VpnPeerDirectory.MaxKeys + 1];
        for (int i = 0; i < over.Length; i++) over[i] = new VpnPeer($"v{i}", VpnTestKit.Key(3000 + i));
        ArgumentException limit = Assert.Throws<ArgumentException>(() => VpnPeerDirectory.Create(over));
        Assert.Contains(VpnPeerDirectory.MaxKeys.ToString(), limit.Message);
    }

    [Fact]
    public void MayHoldAddress_ReservesPrefixesOfEveryKeyIncludingRefusedOnes()
    {
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.1.0/24");
        VpnPeer carol = new("carol", VpnTestKit.Key(3), [VpnTestKit.Prefix("10.9.2.0/24")], refuseReason: "left");
        VpnPeer stream = VpnTestKit.StreamsOnly("stream", 4);
        byte[] sharedKey = VpnTestKit.Key(5);
        VpnPeerDirectory directory = VpnPeerDirectory.Create([alice, bob, carol, stream], sharedKey, true);

        Assert.True(directory.MayHoldAddress(alice, VpnTestKit.AliceV4));
        Assert.False(directory.MayHoldAddress(alice, VpnTestKit.BobV4));
        Assert.False(directory.MayHoldAddress(alice, IPAddress.Parse("10.9.2.5")));
        Assert.False(directory.MayHoldAddress(alice, IPAddress.Parse("192.0.2.9")));
        Assert.True(directory.MayHoldAddress(alice, VpnTestKit.AliceV4.MapToIPv6()));

        Assert.True(directory.MayHoldAddress(bob, IPAddress.Parse("10.9.1.200")));
        Assert.False(directory.MayHoldAddress(bob, VpnTestKit.AliceV4));
        Assert.False(directory.MayHoldAddress(bob, IPAddress.Parse("10.9.2.5")));

        Assert.True(directory.TryAuthenticate(sharedKey, out VpnPeer? sharedCredential));
        Assert.True(directory.MayHoldAddress(sharedCredential!, IPAddress.Parse("192.0.2.9")));
        Assert.True(directory.MayHoldAddress(sharedCredential!, IPAddress.Parse("2001:db8::9")));
        Assert.False(directory.MayHoldAddress(sharedCredential!, VpnTestKit.AliceV4));
        Assert.False(directory.MayHoldAddress(sharedCredential!, IPAddress.Parse("10.9.1.1")));
        Assert.False(directory.MayHoldAddress(sharedCredential!, IPAddress.Parse("10.9.2.1")));

        Assert.False(directory.MayHoldAddress(stream, VpnTestKit.AliceV4));

        Assert.True(directory.TryAuthenticate(carol.Psk.Span, out VpnPeer? refused));
        Assert.Same(carol, refused);
        Assert.True(refused!.IsRefused);
        Assert.Equal("left", refused.RefuseReason);
        Assert.True(directory.MayHoldAddress(refused, IPAddress.Parse("10.9.2.5")));
        Assert.False(directory.MayHoldAddress(refused, VpnTestKit.AliceV4));

        Assert.Equal(3, directory.ReservedPrefixes.Count);
    }

    [Fact]
    public void MayHoldAddress_UnboundKeysHoldWhatNoKeyReserves_AndAnUnreservedSetIsOpen()
    {
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer guest = new("guest", VpnTestKit.Key(6));
        VpnPeerDirectory reserved = VpnPeerDirectory.Create([alice, guest], streamsEnabled: true);
        VpnPeer storedGuest = reserved.Peers.Single(p => p.Name == "guest");
        Assert.True(reserved.MayHoldAddress(storedGuest, VpnTestKit.BobV4));
        Assert.True(reserved.MayHoldAddress(storedGuest, IPAddress.Parse("192.0.2.77")));
        Assert.True(reserved.MayHoldAddress(storedGuest, IPAddress.Parse("2001:db8::77")));
        Assert.False(reserved.MayHoldAddress(storedGuest, VpnTestKit.AliceV4));

        VpnPeer only = new("only", VpnTestKit.Key(7));
        VpnPeerDirectory open = VpnPeerDirectory.Create([only], streamsEnabled: true);
        Assert.Empty(open.ReservedPrefixes);
        Assert.True(open.MayHoldAddress(open.Peers[0], VpnTestKit.AliceV4));
        Assert.True(open.MayHoldAddress(open.Peers[0], IPAddress.Parse("2001:db8::1")));
        Assert.False(open.MayHoldAddress(VpnTestKit.StreamsOnly("s", 8), VpnTestKit.AliceV4));
    }

    [Fact]
    public void WithPeers_KeepsTheSharedCredential_AndReplacesTheNamedSet()
    {
        byte[] sharedKey = VpnTestKit.Key(900);
        VpnPeer alice = VpnTestKit.Peer("alice", 1, "10.9.0.2/32");
        VpnPeer bob = VpnTestKit.Peer("bob", 2, "10.9.0.3/32");
        VpnPeerDirectory directory = VpnPeerDirectory.Create([alice, bob], sharedKey, true);

        VpnPeerDirectory replaced = directory.WithPeers([bob]);
        Assert.True(replaced.HasSharedKey);
        Assert.True(replaced.TryAuthenticate(sharedKey, out VpnPeer? shared));
        Assert.Equal(string.Empty, shared!.Name);
        Assert.False(replaced.TryAuthenticate(alice.Psk.Span, out _));
        Assert.True(replaced.TryAuthenticate(bob.Psk.Span, out _));
        Assert.Single(replaced.Peers);
        Assert.Equal("bob", replaced.Peers[0].Name);

        VpnPeerDirectory streamless = VpnPeerDirectory.Create([alice], streamsEnabled: false);
        Assert.Throws<ArgumentException>(() => streamless.WithPeers([VpnTestKit.StreamsOnly("browser", 4)]));
        Assert.Equal(2, directory.Peers.Count);
    }

    [Fact]
    public void VpnPeer_ValidatesItsArguments()
    {
        Assert.Throws<ArgumentException>(() => new VpnPeer("", VpnTestKit.Key(1)));
        Assert.Throws<ArgumentException>(() => new VpnPeer("has space", VpnTestKit.Key(1)));
        Assert.Throws<ArgumentException>(() => new VpnPeer("a/b", VpnTestKit.Key(1)));
        Assert.Throws<ArgumentException>(() => new VpnPeer("a.b", VpnTestKit.Key(1)));
        Assert.Throws<ArgumentException>(() => new VpnPeer(new string('a', VpnPeer.MaxNameLength + 1), VpnTestKit.Key(1)));
        Assert.Throws<ArgumentException>(() => new VpnPeer("alice", new byte[31]));
        Assert.Throws<ArgumentException>(() => new VpnPeer("alice", new byte[33]));
        Assert.Throws<ArgumentException>(() =>
            new VpnPeer("alice", VpnTestKit.Key(1), [VpnTestKit.Prefix("10.0.0.0/8"), VpnTestKit.Prefix("10.0.0.0/8")]));

        VpnPeer refused = new("a_b-9", VpnTestKit.Key(1), [VpnTestKit.Prefix("10.0.0.0/8")], refuseReason: "  why  ");
        Assert.Equal("why", refused.RefuseReason);
        Assert.True(refused.IsRefused);
        Assert.True(refused.IsBound);
        Assert.Equal(VpnPeer.PskSize, refused.Psk.Length);

        VpnPeer notRefused = new("n", VpnTestKit.Key(2), null, false, "   ");
        Assert.Null(notRefused.RefuseReason);
        Assert.False(notRefused.IsRefused);
        Assert.False(notRefused.IsBound);
        Assert.False(notRefused.StreamsOnly);

        Assert.True(VpnPeer.IsValidName("A0_-z"));
        Assert.True(VpnPeer.IsValidName(new string('x', VpnPeer.MaxNameLength)));
        Assert.False(VpnPeer.IsValidName("a.b"));
        Assert.False(VpnPeer.IsValidName(""));
        Assert.False(VpnPeer.IsValidName(null));
    }

    private static void AssertNoKeyMaterial(ArgumentException exception, byte[] key)
    {
        Assert.DoesNotContain(Convert.ToHexString(key), exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(key), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(System.Text.Encoding.ASCII.GetString(key), exception.Message, StringComparison.Ordinal);
    }
}

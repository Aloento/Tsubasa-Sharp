using System.Buffers.Binary;

namespace TsubasaSharp.Protocol.Tests;

public sealed class ShortSessionTests
{
    private const uint Sid = 0x11223344u;
    private const ulong Cap312 = ProtocolV2.Cap312;
    private static readonly byte[] C2S = TestData.Fill(0x11, 32);
    private static readonly byte[] S2C = TestData.Fill(0x22, 32);

    private static (Session Client, Session Server) NewPair(ulong clientCaps, ulong serverCaps)
    {
        var client = Session.CreateFromKeys(Sid, true, 2, clientCaps, serverCaps, C2S, S2C);
        var server = Session.CreateFromKeys(Sid, false, 2, serverCaps, clientCaps, C2S, S2C);
        return (client, server);
    }

    [Fact]
    public void BothNegotiateCap312_ShortHeaderIsUsedOnEveryPath()
    {
        var (client, server) = NewPair(Cap312, Cap312);
        using var c = client;
        using var s = server;
        Assert.True(c.UsesShortHeaders);
        Assert.True(s.UsesShortHeaders);
        Assert.Equal(8, c.HeaderSize);
        Assert.Equal(8, s.HeaderSize);
        Assert.Equal(24, c.Overhead);
        Assert.Equal(24, s.Overhead);
        Assert.Equal(Cap312, c.NegotiatedCapabilities);

        byte[] first = c.Send("hello"u8);
        Assert.Equal(24 + 5, first.Length);
        Assert.Equal(Sid, BinaryPrimitives.ReadUInt32BigEndian(first));
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00 }, first[4..8]);
        var opened = s.Open(first);
        Assert.True(opened.Success);
        Assert.Equal(SessionOpenStatus.Ok, opened.Status);
        Assert.Equal("hello"u8.ToArray(), opened.Plaintext);
        Assert.Equal(new DataPacketHeader(0, 0, 0), opened.Header);
        Assert.Equal((1UL, 1UL), s.Arrived);

        byte[] p5 = c.Send("path five"u8, path: 5, out var h5);
        Assert.Equal(new DataPacketHeader(0, 5, 0), h5);
        Assert.Equal(0x05, p5[4]);
        Assert.Equal(new byte[] { 0, 0, 0 }, p5[5..8]);
        Assert.Equal(24 + 9, p5.Length);
        var p5Opened = s.Open(p5);
        Assert.True(p5Opened.Success);
        Assert.Equal(new DataPacketHeader(0, 5, 0), p5Opened.Header);

        byte[] p5b = c.Send("again"u8, path: 5, out var h5b);
        Assert.Equal(new DataPacketHeader(0, 5, 1), h5b);
        Assert.Equal(0x05, p5b[4]);
        Assert.Equal(new byte[] { 0, 0, 1 }, p5b[5..8]);
        Assert.True(s.Open(p5b).Success);

        byte[] p0b = c.Send("path zero again"u8, path: 0, out var h0b);
        Assert.Equal(new DataPacketHeader(0, 0, 1), h0b);
        Assert.Equal(0x00, p0b[4]);
        Assert.Equal(new byte[] { 0, 0, 1 }, p0b[5..8]);
        Assert.True(s.Open(p0b).Success);
        Assert.Equal((4UL, 4UL), s.Arrived);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ShortHeaders_RequireBothEnds_AndThereIsNoPerPacketFallback(bool clientAnnounces)
    {
        ulong clientCaps = clientAnnounces ? Cap312 : 0;
        ulong serverCaps = clientAnnounces ? 0 : Cap312;
        var (client, server) = NewPair(clientCaps, serverCaps);
        using var c = client;
        using var s = server;
        Assert.False(c.Has(Cap312));
        Assert.False(s.Has(Cap312));
        Assert.False(c.UsesShortHeaders);
        Assert.False(s.UsesShortHeaders);
        Assert.True(clientAnnounces ? s.PeerAnnounced(Cap312) : c.PeerAnnounced(Cap312));
        Assert.Equal(ProtocolConstants.DataHeaderSize, c.HeaderSize);
        Assert.Equal(ProtocolConstants.DataOverhead, c.Overhead);
        Assert.Equal(ProtocolConstants.DataHeaderSize, s.HeaderSize);
        Assert.Equal(ProtocolConstants.DataOverhead, s.Overhead);

        byte[] wire = c.Send("legacy"u8);
        Assert.Equal(ProtocolConstants.DataOverhead + 6, wire.Length);
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64BigEndian(wire.AsSpan(4, 8)));
        var opened = s.Open(wire);
        Assert.True(opened.Success);
        Assert.Equal(new DataPacketHeader(0, 0, 0), opened.Header);
        Assert.Equal("legacy"u8.ToArray(), opened.Plaintext);
    }

    [Fact]
    public void Cap312_UsesShortHeadersForInitialFramesAndPhaseOne_WithPqGate()
    {
        ulong caps = ProtocolV2.CapPq | Cap312;
        var (client, server) = NewPair(caps, caps);
        using var c = client;
        using var s = server;
        Assert.True(c.UsesShortHeaders);
        byte[] kem = { (byte)TunnelFrameType.Kem, 0x01, 0x02, 0x03 };

        Assert.Throws<InvalidOperationException>(() => c.Send("blocked"u8));
        byte[] initial = c.SendInitial(kem);
        Assert.Equal(24 + kem.Length, initial.Length);
        Assert.Equal(0x00, initial[4]);
        Assert.Equal(new byte[] { 0, 0, 0 }, initial[5..8]);
        var initialOpened = s.Open(initial);
        Assert.True(initialOpened.Success);
        Assert.Equal(0, initialOpened.Header.Phase);
        Assert.Equal(0UL, initialOpened.Header.Number);
        Assert.Equal(kem, initialOpened.Plaintext);

        // A short-header phase-0 packet authenticates, then the PQ rule rejects application data.
        byte[] plainInitial = s.SendInitial("plain"u8);
        Assert.Equal(24 + 5, plainInitial.Length);
        var rejected = c.Open(plainInitial);
        Assert.Equal(SessionOpenStatus.PostQuantumPhaseMismatch, rejected.Status);
        Assert.Null(rejected.Plaintext);
        Assert.Equal((0UL, 0UL), c.Arrived);

        byte[] validAfter = s.SendInitial(kem);
        Assert.Equal(new byte[] { 0, 0, 1 }, validAfter[5..8]);
        var validOpened = c.Open(validAfter);
        Assert.True(validOpened.Success);
        Assert.Equal(1UL, validOpened.Header.Number);
        Assert.Equal((1UL, 2UL), c.Arrived);

        byte[] c2s1 = TestData.Fill(0x33, 32);
        byte[] s2c1 = TestData.Fill(0x44, 32);
        c.InstallPhaseOneKeys(c2s1, s2c1);
        s.InstallPhaseOneKeys(c2s1, s2c1);
        byte[] app = c.Send("app"u8, path: 2);
        Assert.Equal(24 + 3, app.Length);
        Assert.Equal(0x82, app[4]);
        Assert.Equal(new byte[] { 0, 0, 0 }, app[5..8]);
        var appOpened = s.Open(app);
        Assert.True(appOpened.Success);
        Assert.Equal(new DataPacketHeader(1, 2, 0), appOpened.Header);

        // Phase-0 KEM frames keep their own counter and still use the short header after upgrade.
        byte[] laterKem = c.SendInitial(kem);
        Assert.Equal(new byte[] { 0, 0, 1 }, laterKem[5..8]);
        var laterOpened = s.Open(laterKem);
        Assert.True(laterOpened.Success);
        Assert.Equal(new DataPacketHeader(0, 0, 1), laterOpened.Header);
        Assert.Equal((3UL, 3UL), s.Arrived);
        Assert.Equal((1UL, 2UL), c.Arrived);
    }

    [Fact]
    public void Open_AuthenticatesBeforeReplay_AndClassifiesBadShortPackets()
    {
        var (client, server) = NewPair(Cap312, Cap312);
        using var c = client;
        using var s = server;
        byte[] first = c.Send("one"u8);
        byte[] badTag = (byte[])first.Clone();
        badTag[^1] ^= 0x80;
        Assert.Equal(SessionOpenStatus.AuthFailed, s.Open(badTag).Status);
        Assert.Equal((0UL, 0UL), s.Arrived);

        var ok = s.Open(first);
        Assert.True(ok.Success);
        Assert.Equal(new DataPacketHeader(0, 0, 0), ok.Header);
        Assert.Equal((1UL, 1UL), s.Arrived);
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, s.Open(first).Status);
        Assert.Equal((1UL, 1UL), s.Arrived);

        byte[] second = c.Send("two"u8);
        byte[] wrongSid = (byte[])second.Clone();
        wrongSid[0] ^= 0x01;
        Assert.Equal(SessionOpenStatus.WrongSession, s.Open(wrongSid).Status);
        byte[] badPath = (byte[])second.Clone();
        badPath[4] = 0x10;
        Assert.Equal(SessionOpenStatus.PathOutOfRange, s.Open(badPath).Status);
        Assert.Equal(SessionOpenStatus.TooShort, s.Open(second.AsSpan(0, 23)).Status);
        Assert.Equal(SessionOpenStatus.TooShort, s.Open(ReadOnlySpan<byte>.Empty).Status);
        Assert.Equal((1UL, 1UL), s.Arrived);

        var secondOpen = s.Open(second);
        Assert.True(secondOpen.Success);
        Assert.Equal(new DataPacketHeader(0, 0, 1), secondOpen.Header);
        Assert.Equal((2UL, 2UL), s.Arrived);
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, s.Open(second).Status);
    }

    [Fact]
    public void OpenInto_ShortHeader_ReturnsPlaintextOnlyAfterAuthentication()
    {
        var (client, server) = NewPair(Cap312, Cap312);
        using var c = client;
        using var s = server;
        byte[] wire = c.Send("hello"u8);
        var buffer = new byte[5];
        Assert.Equal(SessionOpenStatus.Ok, s.OpenInto(wire, buffer, out int length, out var header));
        Assert.Equal(5, length);
        Assert.Equal("hello"u8.ToArray(), buffer);
        Assert.Equal(new DataPacketHeader(0, 0, 0), header);

        byte[] second = c.Send("world!"u8);
        byte[] corrupt = (byte[])second.Clone();
        corrupt[^1] ^= 0x01;
        var buffer2 = new byte[6];
        Assert.Equal(SessionOpenStatus.AuthFailed, s.OpenInto(corrupt, buffer2, out int failedLength, out _));
        Assert.Equal(0, failedLength);
        Assert.Equal((1UL, 1UL), s.Arrived);
        Assert.Equal(SessionOpenStatus.Ok, s.OpenInto(second, buffer2, out length, out _));
        Assert.Equal(6, length);
        Assert.Equal("world!"u8.ToArray(), buffer2);

        byte[] third = c.Send("abc"u8);
        Assert.Throws<ArgumentException>(() => s.OpenInto(third, new byte[2], out _, out _));
        Assert.Throws<ArgumentException>(() => s.OpenInto(third, third, out _, out _));
        Assert.Equal((2UL, 2UL), s.Arrived);
        var thirdOpen = s.Open(third);
        Assert.True(thirdOpen.Success);
        Assert.Equal(new DataPacketHeader(0, 0, 2), thirdOpen.Header);
        Assert.Equal((3UL, 3UL), s.Arrived);
    }

    [Fact]
    public void ShortAndLegacySessions_DoNotAutoDetectEachOthersWireFormat()
    {
        var (shortClient, shortServer) = NewPair(Cap312, Cap312);
        var (legacyClient, legacyServer) = NewPair(0, 0);
        using var sc = shortClient;
        using var ss = shortServer;
        using var lc = legacyClient;
        using var ls = legacyServer;
        byte[] legacyWire = lc.Send("hello"u8);
        byte[] shortWire = sc.Send("hello"u8);
        Assert.Equal(ProtocolConstants.DataOverhead + 5, legacyWire.Length);
        Assert.Equal(24 + 5, shortWire.Length);

        var onShort = ss.Open(legacyWire);
        Assert.Equal(SessionOpenStatus.AuthFailed, onShort.Status);
        Assert.Equal((0UL, 0UL), ss.Arrived);
        var onLegacy = ls.Open(shortWire);
        Assert.Equal(SessionOpenStatus.AuthFailed, onLegacy.Status);
        Assert.Equal((0UL, 0UL), ls.Arrived);
    }

    [Fact]
    public void ShortHeader_BufferWritingApis_AgreeWithAllocatingSend()
    {
        var (c1, s1) = NewPair(Cap312, Cap312);
        var (c2, s2) = NewPair(Cap312, Cap312);
        using var client1 = c1;
        using var server1 = s1;
        using var client2 = c2;
        using var server2 = s2;
        byte[] allocated = client1.Send("abc"u8, path: 3, out var h1);
        var wire = new byte[client2.Overhead + 3];
        int written = client2.SealInto("abc"u8, wire, path: 3);
        Assert.Equal(27, written);
        Assert.Equal(allocated, wire);
        Assert.Equal(new DataPacketHeader(0, 3, 0), h1);
        Assert.Equal(0x03, allocated[4]);
        Assert.True(server1.Open(allocated).Success);
        Assert.Equal(SessionOpenStatus.Ok, server2.OpenInto(wire, new byte[3], out int length, out var h2));
        Assert.Equal(3, length);
        Assert.Equal(h1, h2);
        Assert.Throws<ArgumentException>(() => client1.SealInto("abc"u8, new byte[26], path: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => client1.SealInto("abc"u8, new byte[27], path: 16));
    }

    [Fact]
    public void ShortSession_EmptyPlaintext_RoundTripsAndCountsArrival()
    {
        var (client, server) = NewPair(Cap312, Cap312);
        using var c = client;
        using var s = server;
        byte[] wire = c.Send(ReadOnlySpan<byte>.Empty);
        Assert.Equal(24, wire.Length);
        var opened = s.Open(wire);
        Assert.True(opened.Success);
        Assert.NotNull(opened.Plaintext);
        Assert.Empty(opened.Plaintext!);
        Assert.Equal(new DataPacketHeader(0, 0, 0), opened.Header);
        Assert.Equal((1UL, 1UL), s.Arrived);
        byte[] next = c.Send("x"u8);
        Assert.Equal(25, next.Length);
        Assert.Equal((byte)1, next[7]);
    }
}

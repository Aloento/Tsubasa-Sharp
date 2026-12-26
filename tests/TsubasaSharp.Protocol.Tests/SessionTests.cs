using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TsubasaSharp.Protocol.Tests;

public sealed class SessionTests
{
    private const uint Sid = 0x11223344u;
    private static readonly byte[] C2S = TestData.Fill(0x11, 32);
    private static readonly byte[] S2C = TestData.Fill(0x22, 32);

    private static (Session Client, Session Server) NewPair(uint sid = Sid)
    {
        var client = Session.CreateFromKeys(sid, true, 2, 0x0F, 0x33, C2S, S2C);
        var server = Session.CreateFromKeys(sid, false, 2, 0x33, 0x0F, C2S, S2C);
        return (client, server);
    }

    private static ulong ReadCounter(ReadOnlySpan<byte> wire) => BinaryPrimitives.ReadUInt64BigEndian(wire.Slice(4, 8));

    private static void AssertManualOpen(byte[] key, uint sid, byte[] wire, byte[] expectedPlaintext)
    {
        var nonce = new byte[ProtocolConstants.NonceSize];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), ReadCounter(wire));
        var header = wire.AsSpan(0, ProtocolConstants.DataHeaderSize);
        var ciphertext = wire.AsSpan(ProtocolConstants.DataHeaderSize, wire.Length - ProtocolConstants.DataOverhead);
        var tag = wire.AsSpan(wire.Length - ProtocolConstants.TagSize);
        using var aes = new Aes256GcmKey(key);
        var plaintext = new byte[ciphertext.Length];
        aes.Open(nonce, ciphertext, tag, plaintext, header);
        Assert.Equal(expectedPlaintext, plaintext);
        Assert.Equal(sid, BinaryPrimitives.ReadUInt32BigEndian(wire.AsSpan(0, 4)));
    }

    [Fact]
    public void SendAndOpen_UseBigEndianSidCounter_ZeroPrefixedNonce_HeaderAad()
    {
        using var client = Session.CreateFromKeys(Sid, true, 2, 0x0F, 0x33, C2S, S2C);
        using var server = Session.CreateFromKeys(Sid, false, 2, 0x33, 0x0F, C2S, S2C);
        Assert.Equal(0x03UL, client.NegotiatedCapabilities);
        Assert.Equal(0x03UL, server.NegotiatedCapabilities);

        var first = client.Send("hello"u8);
        Assert.Equal(5 + 28, first.Length);
        Assert.Equal(Sid, BinaryPrimitives.ReadUInt32BigEndian(first));
        Assert.Equal(0UL, ReadCounter(first));
        AssertManualOpen(C2S, Sid, first, "hello"u8.ToArray());

        var opened = server.Open(first);
        Assert.True(opened.Success);
        Assert.Equal(SessionOpenStatus.Ok, opened.Status);
        Assert.Equal("hello"u8.ToArray(), opened.Plaintext);
        Assert.Equal(0, opened.Header.Phase);
        Assert.Equal(0, opened.Header.Path);
        Assert.Equal(0UL, opened.Header.Number);
        Assert.False(opened.Header.IsUpgraded);
        Assert.Equal((1UL, 1UL), server.Arrived);

        var second = client.Send("again"u8);
        Assert.Equal(1UL, ReadCounter(second));
        AssertManualOpen(C2S, Sid, second, "again"u8.ToArray());
        var secondOpen = server.Open(second);
        Assert.Equal(SessionOpenStatus.Ok, secondOpen.Status);
        Assert.Equal(1UL, secondOpen.Header.Number);
        Assert.Equal((2UL, 2UL), server.Arrived);

        var reply = server.Send("reply"u8);
        Assert.Equal(Sid, BinaryPrimitives.ReadUInt32BigEndian(reply));
        Assert.Equal(0UL, ReadCounter(reply));
        AssertManualOpen(S2C, Sid, reply, "reply"u8.ToArray());
        var replyOpen = client.Open(reply);
        Assert.Equal(SessionOpenStatus.Ok, replyOpen.Status);
        Assert.Equal("reply"u8.ToArray(), replyOpen.Plaintext);
        Assert.Equal((1UL, 1UL), client.Arrived);

        // Counter zero and nonce zero are valid; an empty plaintext still has header+tag.
        var empty = client.Send(ReadOnlySpan<byte>.Empty);
        Assert.Equal(28, empty.Length);
        Assert.Equal(2UL, ReadCounter(empty));
        AssertManualOpen(C2S, Sid, empty, Array.Empty<byte>());
        var emptyOpen = server.Open(empty);
        Assert.Equal(SessionOpenStatus.Ok, emptyOpen.Status);
        Assert.NotNull(emptyOpen.Plaintext);
        Assert.Empty(emptyOpen.Plaintext!);
    }

    [Fact]
    public void CounterBitLayout_IsPhaseBit63_PathBits62to56_NumberBits55to0()
    {
        Assert.Equal(0UL, DataCounter.Pack(0, 0, 0));
        Assert.Equal((3UL << 56) | 0x01020304050607UL, DataCounter.Pack(0, 3, 0x01020304050607UL));
        Assert.Equal(1UL << 63, DataCounter.Pack(1, 0, 0));
        Assert.Equal((1UL << 63) | (15UL << 56) | DataCounter.NumberMask, DataCounter.Pack(1, 15, DataCounter.NumberMask));
        Assert.Equal((byte)1, DataPacketHeaderFor(DataCounter.Pack(1, 7, 42)).Phase);
        Assert.True(DataPacketHeaderFor(DataCounter.Pack(1, 7, 42)).IsUpgraded);
        Assert.Equal(new DataPacketHeader(0, 7, 42), DataPacketHeaderFor(DataCounter.Pack(0, 7, 42)));
        Assert.Equal(new DataPacketHeader(1, 15, DataCounter.NumberMask), DataCounter.Unpack(DataCounter.Pack(1, 15, DataCounter.NumberMask)));

        var invalidRaw = DataCounter.Unpack((1UL << 63) | (127UL << 56) | 5);
        Assert.Equal((byte)1, invalidRaw.Phase);
        Assert.Equal((byte)127, invalidRaw.Path);
        Assert.Equal(5UL, invalidRaw.Number);
        Assert.False(invalidRaw.IsValidPath);

        Assert.Throws<ArgumentOutOfRangeException>(() => DataCounter.Pack(2, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DataCounter.Pack(0, 16, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DataCounter.Pack(0, 0, 1UL << 56));
    }

    private static DataPacketHeader DataPacketHeaderFor(ulong raw) => DataCounter.Unpack(raw);

    [Fact]
    public void SendCounters_AreMonotonicAndIndependentPerPath()
    {
        using var client = Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, S2C);
        using var server = Session.CreateFromKeys(Sid, false, 2, 0, 0, C2S, S2C);

        var p0 = client.Send("a"u8);
        var p3a = client.Send("b"u8, path: 3);
        var p0b = client.Send("c"u8);
        var p3b = client.Send("d"u8, path: 3);
        Assert.Equal(DataCounter.Pack(0, 0, 0), ReadCounter(p0));
        Assert.Equal(DataCounter.Pack(0, 3, 0), ReadCounter(p3a));
        Assert.Equal(DataCounter.Pack(0, 0, 1), ReadCounter(p0b));
        Assert.Equal(DataCounter.Pack(0, 3, 1), ReadCounter(p3b));

        var h0 = server.Open(p0);
        Assert.Equal(SessionOpenStatus.Ok, h0.Status);
        Assert.Equal((0, 0UL), (h0.Header.Path, h0.Header.Number));
        var h3a = server.Open(p3a);
        Assert.Equal(SessionOpenStatus.Ok, h3a.Status);
        Assert.Equal((3, 0UL), (h3a.Header.Path, h3a.Header.Number));
        var h0b = server.Open(p0b);
        Assert.Equal(SessionOpenStatus.Ok, h0b.Status);
        Assert.Equal((0, 1UL), (h0b.Header.Path, h0b.Header.Number));
        var h3b = server.Open(p3b);
        Assert.Equal(SessionOpenStatus.Ok, h3b.Status);
        Assert.Equal((3, 1UL), (h3b.Header.Path, h3b.Header.Number));
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, server.Open(p3a).Status);

        var replyPath3 = server.Send("r"u8, path: 3);
        Assert.Equal(DataCounter.Pack(0, 3, 0), ReadCounter(replyPath3));
        var reply = client.Open(replyPath3);
        Assert.Equal(SessionOpenStatus.Ok, reply.Status);
        Assert.Equal((3, 0UL), (reply.Header.Path, reply.Header.Number));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.Send("bad"u8, path: 16));
    }

    [Fact]
    public void PhaseOne_UnavailableUntilInstalled_ThenNewSendsUsePhase1_Phase0StillReceives()
    {
        using var client = Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, S2C);
        using var server = Session.CreateFromKeys(Sid, false, 2, 0, 0, C2S, S2C);
        byte[] latePhase0 = client.Send("late-phase0"u8);
        byte[] earlyPhase1 = SessionPacketCodec.SealPacket(C2S, Sid, DataCounter.Pack(1, 0, 0), "early-phase1"u8);
        var unavailable = server.Open(earlyPhase1);
        Assert.Equal(SessionOpenStatus.PhaseUnavailable, unavailable.Status);
        Assert.Null(unavailable.Plaintext);
        Assert.Equal(1, unavailable.Header.Phase);
        Assert.Equal((0UL, 0UL), server.Arrived);

        var c2s1 = TestData.Fill(0xA1, 32);
        var s2c1 = TestData.Fill(0xB2, 32);
        client.InstallPhaseOneKeys(c2s1, s2c1);
        server.InstallPhaseOneKeys(c2s1, s2c1);
        Assert.Equal(1, client.SendPhase);
        Assert.Equal(1, server.SendPhase);

        var old = server.Open(latePhase0);
        Assert.Equal(SessionOpenStatus.Ok, old.Status);
        Assert.Equal(0, old.Header.Phase);
        Assert.Equal("late-phase0"u8.ToArray(), old.Plaintext);

        var phase1Packet = client.Send("upgraded"u8);
        Assert.Equal(1UL << 63, ReadCounter(phase1Packet));
        var phase1Open = server.Open(phase1Packet);
        Assert.Equal(SessionOpenStatus.Ok, phase1Open.Status);
        Assert.True(phase1Open.Header.IsUpgraded);
        Assert.Equal((byte)1, phase1Open.Header.Phase);
        Assert.Equal(0UL, phase1Open.Header.Number);
        Assert.Equal("upgraded"u8.ToArray(), phase1Open.Plaintext);
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, server.Open(phase1Packet).Status);

        var reverse = server.Send("upgraded-reply"u8);
        Assert.Equal(1UL << 63, ReadCounter(reverse));
        var reverseOpen = client.Open(reverse);
        Assert.Equal(SessionOpenStatus.Ok, reverseOpen.Status);
        Assert.Equal(1, reverseOpen.Header.Phase);

        // Phase-1 packet under old phase-0 key bytes must not authenticate.
        var forgedPhase1 = SessionPacketCodec.SealPacket(C2S, Sid, DataCounter.Pack(1, 1, 0), "forged"u8);
        Assert.Equal(SessionOpenStatus.AuthFailed, server.Open(forgedPhase1).Status);
        Assert.Throws<InvalidOperationException>(() => client.InstallPhaseOneKeys(c2s1, s2c1));
    }

    [Fact]
    public void DiscardPhaseZeroKeys_MakesPhaseZeroPacketsUnavailable_AndKeepsPhaseOneWorking()
    {
        using var sender = Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, S2C);
        var latePhase0 = sender.Send("phase0"u8);
        using var receiver = Session.CreateFromKeys(Sid, false, 2, 0, 0, C2S, S2C);

        Assert.Throws<InvalidOperationException>(() => receiver.DiscardPhaseZeroKeys());
        receiver.InstallPhaseOneKeys(TestData.Fill(0xA1, 32), TestData.Fill(0xB2, 32));
        receiver.DiscardPhaseZeroKeys();
        receiver.DiscardPhaseZeroKeys(); // idempotent

        Assert.Equal(SessionOpenStatus.PhaseUnavailable, receiver.Open(latePhase0).Status);

        using var upgradedSender = Session.CreateFromKeys(Sid, true, 2, 0, 0, TestData.Fill(0xA1, 32), TestData.Fill(0xB2, 32));
        upgradedSender.InstallPhaseOneKeys(TestData.Fill(0xA1, 32), TestData.Fill(0xB2, 32));
        var phase1 = upgradedSender.Send("phase1"u8);
        var opened = receiver.Open(phase1);
        Assert.Equal(SessionOpenStatus.Ok, opened.Status);
        Assert.Equal("phase1"u8.ToArray(), opened.Plaintext);
        Assert.Equal(1, opened.Header.Phase);
    }

    [Fact]
    public void ReplayWindow_IsIndependentPerPath_AndExact8128Boundary()
    {
        using var client = Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, S2C);
        using var server = Session.CreateFromKeys(Sid, false, 2, 0, 0, C2S, S2C);

        var p0 = new byte[9][];
        for (int i = 0; i < p0.Length; i++) p0[i] = client.Send(new[] { (byte)i });
        Assert.Equal(SessionOpenStatus.Ok, server.Open(p0[5]).Status);
        Assert.Equal(SessionOpenStatus.Ok, server.Open(p0[1]).Status);
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, server.Open(p0[5]).Status);
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, server.Open(p0[1]).Status);
        Assert.Equal(SessionOpenStatus.Ok, server.Open(p0[4]).Status);
        Assert.Equal((3UL, 6UL), server.Arrived);

        // Path 2 has never been used, so its sequence starts at 0 independently of path 0.
        var path2 = client.Send("p2"u8, path: 2);
        var path2Open = server.Open(path2);
        Assert.Equal(SessionOpenStatus.Ok, path2Open.Status);
        Assert.Equal(2, path2Open.Header.Path);
        Assert.Equal(0UL, path2Open.Header.Number);
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, server.Open(path2).Status);

        using var raw = Session.CreateFromKeys(Sid, false, 2, 0, 0, C2S, S2C);
        byte[] Packet(ulong number) => SessionPacketCodec.SealPacket(C2S, Sid, DataCounter.Pack(0, 0, number), "n"u8);
        Assert.Equal(SessionOpenStatus.Ok, raw.Open(Packet(0)).Status);
        Assert.Equal(SessionOpenStatus.Ok, raw.Open(Packet(10000)).Status);
        Assert.Equal(SessionOpenStatus.ReplayTooOld, raw.Open(Packet(1872)).Status); // exactly 8128 behind
        Assert.Equal(SessionOpenStatus.Ok, raw.Open(Packet(1873)).Status);           // 8127 behind, unseen
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, raw.Open(Packet(1873)).Status);
        Assert.Equal(SessionOpenStatus.ReplayDuplicate, raw.Open(Packet(10000)).Status);
        Assert.Equal(SessionOpenStatus.ReplayTooOld, raw.Open(Packet(1872)).Status);
        Assert.Equal((3UL, 10001UL), raw.Arrived);
    }

    [Fact]
    public void TamperedAndInvalidPackets_DoNotThrow_OrAdvanceReplayWindow()
    {
        using var client = Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, S2C);
        using var otherSender = Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, S2C);
        using var server = Session.CreateFromKeys(Sid, false, 2, 0, 0, C2S, S2C);

        byte[] high = default!;
        for (int i = 0; i <= 100; i++)
        {
            var packet = client.Send("hello-world"u8);
            if (i == 100) high = packet;
        }
        Assert.Equal(100UL, ReadCounter(high));

        foreach (var position in new[] { 12, 20, 22, high.Length - 1 })
        {
            var tampered = (byte[])high.Clone();
            tampered[position] ^= 0x01;
            var result = server.Open(tampered);
            Assert.Equal(SessionOpenStatus.AuthFailed, result.Status);
            Assert.Null(result.Plaintext);
        }
        // Header modifications are covered by AAD/nonce and must fail before window admission.
        var badCounter = (byte[])high.Clone();
        badCounter[11] ^= 0x01;
        Assert.Equal(SessionOpenStatus.AuthFailed, server.Open(badCounter).Status);
        var badSid = (byte[])high.Clone();
        badSid[3] ^= 0x01;
        Assert.Equal(SessionOpenStatus.WrongSession, server.Open(badSid).Status);
        Assert.Equal(SessionOpenStatus.TooShort, server.Open(high.AsSpan(0, 27)).Status);
        Assert.Equal(SessionOpenStatus.TooShort, server.Open(ReadOnlySpan<byte>.Empty).Status);
        Assert.Equal((0UL, 0UL), server.Arrived);

        // The sender's counter 0 was never exposed to the window, so it is still admissible.
        var early = otherSender.Send("fresh"u8);
        var earlyOpen = server.Open(early);
        Assert.Equal(SessionOpenStatus.Ok, earlyOpen.Status);
        Assert.Equal("fresh"u8.ToArray(), earlyOpen.Plaintext);
        Assert.Equal((1UL, 1UL), server.Arrived);

        var invalidPath = SessionPacketCodec.SealPacket(C2S, Sid, 16UL << 56, "x"u8);
        var invalidPathResult = server.Open(invalidPath);
        Assert.Equal(SessionOpenStatus.PathOutOfRange, invalidPathResult.Status);
        Assert.True(invalidPathResult.Header.Path >= 16);
        Assert.Equal(SessionOpenStatus.TooShort, server.Open(Array.Empty<byte>()).Status);
        Assert.Equal((1UL, 1UL), server.Arrived);
    }

    [Fact]
    public void InvalidKeysAndSessionIds_ThrowAtConstruction_DisposedSessionRejectsUse()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Session.CreateFromKeys(0, true, 2, 0, 0, C2S, S2C));
        Assert.Throws<ArgumentException>(() => Session.CreateFromKeys(Sid, true, 2, 0, 0, new byte[31], S2C));
        Assert.Throws<ArgumentException>(() => Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, new byte[33]));
        Assert.Throws<ArgumentException>(() => SessionPacketCodec.SealPacket(new byte[16], Sid, 0, "x"u8));

        var session = Session.CreateFromKeys(Sid, true, 2, 0, 0, C2S, S2C);
        Assert.Throws<ArgumentException>(() => session.InstallPhaseOneKeys(new byte[31], S2C));
        session.Dispose();
        session.Dispose(); // idempotent
        Assert.Throws<ObjectDisposedException>(() => session.Send("x"u8));
        Assert.Throws<ObjectDisposedException>(() => session.Open(new byte[28]));
    }
}

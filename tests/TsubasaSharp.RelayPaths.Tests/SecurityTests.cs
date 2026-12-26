using Xunit;

namespace TsubasaSharp.RelayPaths.Tests;

public sealed class SecurityTests
{
    private static readonly byte[] KeyA = Enumerable.Repeat((byte)0x11, 32).ToArray();
    private static readonly byte[] KeyB = Enumerable.Repeat((byte)0x22, 32).ToArray();
    private static readonly byte[] KeyC = Enumerable.Repeat((byte)0x33, 32).ToArray();
    private static readonly byte[] KeyD = Enumerable.Repeat((byte)0x44, 32).ToArray();
    private const uint SessionId = 0xA1B2C3D4;

    private static (RelaySessionCipher Sender, RelaySessionCipher Receiver) Pair(bool shortHeaders = false, uint id = SessionId)
    {
        var sender = new RelaySessionCipher(id);
        var receiver = new RelaySessionCipher(id);
        sender.InstallKeys(0, KeyA, KeyB);
        receiver.InstallKeys(0, KeyB, KeyA);
        if (shortHeaders)
        {
            sender.EnableShortHeaders();
            receiver.EnableShortHeaders();
        }

        return (sender, receiver);
    }

    [Fact]
    public void CounterComposesAndSplitsPhasePathAndNumber()
    {
        var counter = new RelayCounter(1, 15, RelayCounter.NumberMask);
        Assert.Equal(0x8FFFFFFFFFFFFFFFUL, counter.Raw);
        Assert.True(RelayCounter.TryFromRaw(counter.Raw, out RelayCounter parsed));
        Assert.Equal(counter, parsed);
        Assert.Equal(1, parsed.Phase);
        Assert.Equal(15, parsed.Path);
        Assert.Equal(RelayCounter.NumberMask, parsed.Number);
        Assert.True(RelayCounter.TryFromRaw(0x0100000000000000UL, out _));
        Assert.False(RelayCounter.TryFromRaw(0x1000000000000000UL, out _));
        Assert.Equal(new RelayCounter(0, 3, 1), RelayCounter.FromRaw(0x0300000000000001UL));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayCounter(0, 3, 1UL << 56));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayCounter(2, 3, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayCounter(0, 16, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayCounter.FromRaw(0x1000000000000000UL));
    }

    [Fact]
    public void ReplayWindowFollowsLatestSequenceForReorderAndDuplicates()
    {
        var window = new ReplayWindow();
        ulong[] sequence = [0, 1, 2, 5, 4, 3, 2, 70, 5, 71];
        ReplayVerdict[] expected =
        [
            ReplayVerdict.Accepted, ReplayVerdict.Accepted, ReplayVerdict.Accepted,
            ReplayVerdict.Accepted, ReplayVerdict.Accepted, ReplayVerdict.Accepted,
            ReplayVerdict.Duplicate, ReplayVerdict.Accepted, ReplayVerdict.Duplicate, ReplayVerdict.Accepted,
        ];
        for (int i = 0; i < sequence.Length; i++)
        {
            Assert.Equal(expected[i], window.Admit(sequence[i]));
        }

        Assert.Equal(8UL, window.AdmittedCount);
        Assert.Equal(71UL, window.Last);
        Assert.True(window.Initialized);
    }

    [Fact]
    public void ReplayWindowRejectsAt8128CountersBehindAndKeepsOnlyOutsideBlock()
    {
        var window = new ReplayWindow();
        Assert.Equal(ReplayVerdict.Accepted, window.Admit(0));
        Assert.Equal(ReplayVerdict.Accepted, window.Admit(8128));
        Assert.Equal(ReplayVerdict.TooOld, window.Verdict(0));
        Assert.Equal(ReplayVerdict.Accepted, window.Admit(8127));
        Assert.Equal(ReplayVerdict.Duplicate, window.Verdict(8127));
        Assert.Equal(ReplayVerdict.Duplicate, window.Verdict(8128));
        Assert.Equal(ReplayVerdict.TooOld, window.Verdict(0));

        var near = new ReplayWindow();
        Assert.Equal(ReplayVerdict.Accepted, near.Admit(128));
        Assert.Equal(ReplayVerdict.Accepted, near.Admit(130));
        Assert.Equal(ReplayVerdict.Accepted, near.Verdict(129));
        Assert.Equal(ReplayVerdict.Duplicate, near.Verdict(130));
        Assert.Equal(ReplayVerdict.Accepted, near.Verdict(64));
        Assert.Equal(ReplayVerdict.Accepted, near.Verdict(0)); // only 130 behind
        near.Admit(100000);
        Assert.Equal(ReplayVerdict.TooOld, near.Verdict(5000));
        Assert.Equal(ReplayVerdict.Accepted, near.Verdict(99999));
    }

    [Theory]
    [InlineData(0UL, 0UL, 0UL)]
    [InlineData(100UL, 0UL, 0UL)]
    [InlineData(8388609UL, 0UL, 16777216UL)]
    [InlineData(16777217UL, 0UL, 16777216UL)]
    [InlineData(25777216UL, 0UL, 33554432UL)]
    [InlineData(100UL, 16777215UL, 16777215UL)]
    [InlineData(16777216UL, 16777215UL, 16777215UL)]
    [InlineData(281474976710655UL, 0UL, 281474976710656UL)]
    [InlineData(281474976710656UL, 0UL, 281474976710656UL)]
    public void ShortCounterNearestMatchesLatestWrapRule(ulong next, ulong low24, ulong expected)
    {
        Assert.Equal(expected, ShortCounter.NearestNumber(next, low24));
    }

    [Fact]
    public void ShortCounterPreservesPhaseAndPathByte()
    {
        ulong raw = ShortCounter.FullCounter(0x83, 0x00, 0x00, 0x01, 0);
        Assert.Equal(0x8300000000000001UL, raw);
        Assert.Equal(3, RelayCounter.FromRaw(raw).Path);
        Assert.Equal(1, RelayCounter.FromRaw(raw).Phase);
        Assert.Equal(1UL, RelayCounter.FromRaw(raw).Number);
    }

    [Fact]
    public void CipherLongHeaderRoundTripsAndRejectsTamperingWithoutAdvancingReplay()
    {
        var pair = Pair();
        byte[] first = pair.Sender.Seal(3, [0x10, 0x20, 0x30]);
        Assert.Equal(12 + 16 + 3, first.Length);
        Assert.Equal(SessionId, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(first));
        Assert.True(pair.Receiver.TryOpen(first, out OpenedRelayPacket? opened, out RelayOpenError error));
        Assert.Equal(RelayOpenError.None, error);
        Assert.NotNull(opened);
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, opened!.Plaintext);
        Assert.Equal(0UL, opened.Counter.Number);
        Assert.Equal(3, opened.Counter.Path);
        Assert.Equal(0, opened.Counter.Phase);
        Assert.False(pair.Receiver.TryOpen(first, out _, out error));
        Assert.Equal(RelayOpenError.ReplayDuplicate, error);

        var secondPair = Pair();
        byte[] zero = secondPair.Sender.Seal(0, [1]);
        byte[] one = secondPair.Sender.Seal(0, [2]);
        byte[] two = secondPair.Sender.Seal(0, [3]);
        byte[] forged = (byte[])one.Clone();
        forged[11] ^= 0x80; // a huge unauthenticated counter
        Assert.False(secondPair.Receiver.TryOpen(forged, out _, out error));
        Assert.Equal(RelayOpenError.AuthenticationFailed, error);
        byte[] tamperedBody = (byte[])one.Clone();
        tamperedBody[^1] ^= 1;
        Assert.False(secondPair.Receiver.TryOpen(tamperedBody, out _, out error));
        Assert.Equal(RelayOpenError.AuthenticationFailed, error);
        Assert.True(secondPair.Receiver.TryOpen(zero, out _, out error));
        Assert.True(secondPair.Receiver.TryOpen(one, out _, out error));
        Assert.True(secondPair.Receiver.TryOpen(two, out _, out error));
    }

    [Fact]
    public void CipherOpenChecksMinimumHeaderSessionPathAndPhaseBeforeAuthentication()
    {
        var pair = Pair();
        byte[] wire = pair.Sender.Seal(2, [0x55]);
        Assert.False(pair.Receiver.TryOpen(wire.AsSpan(0, 27), out _, out RelayOpenError error));
        Assert.Equal(RelayOpenError.ShortPacket, error);
        byte[] wrongSession = (byte[])wire.Clone();
        wrongSession[3] ^= 1;
        Assert.False(pair.Receiver.TryOpen(wrongSession, out _, out error));
        Assert.Equal(RelayOpenError.WrongSession, error);
        byte[] invalidPath = (byte[])wire.Clone();
        invalidPath[4] = 0x10;
        Assert.False(pair.Receiver.TryOpen(invalidPath, out _, out error));
        Assert.Equal(RelayOpenError.InvalidPath, error);
        byte[] noKey = (byte[])wire.Clone();
        noKey[4] |= 0x80;
        Assert.False(pair.Receiver.TryOpen(noKey, out _, out error));
        Assert.Equal(RelayOpenError.KeyUnavailable, error);
        Assert.True(pair.Receiver.TryOpen(wire, out _, out error));
    }

    [Fact]
    public void CipherUsesIndependentReplayWindowsForPathsPhasesAndSessions()
    {
        var pair = Pair();
        Assert.True(pair.Receiver.TryOpen(pair.Sender.Seal(0, [1]), out _, out _));
        Assert.True(pair.Receiver.TryOpen(pair.Sender.Seal(1, [2]), out _, out _));
        using var other = new RelaySessionCipher(SessionId + 1);
        other.InstallKeys(0, KeyA, KeyB);
        Assert.False(pair.Receiver.TryOpen(other.Seal(0, [1]), out _, out RelayOpenError wrongSession));
        Assert.Equal(RelayOpenError.WrongSession, wrongSession);

        var phasePair = Pair();
        phasePair.Sender.InstallKeys(1, KeyC, KeyD);
        phasePair.Receiver.InstallKeys(1, KeyD, KeyC);
        phasePair.Sender.SendPhase = 1;
        byte[] phaseOne = phasePair.Sender.Seal(0, [1]);
        Assert.True(phasePair.Receiver.TryOpen(phaseOne, out OpenedRelayPacket? opened, out _));
        Assert.Equal(1, opened!.Phase);
        phasePair.Sender.SendPhase = 0;
        Assert.True(phasePair.Receiver.TryOpen(phasePair.Sender.Seal(0, [2]), out opened, out _));
        Assert.Equal(0, opened!.Phase);
        Assert.False(phasePair.Receiver.TryOpen(phaseOne, out _, out RelayOpenError error));
        Assert.Equal(RelayOpenError.ReplayDuplicate, error);
        phasePair.Sender.SendPhase = 2;
        Assert.Throws<InvalidOperationException>(() => phasePair.Sender.Seal(0, [3]));
    }

    [Fact]
    public void CipherOutOfOrderAcceptsThenRejectsDuplicatesAndEmptyPlaintext()
    {
        var pair = Pair();
        byte[] a = pair.Sender.Seal(7, [1]);
        byte[] b = pair.Sender.Seal(7, [2]);
        byte[] c = pair.Sender.Seal(7, []);
        Assert.True(pair.Receiver.TryOpen(c, out OpenedRelayPacket? opened, out _));
        Assert.Empty(opened!.Plaintext);
        Assert.Equal(2UL, opened.Counter.Number);
        Assert.True(pair.Receiver.TryOpen(a, out opened, out _));
        Assert.Equal(0UL, opened!.Counter.Number);
        Assert.False(pair.Receiver.TryOpen(c, out _, out RelayOpenError error));
        Assert.Equal(RelayOpenError.ReplayDuplicate, error);
        Assert.True(pair.Receiver.TryOpen(b, out opened, out _));
        Assert.Equal(1UL, opened!.Counter.Number);
    }

    [Fact]
    public void CipherReportsTooOldAfterDeliveringWindowPlusOne()
    {
        var pair = Pair();
        byte[] first = pair.Sender.Seal(0, [0]);
        for (int i = 1; i <= 8128; i++)
        {
            byte[] packet = pair.Sender.Seal(0, [(byte)i]);
            if (i == 8128)
            {
                Assert.True(pair.Receiver.TryOpen(first, out _, out _));
                Assert.True(pair.Receiver.TryOpen(packet, out _, out _));
                Assert.False(pair.Receiver.TryOpen(first, out _, out RelayOpenError error));
                Assert.Equal(RelayOpenError.ReplayTooOld, error);
            }
        }
    }

    [Fact]
    public void CipherShortHeaderRoundTripsWithEightByteAadAndRejectsForgery()
    {
        var pair = Pair(shortHeaders: true);
        byte[] wire = pair.Sender.Seal(3, [0xAA, 0xBB]);
        Assert.Equal(8, pair.Sender.HeaderLength);
        Assert.Equal(8 + 16 + 2, wire.Length);
        Assert.Equal(3, wire[4] & 0x7F);
        Assert.Equal([0, 0, 0], wire[5..8]);
        Assert.True(pair.Receiver.TryOpen(wire, out OpenedRelayPacket? opened, out RelayOpenError error));
        Assert.Equal(new byte[] { 0xAA, 0xBB }, opened!.Plaintext);
        Assert.Equal(3, opened.Counter.Path);
        Assert.Equal(0UL, opened.Counter.Number);

        byte[] next = pair.Sender.Seal(3, [0xCC]);
        byte[] forged = (byte[])next.Clone();
        forged[7] ^= 0x01;
        Assert.False(pair.Receiver.TryOpen(forged, out _, out error));
        Assert.Equal(RelayOpenError.AuthenticationFailed, error);
        byte[] tamperedTag = (byte[])next.Clone();
        tamperedTag[^1] ^= 0x20;
        Assert.False(pair.Receiver.TryOpen(tamperedTag, out _, out error));
        Assert.Equal(RelayOpenError.AuthenticationFailed, error);
        Assert.True(pair.Receiver.TryOpen(next, out opened, out _));
        Assert.Equal(1UL, opened!.Counter.Number);
        Assert.False(pair.Receiver.TryOpen(next, out _, out error));
        Assert.Equal(RelayOpenError.ReplayDuplicate, error);
    }

    [Fact]
    public void CipherRejectsInvalidConstructionAndDisposal()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelaySessionCipher(0));
        using var cipher = new RelaySessionCipher(SessionId);
        Assert.Throws<ArgumentException>(() => cipher.InstallKeys(0, new byte[31], KeyA));
        Assert.Throws<ArgumentOutOfRangeException>(() => cipher.InstallKeys(2, KeyA, KeyB));
        Assert.Throws<InvalidOperationException>(() => cipher.Seal(0, [1]));
        cipher.InstallKeys(0, KeyA, KeyB);
        Assert.Throws<ArgumentOutOfRangeException>(() => cipher.Seal(16, [1]));
        cipher.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cipher.Seal(0, [1]));
        Assert.Throws<ObjectDisposedException>(() => cipher.TryOpen(new byte[40], out _, out _));
    }
}
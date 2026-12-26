using System.Buffers.Binary;

namespace TsubasaSharp.Protocol.Tests;

public sealed class ShortPacketCodecTests
{
    private const uint Sid = 0x11223344u;
    private static readonly byte[] Key = TestData.Fill(0x42, 32);

    [Theory]
    [InlineData(0, 0, 0x000000UL, 0x00)]
    [InlineData(0, 1, 0x010203UL, 0x01)]
    [InlineData(0, 15, 0xFFFFFFUL, 0x0F)]
    [InlineData(1, 0, 0xABCDEFUL, 0x80)]
    [InlineData(1, 5, 0x230456UL, 0x85)]
    [InlineData(1, 15, 0x123456UL, 0x8F)]
    public void WriteHeader_UsesPhasePathFirstByte_AndBigEndianLow24(int phase, int path, ulong number, int counterByte)
    {
        ulong counter = DataCounter.Pack((byte)phase, (byte)path, number);
        var header = new byte[ShortPacketCodec.HeaderSize];
        ShortPacketCodec.WriteHeader(header, Sid, counter);
        Assert.Equal(8, header.Length);
        Assert.Equal(Sid, BinaryPrimitives.ReadUInt32BigEndian(header));
        Assert.Equal((byte)counterByte, header[4]);
        Assert.Equal((byte)(number >> 16), header[5]);
        Assert.Equal((byte)(number >> 8), header[6]);
        Assert.Equal((byte)number, header[7]);

        Assert.True(ShortPacketCodec.TryReadHeader(header, out uint readSid, out byte readPhase, out byte readPath, out uint readLow));
        Assert.Equal(Sid, readSid);
        Assert.Equal(phase, readPhase);
        Assert.Equal(path, readPath);
        Assert.Equal((uint)number & 0xFFFFFFu, readLow);
    }

    [Fact]
    public void TryReadHeader_ReturnsFalseAndZeroesOutputs_WhenShorterThanEightBytes()
    {
        Assert.False(ShortPacketCodec.TryReadHeader(new byte[7], out uint sid, out byte phase, out byte path, out uint low));
        Assert.Equal(0u, sid);
        Assert.Equal(0, phase);
        Assert.Equal(0, path);
        Assert.Equal(0u, low);
        Assert.False(ShortPacketCodec.TryReadHeader(ReadOnlySpan<byte>.Empty, out sid, out phase, out path, out low));
    }

    [Fact]
    public void HeaderWrites_RejectInvalidBuffersAndPaths()
    {
        Assert.Throws<ArgumentException>(() => ShortPacketCodec.WriteHeader(new byte[7], Sid, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortPacketCodec.WriteHeader(new byte[8], Sid, 16UL << 56));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortPacketCodec.WriteHeader(new byte[8], Sid, (0x7FUL << 56) | 1));
        Assert.Throws<ArgumentException>(() => ShortPacketCodec.WriteNonce(0, new byte[11]));
        Span<byte> nonce = stackalloc byte[12];
        for (int i = 0; i < nonce.Length; i++) nonce[i] = 0xCC;
        ShortPacketCodec.WriteNonce((1UL << 63) | (3UL << 56) | 0x01020304050607UL, nonce);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0x83, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07 }, nonce.ToArray());
    }

    [Fact]
    public void SealAndOpen_UseEightByteHeaderAad_AndFullCounterNonce()
    {
        ulong counter = DataCounter.Pack(1, 5, 0x00ABCDEF01230456UL);
        byte[] plaintext = { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x7F };
        using var aes = new Aes256GcmKey(Key);

        byte[] wire = ShortPacketCodec.Seal(aes, Sid, counter, plaintext);
        Assert.Equal(24, ShortPacketCodec.Overhead);
        Assert.Equal(8, ShortPacketCodec.HeaderSize);
        Assert.Equal(24 + plaintext.Length, wire.Length);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x85, 0x23, 0x04, 0x56 }, wire[..8]);

        var nonce = new byte[ProtocolConstants.NonceSize];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0x85, 0xAB, 0xCD, 0xEF, 0x01, 0x23, 0x04, 0x56 }, nonce);
        var manual = new byte[plaintext.Length];
        aes.Open(nonce, wire.AsSpan(8, plaintext.Length), wire.AsSpan(wire.Length - 16), manual, wire.AsSpan(0, 8));
        Assert.Equal(plaintext, manual);

        var opened = new byte[plaintext.Length];
        Assert.True(ShortPacketCodec.TryOpenInto(aes, Sid, counter, wire, opened, out int openedLength));
        Assert.Equal(plaintext.Length, openedLength);
        Assert.Equal(plaintext, opened);
        Assert.Equal(plaintext, ShortPacketCodec.TryOpen(aes, Sid, counter, wire));

        // Changing only the high 32 bits of the number leaves the cleartext header bits
        // untouched but must change the nonce, so authentication has to fail.
        ulong otherHighBits = counter ^ (1UL << 24);
        uint low24 = (uint)(counter & 0xFFFFFFUL);
        Assert.Equal(low24, (uint)(otherHighBits & 0xFFFFFFUL));
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, otherHighBits, wire, opened, out int failedLength));
        Assert.Equal(0, failedLength);
        Assert.Null(ShortPacketCodec.TryOpen(aes, Sid, otherHighBits, wire));
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, counter - 0x1000000UL, wire, opened, out _));
    }

    [Fact]
    public void SealInto_WritesOnlyReturnedLength_AndChecksBufferSizes()
    {
        using var aes = new Aes256GcmKey(Key);
        ulong counter = DataCounter.Pack(0, 2, 7);
        byte[] plaintext = "payload"u8.ToArray();
        var wire = new byte[ShortPacketCodec.Overhead + plaintext.Length + 5];
        Array.Fill(wire, (byte)0xA5);
        int written = ShortPacketCodec.SealInto(aes, Sid, counter, plaintext, wire);
        Assert.Equal(24 + plaintext.Length, written);
        Assert.All(wire[written..], b => Assert.Equal((byte)0xA5, b));
        Assert.Equal(plaintext, ShortPacketCodec.TryOpen(aes, Sid, counter, wire.AsSpan(0, written)));
        Assert.Throws<ArgumentException>(() => ShortPacketCodec.SealInto(aes, Sid, counter, plaintext, new byte[written - 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortPacketCodec.SealInto(aes, Sid, 16UL << 56, plaintext, new byte[ShortPacketCodec.Overhead + plaintext.Length]));
    }

    [Fact]
    public void EmptyPlaintext_RoundTripsAsHeaderAndTagOnly()
    {
        using var aes = new Aes256GcmKey(Key);
        ulong counter = DataCounter.Pack(0, 0, 0);
        byte[] wire = ShortPacketCodec.Seal(aes, Sid, counter, ReadOnlySpan<byte>.Empty);
        Assert.Equal(24, wire.Length);
        var opened = ShortPacketCodec.TryOpen(aes, Sid, counter, wire);
        Assert.NotNull(opened);
        Assert.Empty(opened!);
        Assert.True(ShortPacketCodec.TryOpenInto(aes, Sid, counter, wire, Span<byte>.Empty, out int length));
        Assert.Equal(0, length);
    }

    [Fact]
    public void Open_RejectsCorruptionWrongIdentityAndTruncation()
    {
        using var aes = new Aes256GcmKey(Key);
        ulong counter = DataCounter.Pack(0, 2, 0x123456);
        byte[] plaintext = "attack at dawn"u8.ToArray();
        byte[] wire = ShortPacketCodec.Seal(aes, Sid, counter, plaintext);
        var destination = new byte[plaintext.Length];

        byte[] badCiphertext = (byte[])wire.Clone();
        badCiphertext[ShortPacketCodec.HeaderSize] ^= 0x01;
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, counter, badCiphertext, destination, out int n));
        Assert.Equal(0, n);

        byte[] badTag = (byte[])wire.Clone();
        badTag[^1] ^= 0x01;
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, counter, badTag, destination, out n));
        Assert.Equal(0, n);

        byte[] badHeader = (byte[])wire.Clone();
        badHeader[7] ^= 0x01; // header no longer matches the chosen counter and AAD changes too
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, counter, badHeader, destination, out n));
        Assert.Equal(0, n);

        byte[] wrongSid = (byte[])wire.Clone();
        wrongSid[0] ^= 0x01;
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, counter, wrongSid, destination, out _));
        Assert.Null(ShortPacketCodec.TryOpen(aes, Sid, counter, wrongSid));

        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, counter, wire.AsSpan(0, 23), destination, out _));
        Assert.Null(ShortPacketCodec.TryOpen(aes, Sid, counter, wire.AsSpan(0, 23)));
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, counter, wire.AsSpan(0, ShortPacketCodec.HeaderSize), destination, out _));

        Assert.Throws<ArgumentException>(() => ShortPacketCodec.TryOpenInto(aes, Sid, counter, wire, new byte[plaintext.Length - 1], out _));
        Assert.Throws<ArgumentException>(() => ShortPacketCodec.TryOpenInto(aes, Sid, counter, wire.AsSpan(), wire.AsSpan(), out _));
    }

    [Fact]
    public void CounterExhaustion_IsNotAWildcard()
    {
        ulong mask = DataCounter.NumberMask;
        using var aes = new Aes256GcmKey(Key);
        ulong last = DataCounter.Pack(0, 0, mask);
        byte[] wire = ShortPacketCodec.Seal(aes, Sid, last, "last"u8);
        Assert.Equal(0xFF, wire[7]);
        Assert.True(ShortPacketCodec.TryOpenInto(aes, Sid, last, wire, new byte[4], out int n));
        Assert.Equal(4, n);
        Assert.False(ShortPacketCodec.TryOpenInto(aes, Sid, last + 1, wire, new byte[4], out _));
        Assert.Equal(mask, ShortCounterReconstruction.ReconstructNumber(last + 1, 0xFFFFFF));
        Assert.Equal(0UL, ShortCounterReconstruction.ReconstructNumber(last + 1, 0x000000));
    }

    [Theory]
    [InlineData(0x0UL, 0x000000u, 0x0UL)]
    [InlineData(0x0UL, 0xFFFFFFu, 0xFFFFFFUL)]
    [InlineData(0x01000000UL, 0x000000u, 0x01000000UL)]
    [InlineData(0x01000000UL, 0xFFFFFFu, 0x00FFFFFFUL)]
    [InlineData(0x00FFFFFFUL, 0x000000u, 0x01000000UL)]
    [InlineData(0x01000010UL, 0x000010u, 0x01000010UL)]
    [InlineData(0x01234567UL, 0x234567u, 0x01234567UL)]
    [InlineData(0x01234567UL, 0x234566u, 0x01234566UL)]
    [InlineData(0x01234567UL, 0x234568u, 0x01234568UL)]
    [InlineData(0x01234567UL, 0x244567u, 0x01244567UL)]
    [InlineData(0x01234567UL, 0x224567u, 0x01224567UL)]
    [InlineData(0x01800000UL, 0x000000u, 0x02000000UL)]
    [InlineData(0x01000000UL, 0x800000u, 0x01800000UL)]
    [InlineData(0x01000000UL, 0x900000u, 0x00900000UL)]
    [InlineData(0x02000000UL, 0xF00000u, 0x01F00000UL)]
    public void ReconstructNumber_ChoosesNearestWithTieAhead(ulong next, uint low24, ulong expected)
    {
        Assert.Equal(expected, ShortCounterReconstruction.ReconstructNumber(next, low24));
        Assert.Equal(expected, ShortCounterReconstruction.ReconstructNumber(next, low24 | 0xFF000000u));
        ulong counter = ((ulong)((byte)((1 << 7) | 5)) << 56) | expected;
        Span<byte> header = stackalloc byte[ShortPacketCodec.HeaderSize];
        ShortPacketCodec.WriteHeader(header, Sid, counter);
        Assert.True(ShortPacketCodec.TryReadHeader(header, out _, out _, out _, out uint seenLow));
        Assert.Equal(expected, ShortCounterReconstruction.ReconstructNumber(next, seenLow));
    }

    [Theory]
    [InlineData(0x00000010u, 0x0000000Fu, 24, 0x0000000Fu)]
    [InlineData(0x00000010u, 0x00000010u, 24, 0x00000010u)]
    [InlineData(0x00FFFFFFu, 0x00000000u, 24, 0x01000000u)]
    [InlineData(0x01000000u, 0x00FFFFFFu, 24, 0x00FFFFFFu)]
    [InlineData(0x0000FFFFu, 0x00000000u, 16, 0x00010000u)]
    [InlineData(0x00010000u, 0x0000FFFFu, 16, 0x0000FFFFu)]
    [InlineData(0x00010000u, 0x00008000u, 16, 0x00008000u)]
    [InlineData(0x01000000u, 0x00800000u, 24, 0x00800000u)]
    [InlineData(0x12345678u, 0xFFB45678u, 24, 0x11B45678u)]
    [InlineData(0xFFFFFFF0u, 0x00000010u, 24, 0x00000010u)]
    public void ReconstructLowBits_ChoosesNearestWithTieBehind(uint anchor, uint truncated, int bits, uint expected)
    {
        Assert.Equal(expected, ShortCounterReconstruction.ReconstructLowBits(anchor, truncated, bits));
        if (bits == 24)
        {
            Assert.Equal(expected, ShortCounterReconstruction.ReconstructSequence(anchor, truncated));
            Assert.Equal(expected, ShortCounterReconstruction.ReconstructLowBits(anchor, truncated, 24));
        }
        else
        {
            Assert.Equal(expected, ShortCounterReconstruction.ReconstructGeneration(anchor, truncated));
        }
    }

    [Fact]
    public void ReconstructLowBits_RejectsOtherWidths()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortCounterReconstruction.ReconstructLowBits(0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortCounterReconstruction.ReconstructLowBits(0, 0, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortCounterReconstruction.ReconstructLowBits(0, 0, 32));
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class TlsLookRecordTests
{
    private static byte[] FixedPsk(byte offset = 0)
    {
        byte[] psk = new byte[32];
        for (int i = 0; i < psk.Length; i++) psk[i] = (byte)(i + offset);
        return psk;
    }

    private static byte[] Packet(int inner)
    {
        byte[] packet = new byte[inner + 32];
        for (int i = 0; i < packet.Length; i++) packet[i] = (byte)(i * 7 + 3);
        packet[0] = 0x12;
        packet[1] = 0x34;
        packet[2] = 0x56;
        packet[3] = 0x78;
        return packet;
    }

    private static byte[] ReferenceWrappedRecord(byte[] psk, byte[] packet, int inner)
    {
        byte[] info = [.."tsubasa tls record hp v1"u8, 1];
        byte[] key = HMACSHA256.HashData(psk, info)[..16];
        using Aes aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        byte[] mask = new byte[16];
        aes.EncryptEcb(packet.AsSpan(inner, 16), mask, PaddingMode.None);
        byte[] record = new byte[5 + packet.Length];
        record[0] = 23;
        record[1] = 3;
        record[2] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(3, 2), (ushort)packet.Length);
        packet.CopyTo(record.AsSpan(5));
        for (int i = 0; i < inner; i++) record[5 + i] ^= mask[i];
        return record;
    }

    [Theory]
    [InlineData(false, 12)]
    [InlineData(true, 8)]
    public void Wrap_MatchesReferenceAesEcbMask_AndPreservesSample(bool shortHeaders, int inner)
    {
        byte[] psk = FixedPsk(14);
        TlsLookRecordShaper shaper = new(psk, shortHeaders);
        byte[] packet = Packet(inner);
        byte[] record = ReferenceWrappedRecord(psk, packet, inner);
        Assert.Equal(5, shaper.Overhead);
        Assert.Equal(inner, shaper.InnerHeaderLength);
        Assert.Equal(shortHeaders, shaper.ShortHeaders);
        Assert.Equal(record, shaper.Wrap(packet));
        Assert.Equal(packet.AsSpan(inner).ToArray(), record.AsSpan(5 + inner).ToArray());

        Span<byte> destination = stackalloc byte[record.Length + 8];
        destination.Fill(0xCC);
        Assert.True(shaper.TryWrap(packet, destination, out int written));
        Assert.Equal(record.Length, written);
        Assert.Equal(record, destination[..written].ToArray());
        Assert.Equal(0xCC, destination[written]);
        Assert.False(shaper.TryWrap(new byte[inner + 15], destination, out written));
        Assert.Equal(0, written);
        Assert.False(shaper.TryWrap([], destination, out written));
        Assert.Equal(0, written);
        Assert.Throws<ArgumentException>(() => shaper.Wrap(new byte[inner + 15]));
        Assert.Throws<ArgumentException>(() => shaper.TryWrap(packet, new byte[record.Length - 2], out _));
    }

    [Theory]
    [InlineData(false, 12)]
    [InlineData(true, 8)]
    public void Unwrap_RoundTrips_AndPeekReturnsSessionIdWithoutChangingInput(bool shortHeaders, int inner)
    {
        byte[] psk = FixedPsk(24);
        TlsLookRecordShaper shaper = new(psk, shortHeaders);
        byte[] packet = Packet(inner);
        byte[] record = shaper.Wrap(packet);
        byte[] copy = record.ToArray();
        Assert.True(shaper.TryUnwrap(record, out byte[]? unwrapped));
        Assert.Equal(packet, unwrapped);
        Assert.Equal(copy, record);
        Assert.True(shaper.TryPeekSessionId(record, out uint sessionId));
        Assert.Equal(0x12345678u, sessionId);
        Assert.Equal(copy, record);

        Span<byte> destination = stackalloc byte[packet.Length + 4];
        destination.Fill(0xEE);
        Assert.True(shaper.TryUnwrap(record, destination, out int written));
        Assert.Equal(packet.Length, written);
        Assert.Equal(packet, destination[..written].ToArray());
        Assert.Equal(0xEE, destination[written]);
        Assert.Equal(copy, record);
        Assert.Throws<ArgumentException>(() => shaper.TryUnwrap(record, new byte[packet.Length - 1], out _));
    }

    [Fact]
    public void InvalidRecords_AreRejected_AndPeekReportsNoSession()
    {
        TlsLookRecordShaper shaper = new(FixedPsk(34));
        byte[] valid = shaper.Wrap(Packet(12));
        byte[] wrongType = valid.ToArray();
        wrongType[0] = 22;
        byte[] wrongVersion = valid.ToArray();
        wrongVersion[1] = 2;
        byte[] zeroLength = valid.ToArray();
        zeroLength[3] = 0;
        zeroLength[4] = 0;
        byte[] wrongLength = valid.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(wrongLength.AsSpan(3), (ushort)(valid.Length - 5 + 1));
        byte[] tooShortBody = new byte[5 + 27];
        tooShortBody[0] = 23;
        tooShortBody[1] = 3;
        tooShortBody[2] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(tooShortBody.AsSpan(3), 27);
        byte[][] invalid =
        [
            [], [23], [23, 3, 3, 0], [23, 3, 3, 0, 0], [23, 3, 3, 0, 1, 0],
            valid[..(valid.Length - 1)], [..valid, 0], wrongType, wrongVersion, zeroLength, wrongLength, tooShortBody,
        ];
        foreach (byte[] record in invalid)
        {
            Assert.False(shaper.TryUnwrap(record, out byte[]? packet), $"record {Convert.ToHexString(record)}");
            Assert.Null(packet);
            Assert.False(shaper.TryPeekSessionId(record, out uint sessionId));
            Assert.Equal(0u, sessionId);
        }
        Assert.Throws<ArgumentException>(() => new TlsLookRecordShaper(new byte[31]));
    }

    [Fact]
    public void Coalescer_HoldsUntilPush_ThenSplitsCompleteTlsRecordsIncludingHeaders()
    {
        byte[] psk = FixedPsk(44);
        TlsLookRecordShaper shaper = new(psk);
        byte[] first = shaper.Wrap(Packet(12));
        byte[] second = shaper.Wrap(Packet(40));
        byte[] third = shaper.Wrap(Packet(20));
        TlsLookRecordCoalescer coalescer = new();
        coalescer.Push(first, push: false);
        Assert.Equal(first.Length, coalescer.BufferedBytes);
        Assert.Equal(0, coalescer.QueuedRecords);
        Assert.False(coalescer.TryRead(out _));
        coalescer.Push(second, push: false);
        Assert.Equal(first.Length + second.Length, coalescer.BufferedBytes);
        coalescer.Push(third, push: true);
        Assert.Equal(0, coalescer.BufferedBytes);
        Assert.Equal(3, coalescer.QueuedRecords);
        Assert.True(coalescer.TryRead(out byte[]? gotFirst));
        Assert.True(coalescer.TryRead(out byte[]? gotSecond));
        Assert.True(coalescer.TryRead(out byte[]? gotThird));
        Assert.Equal(first, gotFirst);
        Assert.Equal(second, gotSecond);
        Assert.Equal(third, gotThird);
        Assert.False(coalescer.TryRead(out _));
        Assert.Equal(first.Length, shaper.Wrap(Packet(12)).Length);
    }

    [Fact]
    public void Coalescer_SplitsRecordAcrossSegments_AndPreservesNonTlsTailAsOne()
    {
        byte[] psk = FixedPsk(54);
        TlsLookRecordShaper shaper = new(psk);
        byte[] first = shaper.Wrap(Packet(12));
        byte[] second = shaper.Wrap(Packet(32));
        byte[] tail = [0x99, 0x88, 0x77, 0x66, 0x55, 0x44];
        byte[] run = [..first, ..second, ..tail];
        TlsLookRecordCoalescer coalescer = new();
        coalescer.Push(run.AsSpan(0, 9), push: false);
        coalescer.Push(run.AsSpan(9, 20), push: false);
        Assert.Equal(0, coalescer.QueuedRecords);
        coalescer.Push(run.AsSpan(29), push: true);
        Assert.Equal(3, coalescer.QueuedRecords);
        Assert.True(coalescer.TryRead(out byte[]? gotFirst));
        Assert.True(coalescer.TryRead(out byte[]? gotSecond));
        Assert.True(coalescer.TryRead(out byte[]? gotTail));
        Assert.Equal(first, gotFirst);
        Assert.Equal(second, gotSecond);
        Assert.Equal(tail, gotTail);
        Assert.False(coalescer.TryRead(out _));
    }

    [Fact]
    public void Coalescer_EmptyPushCompletesPendingNonTlsRun_AsOnePayload()
    {
        TlsLookRecordCoalescer coalescer = new();
        coalescer.Push([1, 2, 3], push: false);
        coalescer.Push([4, 5], push: false);
        Assert.Equal(5, coalescer.BufferedBytes);
        coalescer.Push([], push: true);
        Assert.True(coalescer.TryRead(out byte[]? got));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, got);
        Assert.False(coalescer.TryRead(out _));
        coalescer.Push([], push: true);
        Assert.Equal(0, coalescer.QueuedRecords);
        coalescer.Push([], push: false);
        Assert.Equal(0, coalescer.BufferedBytes);
        Assert.Equal(0, coalescer.QueuedRecords);
    }

    [Fact]
    public void Coalescer_RecordDeclaredLongerThanRun_IsNotSplitOrTrimmed()
    {
        TlsLookRecordCoalescer coalescer = new();
        byte[] partial = [23, 3, 3, 0, 100, 1, 2, 3, 4, 5, 6, 7];
        coalescer.Push(partial, push: true);
        Assert.True(coalescer.TryRead(out byte[]? got));
        Assert.Equal(partial, got);
        Assert.False(coalescer.TryRead(out _));
        byte[] wrongVersion = [23, 3, 2, 0, 4, 1, 2, 3, 4, 5, 6];
        coalescer.Push(wrongVersion, push: true);
        Assert.True(coalescer.TryRead(out got));
        Assert.Equal(wrongVersion, got);
    }

    [Fact]
    public void Coalescer_CompleteSingleRecord_AndReset_BehavePredictably()
    {
        TlsLookRecordShaper shaper = new(FixedPsk(64));
        byte[] record = shaper.Wrap(Packet(12));
        TlsLookRecordCoalescer coalescer = new();
        coalescer.Push(record, push: true);
        Assert.Equal(1, coalescer.QueuedRecords);
        coalescer.Push([1, 2], push: false);
        Assert.Equal(2, coalescer.BufferedBytes);
        coalescer.Reset();
        Assert.Equal(0, coalescer.BufferedBytes);
        Assert.Equal(0, coalescer.QueuedRecords);
        Assert.False(coalescer.TryRead(out _));
        coalescer.Push(record, push: true);
        Assert.True(coalescer.TryRead(out byte[]? got));
        Assert.Equal(record, got);
        Assert.Equal(0, coalescer.BufferedBytes);
    }

    [Fact]
    public void Coalescer_EnforcesPendingRunLimit_WithoutLosingAlreadyBufferedBytes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TlsLookRecordCoalescer(4));
        TlsLookRecordCoalescer coalescer = new(10);
        Assert.Equal(10, coalescer.MaxBufferedBytes);
        coalescer.Push([1, 2, 3, 4, 5], push: false);
        Assert.Throws<InvalidDataException>(() => coalescer.Push([6, 7, 8, 9, 10, 11], push: false));
        Assert.Equal(5, coalescer.BufferedBytes);
        Assert.Equal(0, coalescer.QueuedRecords);
        Assert.Throws<InvalidDataException>(() => coalescer.Push(new byte[11], push: true));
        Assert.Equal(5, coalescer.BufferedBytes);
        coalescer.Push([6, 7, 8, 9, 10], push: true);
        Assert.True(coalescer.TryRead(out byte[]? got));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, got);
        Assert.Equal(0, coalescer.BufferedBytes);
    }
}

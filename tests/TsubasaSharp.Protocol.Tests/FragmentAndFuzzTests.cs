namespace TsubasaSharp.Protocol.Tests;

public sealed class FragmentAndFuzzTests
{
    private static TunnelFrame FragFrame(ushort msgId = 1, uint seq = 1, ushort offset = 0, ushort total = 0, byte[]? data = null)
    {
        data ??= Array.Empty<byte>();
        var plaintext = TunnelFrameCodec.BuildFrag(msgId, seq, offset, total, data);
        var parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        Assert.True(parsed.Success);
        return parsed.Frame!;
    }

    [Fact]
    public void Reassembler_OutOfOrderFragments_CompletesOnceAndReleasesBuffer()
    {
        var reassembler = new FragmentReassembler();
        var message = Enumerable.Range(0, 300).Select(i => (byte)(i * 7)).ToArray();
        var f0 = ReassemblerTestHelpers.FragmentFrame(reassembler, message, msgId: 0x1234, seq: 0x55667788, offset: 0, length: 100);
        var f1 = ReassemblerTestHelpers.FragmentFrame(reassembler, message, msgId: 0x1234, seq: 0x55667788, offset: 100, length: 100);
        var f2 = ReassemblerTestHelpers.FragmentFrame(reassembler, message, msgId: 0x1234, seq: 0x55667788, offset: 200, length: 100);

        Assert.False(reassembler.TryPush(f2, out var secondMessage));
        Assert.Null(secondMessage);
        Assert.Equal(1, reassembler.Count);
        Assert.Equal(300, reassembler.BufferedBytes);
        Assert.False(reassembler.TryPush(f0, out _));
        Assert.True(reassembler.TryPush(f1, out var complete));
        Assert.Equal(message, complete);
        Assert.Equal(0, reassembler.Count);
        Assert.Equal(0, reassembler.BufferedBytes);
        // No second completion from a duplicate.
        Assert.False(reassembler.TryPush(f1, out var again));
        Assert.Null(again);
    }

    [Fact]
    public void Reassembler_OverlapsCountOnce_FirstByteWins()
    {
        var reassembler = new FragmentReassembler();
        Assert.False(reassembler.TryPush(FragFrame(msgId: 7, seq: 1, offset: 0, total: 8, data: "ABCD"u8.ToArray()), out _));
        // Overlapping bytes 2..3 carry different values and must not overwrite the first fragment.
        Assert.False(reassembler.TryPush(FragFrame(msgId: 7, seq: 1, offset: 2, total: 8, data: "XXEF"u8.ToArray()), out _));
        Assert.Equal(8, reassembler.BufferedBytes); // counted once, not 10
        Assert.True(reassembler.TryPush(FragFrame(msgId: 7, seq: 1, offset: 6, total: 8, data: "GH"u8.ToArray()), out var message));
        Assert.Equal("ABCDEFGH"u8.ToArray(), message);
        Assert.Equal(0, reassembler.Count);
    }

    [Fact]
    public void Reassembler_SequenceOrTotalChangeReplacesPartial_TotalZeroCompletesEmpty()
    {
        var reassembler = new FragmentReassembler();
        Assert.False(reassembler.TryPush(FragFrame(msgId: 9, seq: 1, offset: 0, total: 10, data: "AAAAA"u8.ToArray()), out _));
        Assert.False(reassembler.TryPush(FragFrame(msgId: 9, seq: 2, offset: 5, total: 10, data: "BBBBB"u8.ToArray()), out _));
        Assert.Equal(10, reassembler.BufferedBytes); // old buffer was replaced
        Assert.True(reassembler.TryPush(FragFrame(msgId: 9, seq: 2, offset: 0, total: 10, data: "CCCCC"u8.ToArray()), out var message));
        Assert.Equal("CCCCCBBBBB"u8.ToArray(), message);

        Assert.False(reassembler.TryPush(FragFrame(msgId: 10, seq: 1, offset: 0, total: 4, data: "AB"u8.ToArray()), out _));
        Assert.Equal(1, reassembler.Count);
        Assert.True(reassembler.TryPush(FragFrame(msgId: 10, seq: 1, offset: 0, total: 0), out var empty));
        Assert.NotNull(empty);
        Assert.Empty(empty!);
        Assert.Equal(0, reassembler.Count);
        Assert.Equal(0, reassembler.BufferedBytes);

        // Total change also invalidates the old partial.
        Assert.False(reassembler.TryPush(FragFrame(msgId: 11, seq: 1, offset: 0, total: 6, data: "ABCD"u8.ToArray()), out _));
        Assert.True(reassembler.TryPush(FragFrame(msgId: 11, seq: 1, offset: 0, total: 4, data: "WXYZ"u8.ToArray()), out var changed));
        Assert.Equal("WXYZ"u8.ToArray(), changed); // the new total=4 is satisfied immediately
        Assert.Equal(0, reassembler.Count);
    }

    [Fact]
    public void Reassembler_IgnoresOtherFramesAndRejectsInvalidBounds()
    {
        var reassembler = new FragmentReassembler();
        Assert.False(reassembler.TryPush(null, out _));
        var dataPlaintext = TunnelFrameCodec.BuildData("hello"u8, 5u);
        Assert.False(reassembler.TryPush(TunnelFrameCodec.ParsePlaintext(dataPlaintext).Frame, out _));
        var unknown = new TunnelFrame { Type = 0x21, IsKnownType = false, Data = new byte[5] };
        Assert.False(reassembler.TryPush(unknown, out _));

        var badOffset = new TunnelFrame { Type = (byte)TunnelFrameType.Frag, IsKnownType = true, MessageId = 1, Seq = 1, Offset = 8, Total = 10, Data = new byte[3] };
        Assert.False(reassembler.TryPush(badOffset, out _));
        Assert.Equal(0, reassembler.Count);
        Assert.Equal(0, reassembler.BufferedBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FragmentReassembler(maxInFlight: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FragmentReassembler(maxBufferedBytes: -1));
    }

    [Fact]
    public void Reassembler_EnforcesCountAndByteBudgets_EvictingOldest()
    {
        var reassembler = new FragmentReassembler(maxInFlight: 2, maxBufferedBytes: 100);
        Assert.False(reassembler.TryPush(FragFrame(msgId: 1, seq: 1, offset: 0, total: 10, data: new byte[4]), out _));
        Assert.False(reassembler.TryPush(FragFrame(msgId: 2, seq: 1, offset: 0, total: 10, data: new byte[4]), out _));
        Assert.Equal(2, reassembler.Count);
        Assert.Equal(20, reassembler.BufferedBytes);
        // Third message evicts the oldest (msgId 1).
        Assert.False(reassembler.TryPush(FragFrame(msgId: 3, seq: 1, offset: 0, total: 10, data: new byte[4]), out _));
        Assert.Equal(2, reassembler.Count);
        Assert.Equal(20, reassembler.BufferedBytes);
        Assert.False(reassembler.TryPush(FragFrame(msgId: 1, seq: 1, offset: 4, total: 10, data: new byte[6]), out _));
        Assert.True(reassembler.TryPush(FragFrame(msgId: 3, seq: 1, offset: 4, total: 10, data: new byte[6]), out var thirdMessage));
        Assert.Equal(10, thirdMessage!.Length);
        Assert.Equal(1, reassembler.Count);

        // Byte budget: a message larger than the remaining budget evicts older partials first.
        var small = new FragmentReassembler(maxInFlight: 4, maxBufferedBytes: 25);
        Assert.False(small.TryPush(FragFrame(msgId: 1, seq: 1, offset: 0, total: 10, data: new byte[4]), out _));
        Assert.False(small.TryPush(FragFrame(msgId: 2, seq: 1, offset: 0, total: 10, data: new byte[4]), out _));
        Assert.False(small.TryPush(FragFrame(msgId: 3, seq: 1, offset: 0, total: 15, data: new byte[4]), out _));
        Assert.True(small.BufferedBytes <= 25);
        Assert.Equal(2, small.Count); // 10 reserved bytes evicted (oldest only); msg 2 + msg 3 fit in 25
        Assert.Equal(25, small.BufferedBytes);
        // A message that can never fit is rejected without allocating or throwing.
        Assert.False(small.TryPush(FragFrame(msgId: 4, seq: 1, offset: 0, total: 30, data: new byte[4]), out _));
        Assert.True(small.BufferedBytes <= 25);
        small.Clear();
        Assert.Equal(0, small.Count);
        Assert.Equal(0, small.BufferedBytes);
    }

    [Fact]
    public void RandomBytes_NeverThrowFromParsersHandshakeResponderSessionOrReassembler()
    {
        var rng = new Random(0x5EED_2026);
        var psk = TestData.Fill(0x5A, 32);
        var eph = TestData.Fill(0x33, 32);
        var responder = new HandshakeResponder(psk);
        using var session = Session.CreateFromKeys(0x12345678u, false, 2, 0, 0, TestData.Fill(0x11, 32), TestData.Fill(0x22, 32));
        var reassembler = new FragmentReassembler(maxInFlight: 4, maxBufferedBytes: 4096);

        for (int i = 0; i < 1200; i++)
        {
            var length = rng.Next(0, 420);
            var bytes = new byte[length];
            rng.NextBytes(bytes);
            if (i % 3 == 0 && length >= 4) Array.Clear(bytes, 0, 4); // route to deeper handshake paths

            _ = FieldCodec.DecodeFields(bytes);
            var parsed = TunnelFrameCodec.ParsePlaintext(bytes);
            if (!parsed.Success) Assert.Null(parsed.Frame);

            var initError = HandshakeCodec.TryParseInit(bytes, psk, out _);
            Assert.True(Enum.IsDefined(initError));
            var responseError = HandshakeCodec.TryParseResponse(bytes, psk, eph, out _);
            Assert.True(Enum.IsDefined(responseError));
            var accepted = responder.Accept(bytes, TestData.Now);
            accepted.Session?.Dispose();
            Assert.True(Enum.IsDefined(accepted.Error));
            if (accepted.Error != HandshakeError.None) Assert.Null(accepted.Session);

            var wire = bytes;
            if (i % 4 == 0 && length >= 12)
            {
                // Match the session id so random packets reach path/phase/AEAD validation.
                wire = (byte[])bytes.Clone();
                wire[0] = 0x12; wire[1] = 0x34; wire[2] = 0x56; wire[3] = 0x78;
            }
            var opened = session.Open(wire);
            Assert.True(Enum.IsDefined(opened.Status));
            if (opened.Status != SessionOpenStatus.Ok) Assert.Null(opened.Plaintext);

            var frame = new TunnelFrame
            {
                Type = (byte)rng.Next(0, 8),
                IsKnownType = rng.Next(0, 2) == 0,
                MessageId = (ushort)rng.Next(0, 8),
                Seq = (uint)rng.Next(0, 3),
                Offset = (ushort)rng.Next(0, 300),
                Total = (ushort)rng.Next(0, 300),
                Data = new byte[rng.Next(0, 64)],
            };
            _ = reassembler.TryPush(frame, out _);
            Assert.True(reassembler.BufferedBytes <= reassembler.MaxBufferedBytes);
            Assert.True(reassembler.Count <= reassembler.MaxInFlight);
        }
    }
}

internal static class ReassemblerTestHelpers
{
    public static TunnelFrame FragmentFrame(FragmentReassembler reassembler, byte[] message, ushort msgId, uint seq, int offset, int length)
    {
        var slice = message.AsSpan(offset, length).ToArray();
        var plaintext = TunnelFrameCodec.BuildFrag(msgId, seq, (ushort)offset, (ushort)message.Length, slice);
        var parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        Assert.True(parsed.Success);
        return parsed.Frame!;
    }
}

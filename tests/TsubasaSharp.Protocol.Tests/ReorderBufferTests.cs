namespace TsubasaSharp.Protocol.Tests;

public sealed class ReorderBufferTests
{
    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
    private static byte[] P(byte value) => new[] { value };
    private static byte[] Bytes(params byte[] values) => values;

    [Fact]
    public void Constructor_FloorsDepthToEightAndHoldToOneMillisecond()
    {
        var zero = new ReorderBuffer(0, 0, TimeSpan.Zero);
        Assert.Equal(8, zero.Capacity);
        var nine = new ReorderBuffer(0, 9, TimeSpan.Zero);
        Assert.Equal(16, nine.Capacity);
        var power = new ReorderBuffer(0, 256, Ms(40));
        Assert.Equal(256, power.Capacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReorderBuffer(0, ReorderBuffer.MaximumCapacity + 1, Ms(1)));

        var emitted = new List<byte[]>();
        var t0 = Ms(100);
        zero.Push(1, P(1), t0, emitted);
        Assert.Equal(1, zero.Pending);
        Assert.Equal(t0 + Ms(1), zero.Deadline);
        zero.Release(t0 + TimeSpan.FromTicks(9999), emitted);
        Assert.Empty(emitted);
        zero.Release(t0 + Ms(1), emitted);
        Assert.Equal(new[] { P(1) }, emitted);
        Assert.Equal(0, zero.Pending);
        Assert.Equal(TimeSpan.Zero, zero.Deadline);
    }

    [Fact]
    public void InOrder_EmitsImmediately_AndDeliveredDuplicatesAreIgnored()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        var emitted = new List<byte[]>();
        var t = Ms(1);
        buffer.Push(0, P(0), t, emitted);
        Assert.Equal(new[] { P(0) }, emitted);
        Assert.Equal(0, buffer.Pending);
        Assert.Equal(TimeSpan.Zero, buffer.Deadline);
        buffer.Push(0, P(99), t, emitted);
        buffer.Push(1, P(1), t, emitted);
        buffer.Push(0, P(99), t, emitted);
        buffer.AcceptLate(Ms(1000));
        buffer.Push(0, P(99), t, emitted);
        Assert.Equal(new[] { P(0), P(1) }, emitted);
        Assert.Equal(0, buffer.Pending);
    }

    [Fact]
    public void OutOfOrder_HeldUntilGapFilled_AndHeldDuplicateDoesNotReplaceFirst()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        var emitted = new List<byte[]>();
        var t0 = Ms(100);
        buffer.Push(2, P(2), t0, emitted);
        Assert.Empty(emitted);
        Assert.Equal(1, buffer.Pending);
        Assert.Equal(t0 + Ms(10), buffer.Deadline);
        buffer.Push(2, P(99), t0 + Ms(1), emitted);
        Assert.Equal(1, buffer.Pending);
        Assert.Equal(t0 + Ms(10), buffer.Deadline);
        buffer.Push(0, P(0), t0 + Ms(2), emitted);
        Assert.Equal(new[] { P(0) }, emitted);
        Assert.Equal(1, buffer.Pending);
        Assert.Equal(t0 + Ms(10), buffer.Deadline);
        buffer.Push(1, P(1), t0 + Ms(3), emitted);
        Assert.Equal(new[] { P(0), P(1), P(2) }, emitted);
        Assert.Equal(0, buffer.Pending);
        Assert.Equal(TimeSpan.Zero, buffer.Deadline);
    }

    [Fact]
    public void Release_WaitsForDeadline_ThenSkipsGapsAndRecalculatesDeadline()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        var emitted = new List<byte[]>();
        buffer.Push(1, P(1), Ms(10), emitted);
        Assert.Equal(Ms(20), buffer.Deadline);
        buffer.Release(Ms(19.999), emitted);
        Assert.Empty(emitted);
        buffer.Release(Ms(20), emitted);
        Assert.Equal(new[] { P(1) }, emitted);
        Assert.Equal(0, buffer.Pending);

        buffer.Push(3, P(3), Ms(30), emitted);
        buffer.Push(5, P(5), Ms(40), emitted);
        Assert.Equal(Ms(40), buffer.Deadline);
        buffer.Release(Ms(40), emitted);
        Assert.Equal(new[] { P(1), P(3) }, emitted);
        Assert.Equal(1, buffer.Pending);
        Assert.Equal(Ms(50), buffer.Deadline);
        buffer.Release(Ms(49.999), emitted);
        Assert.Equal(new[] { P(1), P(3) }, emitted);
        buffer.Release(Ms(50), emitted);
        Assert.Equal(new[] { P(1), P(3), P(5) }, emitted);
        Assert.Equal(0, buffer.Pending);
        Assert.Equal(TimeSpan.Zero, buffer.Deadline);
    }

    [Fact]
    public void Release_ResetsSinceToEarliestArrivalOfRemainingHeldData()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        var emitted = new List<byte[]>();
        buffer.Push(2, P(2), Ms(0), emitted);
        buffer.Push(1, P(1), Ms(5), emitted);
        buffer.Push(4, P(4), Ms(9), emitted);
        Assert.Equal(Ms(10), buffer.Deadline);
        buffer.Release(Ms(10), emitted);
        Assert.Equal(new[] { P(1), P(2) }, emitted);
        Assert.Equal(1, buffer.Pending);
        Assert.Equal(Ms(19), buffer.Deadline);
        buffer.Release(Ms(18.999), emitted);
        Assert.Equal(new[] { P(1), P(2) }, emitted);
        buffer.Release(Ms(19), emitted);
        Assert.Equal(new[] { P(1), P(2), P(4) }, emitted);
        Assert.Equal(0, buffer.Pending);
    }

    [Fact]
    public void Release_EmitsAllOverdueGapsInOneCall()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        var emitted = new List<byte[]>();
        buffer.Push(1, P(1), Ms(0), emitted);
        buffer.Push(3, P(3), Ms(100), emitted);
        buffer.Push(5, P(5), Ms(105), emitted);
        buffer.Release(Ms(200), emitted);
        Assert.Equal(new[] { P(1), P(3), P(5) }, emitted);
        Assert.Equal(0, buffer.Pending);
        buffer.Release(Ms(1000), emitted);
        Assert.Equal(3, emitted.Count);
    }

    [Fact]
    public void FarAheadSequence_SkipsAndFlushesFilledSlotsOnItsPath()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(1000));
        buffer.AcceptLate(Ms(1000));
        var emitted = new List<byte[]>();
        buffer.Push(2, P(2), Ms(0), emitted);
        buffer.Push(10, P(10), Ms(1), emitted);
        Assert.Equal(new[] { P(2) }, emitted);
        Assert.Equal(1, buffer.Pending);
        Assert.Equal(Ms(1001), buffer.Deadline);
        // 0 and 1 were skipped before 2 was emitted early; they can arrive late,
        // but the already-delivered 2 is not in the skipped history.
        buffer.Push(0, P(0), Ms(2), emitted);
        buffer.Push(1, P(1), Ms(2), emitted);
        buffer.Push(2, P(99), Ms(2), emitted);
        Assert.Equal(new[] { P(2), P(0), P(1) }, emitted);
        Assert.Equal(1, buffer.Pending);
    }

    [Fact]
    public void RingDepth_AcceptsSequenceAtRingEdgeAfterSkippingTheStart()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(100));
        var emitted = new List<byte[]>();
        buffer.Push(8, P(8), Ms(0), emitted);
        Assert.Empty(emitted);
        Assert.Equal(1, buffer.Pending);
        for (byte seq = 1; seq <= 7; seq++)
            buffer.Push(seq, P(seq), Ms(1), emitted);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => P((byte)i)), emitted);
        Assert.Equal(0, buffer.Pending);
    }

    [Fact]
    public void Modulo32Wrap_ReordersAcrossZeroAndReleaseSkipsAcrossZero()
    {
        var start = uint.MaxValue - 1;
        var buffer = new ReorderBuffer(start, 8, Ms(10));
        var emitted = new List<byte[]>();
        buffer.Push(start, P(1), Ms(0), emitted);
        buffer.Push(uint.MaxValue, P(2), Ms(1), emitted);
        buffer.Push(0, P(3), Ms(2), emitted);
        buffer.Push(3, P(6), Ms(3), emitted);
        buffer.Push(1, P(4), Ms(4), emitted);
        Assert.Equal(new[] { P(1), P(2), P(3), P(4) }, emitted);
        Assert.Equal(1, buffer.Pending);
        buffer.Push(2, P(5), Ms(5), emitted);
        Assert.Equal(new[] { P(1), P(2), P(3), P(4), P(5), P(6) }, emitted);
        Assert.Equal(0, buffer.Pending);

        var wrap = new ReorderBuffer(uint.MaxValue, 8, Ms(10));
        wrap.AcceptLate(Ms(1000));
        var late = new List<byte[]>();
        wrap.Push(1, P(1), Ms(0), late);
        wrap.Release(Ms(10), late);
        Assert.Equal(new[] { P(1) }, late);
        wrap.Push(0, P(0), Ms(20), late);
        wrap.Push(uint.MaxValue, P(9), Ms(20), late);
        Assert.Equal(new[] { P(1), P(0), P(9) }, late);
    }

    [Fact]
    public void AcceptLate_DefaultDropsLate_WindowEmitsOnceAtBoundary()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        var emitted = new List<byte[]>();
        buffer.Push(1, P(1), Ms(0), emitted);
        buffer.Release(Ms(10), emitted);
        buffer.Push(0, P(0), Ms(10), emitted);
        Assert.Equal(new[] { P(1) }, emitted);

        var lateBuffer = new ReorderBuffer(0, 8, Ms(10));
        lateBuffer.AcceptLate(Ms(100));
        var late = new List<byte[]>();
        lateBuffer.Push(1, P(1), Ms(0), late);
        lateBuffer.Release(Ms(10), late);
        lateBuffer.Push(0, P(0), Ms(110), late);
        Assert.Equal(new[] { P(1), P(0) }, late);
        lateBuffer.Push(0, P(77), Ms(110), late);
        lateBuffer.Push(1, P(77), Ms(110), late);
        Assert.Equal(2, late.Count);

        var expired = new ReorderBuffer(0, 8, Ms(10));
        expired.AcceptLate(Ms(100));
        var expiredEmitted = new List<byte[]>();
        expired.Push(1, P(1), Ms(0), expiredEmitted);
        expired.Release(Ms(10), expiredEmitted);
        expired.Push(0, P(0), Ms(110) + TimeSpan.FromTicks(1), expiredEmitted);
        Assert.Equal(new[] { P(1) }, expiredEmitted);
    }

    [Fact]
    public void AcceptLate_NonPositiveWindowClearsSkippedMemory()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        buffer.AcceptLate(Ms(1000));
        var emitted = new List<byte[]>();
        buffer.Push(1, P(1), Ms(0), emitted);
        buffer.Release(Ms(10), emitted);
        buffer.AcceptLate(TimeSpan.Zero);
        buffer.Push(0, P(0), Ms(20), emitted);
        Assert.Equal(new[] { P(1) }, emitted);
        buffer.AcceptLate(Ms(1000));
        buffer.Push(3, P(3), Ms(30), emitted);
        buffer.Release(Ms(40), emitted);
        buffer.Push(2, P(2), Ms(50), emitted);
        Assert.Equal(new[] { P(1), P(3), P(2) }, emitted);
    }

    [Fact]
    public void SkippedHistory_IsBoundedToFourRingSizes()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(1));
        buffer.AcceptLate(Ms(1000));
        var emitted = new List<byte[]>();
        buffer.Push(40, P(40), Ms(0), emitted);
        Assert.Empty(emitted);
        buffer.Push(0, P(0), Ms(1), emitted);
        buffer.Push(1, P(1), Ms(1), emitted);
        buffer.Push(32, P(32), Ms(1), emitted);
        Assert.Equal(new[] { P(1), P(32) }, emitted);
        Assert.Equal(1, buffer.Pending);
    }

    [Fact]
    public void Reset_ClearsPendingAndSkippedButRetainsConfiguration()
    {
        var buffer = new ReorderBuffer(10, 8, Ms(10));
        buffer.AcceptLate(Ms(100));
        var emitted = new List<byte[]>();
        buffer.Push(20, P(20), Ms(0), emitted);
        Assert.Equal(1, buffer.Pending);
        buffer.Reset();
        Assert.Equal(0, buffer.Pending);
        Assert.Equal(TimeSpan.Zero, buffer.Deadline);
        Assert.Equal(8, buffer.Capacity);

        buffer.Push(12, P(12), Ms(1), emitted);
        buffer.Push(10, P(10), Ms(1), emitted);
        buffer.Push(10, P(99), Ms(1), emitted);
        buffer.Push(11, P(11), Ms(1), emitted);
        buffer.Push(12, P(99), Ms(1), emitted);
        Assert.Equal(new[] { P(10), P(11), P(12) }, emitted);
        Assert.Equal(0, buffer.Pending);

        // Late-delivery setting is retained after Reset.
        buffer.Push(15, P(15), Ms(5), emitted);
        Assert.Equal(Ms(15), buffer.Deadline);
        buffer.Release(Ms(15), emitted);
        buffer.Push(13, P(13), Ms(16), emitted);
        Assert.Equal(new[] { P(10), P(11), P(12), P(15), P(13) }, emitted);
    }

    [Fact]
    public void EmptyPayload_IsPreservedAndDuplicatesUseSequenceNotContent()
    {
        var buffer = new ReorderBuffer(0, 8, Ms(10));
        var emitted = new List<byte[]>();
        byte[] empty = Array.Empty<byte>();
        buffer.Push(0, empty, Ms(0), emitted);
        Assert.Single(emitted);
        Assert.Same(empty, emitted[0]);
        buffer.Push(0, P(1), Ms(0), emitted);
        Assert.Single(emitted);
        buffer.Push(2, empty, Ms(0), emitted);
        buffer.Push(2, P(2), Ms(1), emitted);
        buffer.Push(1, P(1), Ms(2), emitted);
        Assert.Equal(3, emitted.Count);
        Assert.Equal(new byte[] { 1 }, emitted[1]);
        Assert.Same(empty, emitted[2]);
        Assert.Equal(0, buffer.Pending);
    }

    [Fact]
    public void LateSequenceBeyondSignedHalfRangeOfHeadIsDropped()
    {
        var buffer = new ReorderBuffer(100, 8, Ms(1000));
        buffer.AcceptLate(Ms(5000));
        var emitted = new List<byte[]>();
        buffer.Push(99, P(99), Ms(0), emitted);
        buffer.Push(100, P(100), Ms(0), emitted);
        Assert.Equal(new[] { P(100) }, emitted);
        // uint subtraction cast to int32: exactly half the sequence space behind
        // the head is negative and therefore treated as already past, not ahead.
        buffer.Push(unchecked(101u + 0x80000000u), P(1), Ms(0), emitted);
        buffer.Push(101, P(101), Ms(0), emitted);
        Assert.Equal(new[] { P(100), P(101) }, emitted);
    }
}

using TsubasaSharp.Carrier;
using Xunit;

namespace TsubasaSharp.Carrier.Tests;

public sealed class AutoWireMathTests
{
    [Fact]
    public void Span_UsesAllBytesAndOnlyPositiveRtts()
    {
        AutoTick[] ticks = [new(1000, 0), new(1200, 130), new(900, 0), new(1100, 120)];

        (AutoTick lo, AutoTick hi) = AutoWireMath.Span(ticks);

        Assert.Equal(new AutoTick(900, 120), lo);
        Assert.Equal(new AutoTick(1200, 130), hi);
    }

    [Fact]
    public void Span_NoPositiveRtts_ReportsZeroRtt()
    {
        AutoTick[] ticks = [new(100, 0), new(200, -5)];

        (AutoTick lo, AutoTick hi) = AutoWireMath.Span(ticks);

        Assert.Equal(new AutoTick(100, 0), lo);
        Assert.Equal(new AutoTick(200, 0), hi);
    }

    [Fact]
    public void Span_Empty_Throws()
    {
        AutoTick[] empty = [];
        Assert.Throws<InvalidOperationException>(() => { AutoWireMath.Span(empty); });
    }

    [Fact]
    public void IsBetter_Bytes_MustBeStrictlyAboveMostPlusSpread()
    {
        AutoTick lo = new(1000, 0);
        AutoTick hi = new(1200,0);

        Assert.False(AutoWireMath.IsBetter(new AutoTick(1400, 0), lo, hi));
        Assert.True(AutoWireMath.IsBetter(new AutoTick(1401, 0), lo, hi));
    }

    [Fact]
    public void IsBetter_Rtt_MustBeStrictlyBelowLeastMinusSpreadAndPositive()
    {
        AutoTick lo = new(1000, 100);
        AutoTick hi = new(1200, 130);

        Assert.True(AutoWireMath.IsBetter(new AutoTick(1000, 69), lo, hi));
        Assert.False(AutoWireMath.IsBetter(new AutoTick(1000, 70), lo, hi));
        Assert.False(AutoWireMath.IsBetter(new AutoTick(1000, 0), lo, hi));
        Assert.False(AutoWireMath.IsBetter(new AutoTick(999, 1), lo, hi));
        Assert.True(AutoWireMath.IsBetter(new AutoTick(1200, 69), lo, hi));
        Assert.True(AutoWireMath.IsBetter(new AutoTick(1401, 0), lo, hi));
    }

    [Fact]
    public void IsBetter_Rtt_UnavailableWithoutPositiveBaseline_IsNotBetter()
    {
        AutoTick lo = new(1000, 0);
        AutoTick hi = new(1200, 130);

        Assert.False(AutoWireMath.IsBetter(new AutoTick(1100, 1), lo, hi));
        Assert.True(AutoWireMath.IsBetter(new AutoTick(1401, 0), lo, hi));
    }

    [Fact]
    public void IsBetter_Rtt_InternalSpreadAllowsOnlyStrictImprovement()
    {
        AutoTick lo = new(1000, 100);
        AutoTick hi = new(1200, 130);

        // Spread = 30. 69 + 30 < 100, while 70 + 30 == 100.
        Assert.True(AutoWireMath.IsBetter(new AutoTick(1000, 69), lo, hi));
        Assert.False(AutoWireMath.IsBetter(new AutoTick(1000, 70), lo, hi));
    }

    [Fact]
    public void IsWorse_BytesBelowLeastOrRttAboveMostWithinByteBand()
    {
        AutoTick lo = new(1000, 100);
        AutoTick hi = new(1200, 130);

        Assert.True(AutoWireMath.IsWorse(new AutoTick(999, 0), lo, hi));
        Assert.False(AutoWireMath.IsWorse(new AutoTick(1000, 130), lo, hi));
        Assert.True(AutoWireMath.IsWorse(new AutoTick(1200, 131), lo, hi));
        Assert.False(AutoWireMath.IsWorse(new AutoTick(1201, 999), lo, hi));
        Assert.False(AutoWireMath.IsWorse(new AutoTick(1100, 0), lo, hi));
        Assert.False(AutoWireMath.IsWorse(new AutoTick(1400, 130), lo, hi));
    }

    [Fact]
    public void IsWorse_Rtt_UnavailableWithoutPositiveBaseline_IsNotWorse()
    {
        AutoTick lo = new(1000, 100);
        AutoTick hi = new(1200, 0);

        Assert.False(AutoWireMath.IsWorse(new AutoTick(1100, 999), lo, hi));
        Assert.True(AutoWireMath.IsWorse(new AutoTick(999, 0), lo, hi));
    }

    [Fact]
    public void IsCarrying_NeedsFourTicksAndAllLastFourBytesNonZero()
    {
        Assert.False(AutoWireMath.IsCarrying(Array.Empty<AutoTick>()));
        Assert.False(AutoWireMath.IsCarrying(new AutoTick[] { new(1000, 0), new(1000, 0), new(1000, 0) }));
        Assert.True(AutoWireMath.IsCarrying(new AutoTick[] { new(1000, 0), new(1000, 0), new(1000, 0), new(1000, 0) }));
        Assert.True(AutoWireMath.IsCarrying(new AutoTick[] { new(0, 0), new(1000, 0), new(1000, 0), new(1000, 0), new(1000, 0) }));
        Assert.False(AutoWireMath.IsCarrying(new AutoTick[] { new(1000, 0), new(1000, 0), new(1000, 0), new(1000, 0), new(0, 0) }));
        Assert.False(AutoWireMath.IsCarrying(new AutoTick[] { new(1000, 0), new(0, 0), new(1000, 0), new(1000, 0), new(1000, 0) }));
    }
}
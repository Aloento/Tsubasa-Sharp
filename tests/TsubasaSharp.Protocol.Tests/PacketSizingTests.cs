namespace TsubasaSharp.Protocol.Tests;

public class PacketSizingTests
{
    private static SizingParams Canonical(SizePolicy policy = SizePolicy.Auto) =>
        new(28, 3, 9, 1452, new SizeWindow(312, 532), policy);

    [Fact]
    public void CanonicalAuto_MatchesUpstreamKnownVectors()
    {
        var p = Canonical();
        p.Validate();

        var a = p.Plan(100);
        Assert.Equal(new SizingChunk(0, 100, false, 103), Assert.Single(a));
        Assert.Equal(131, p.Wire(a[0].PadTo));

        var b = p.Plan(500);
        Assert.Equal(new SizingChunk(0, 500, false, 505), Assert.Single(b));
        Assert.Equal(533, p.Wire(b[0].PadTo));

        var c = p.Plan(2000);
        Assert.Equal(2, c.Count);
        Assert.Equal(new SizingChunk(0, 1415, true, 1424), c[0]);
        Assert.Equal(new SizingChunk(1415, 585, true, 594), c[1]);
        Assert.Equal(1452, p.Wire(c[0].PadTo));
        Assert.Equal(622, p.Wire(c[1].PadTo));
    }

    [Fact]
    public void CanonicalSplit_EmptyPayloadPadsFragAboveWindow()
    {
        // Window {30,100}: empty DATA wire=31 is in the window and Split forces FRAG;
        // the bare FRAG wire=37 is also in the window, so PadTo raises it to 101 wire.
        var p = new SizingParams(28, 3, 9, 1452, new SizeWindow(30, 100), SizePolicy.Split);
        var chunks = p.Plan(0);
        Assert.Equal(new SizingChunk(0, 0, true, 73), Assert.Single(chunks));
        Assert.Equal(101, p.Wire(chunks[0].PadTo));
    }

    [Fact]
    public void InWindowAutoPadsUp_ButPadUpErrorsWhenWindowReachesMtu()
    {
        var nearMtu = new SizeWindow(1200, 1452);
        var pad = new SizingParams(28, 3, 9, 1452, nearMtu, SizePolicy.PadUp);
        Assert.Throws<InvalidOperationException>(() => pad.Plan(1250));

        var auto = new SizingParams(28, 3, 9, 1452, nearMtu, SizePolicy.Auto);
        var chunks = auto.Plan(1250);
        Assert.Equal(2, chunks.Count);
        Assert.All(chunks, c => Assert.True(c.Frag));
        Assert.Equal(1162, chunks[0].Len);
        Assert.Equal(88, chunks[1].Len);
        Assert.All(chunks, c => Assert.True(auto.Wire(c.PadTo) <= 1199));
    }

    [Fact]
    public void SplitPolicy_SplitsEvenWhenThereIsRoomToPadUp()
    {
        var p = Canonical(SizePolicy.Split);
        var chunk = Assert.Single(p.Plan(500)); // wire 531 lies in window [312,532]
        Assert.True(chunk.Frag);
        Assert.Equal(509, chunk.PadTo);
        Assert.Equal(537, p.Wire(chunk.PadTo));
    }

    [Fact]
    public void NoWindow_RespectsMtuAndSplitsOversizedPayload()
    {
        var p = new SizingParams(28, 3, 9, 1400, default, SizePolicy.Auto);
        p.Validate();
        Assert.Equal(new SizingChunk(0, 1300, false, 1303), Assert.Single(p.Plan(1300)));
        var chunks = p.Plan(2000);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(1363, chunks[0].Len);
        Assert.Equal(637, chunks[1].Len);
        Assert.Equal(1400, p.Wire(chunks[0].PadTo));
        Assert.Equal(674, p.Wire(chunks[1].PadTo));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(500, true)]
    [InlineData(2000, true)]
    public void EveryChunkIsLegalAndCoversEveryPayloadByte(int appBytes, bool windowNearMtu)
    {
        SizeWindow win = windowNearMtu ? new SizeWindow(1200, 1452) : new SizeWindow(312, 532);
        foreach (SizePolicy policy in Enum.GetValues<SizePolicy>())
        {
            var p = new SizingParams(28, 3, 9, 1452, win, policy);
            p.Validate();
            var chunks = p.Plan(appBytes);
            int next = 0;
            foreach (var c in chunks)
            {
                Assert.Equal(next, c.Off);
                Assert.True(c.Len >= 0);
                Assert.True(c.PadTo >= (c.Frag ? 9 : 3) + c.Len);
                int wire = p.Wire(c.PadTo);
                Assert.True(wire <= p.MaxWire, $"wire {wire} > max {p.MaxWire}");
                Assert.False(p.Window.Contains(wire), $"wire {wire} in {p.Window}");
                if (c.Frag) Assert.True(c.Len > 0 || chunks.Count == 1);
                next += c.Len;
            }
            Assert.Equal(appBytes, next);
            Assert.NotEmpty(chunks);
        }
    }

    [Fact]
    public void WideLowWindowAndNoWindow_AreAlsoLegalAcrossLargePayloads()
    {
        var cases = new[]
        {
            new SizingParams(28, 3, 9, 1452, new SizeWindow(40, 700), SizePolicy.Auto),
            new SizingParams(28, 3, 9, 1400, default, SizePolicy.Auto),
            new SizingParams(28, 3, 9, 1452, new SizeWindow(1000, 1452), SizePolicy.Split),
        };
        int[] apps = [0, 1, 17, 100, 500, 1000, 4096, 8192, 20000, 65000];
        foreach (var p in cases)
        {
            foreach (int app in apps)
            {
                var chunks = p.Plan(app);
                Assert.Equal(app, chunks.Sum(c => c.Len));
                foreach (var c in chunks)
                {
                    int wire = p.Wire(c.PadTo);
                    Assert.True(wire <= p.MaxWire);
                    Assert.False(p.Window.Contains(wire));
                }
            }
        }
    }

    [Fact]
    public void Validate_RejectsImpossibleParameters_AndNegativePayload()
    {
        Assert.Throws<ArgumentException>(() => new SizingParams(28, 3, 9, PacketSizing.MaxUdpPayload + 1, default).Validate());
        Assert.Throws<ArgumentException>(() => new SizingParams(28, 3, 9, 37, default).Validate());
        Assert.Throws<ArgumentException>(() => new SizingParams(28, 3, 9, 1452, new SizeWindow(10, 1452)).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Canonical().Plan(-1));
    }
}

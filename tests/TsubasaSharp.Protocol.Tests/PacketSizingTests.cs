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

    [Fact]
    public void AddressFamilyConversions_UseTheIPv4AndIPv6Headers()
    {
        Assert.Equal(28, PacketSizing.Ipv4HeaderOverhead);
        Assert.Equal(48, PacketSizing.Ipv6HeaderOverhead);
        Assert.Equal(20, PacketSizing.Ipv6PathReduction);
        Assert.Equal(340, PacketSizing.IpTotal(312));
        Assert.Equal(560, PacketSizing.IpTotal(532));
        Assert.Equal(340, PacketSizing.IpTotal(292, ipv6: true));
        Assert.Equal(312, PacketSizing.WireFromIpTotal(340));
        Assert.Equal(292, PacketSizing.WireFromIpTotal(340, ipv6: true));
        Assert.Equal(0, PacketSizing.WireFromIpTotal(28));
        Assert.Equal(0, PacketSizing.WireFromIpTotal(48, ipv6: true));
        Assert.Equal(1452, PacketSizing.MaxWireForFamily());
        Assert.Equal(1452, PacketSizing.MaxWireForFamily(1452, ipv6: false));
        Assert.Equal(1432, PacketSizing.MaxWireForFamily(1452, ipv6: true));
        Assert.Equal(PacketSizing.MaxUdpPayload, PacketSizing.MaxWireForFamily(PacketSizing.MaxUdpPayload));
        Assert.Equal(PacketSizing.MaxUdpPayload - 20, PacketSizing.MaxWireForFamily(PacketSizing.MaxUdpPayload, ipv6: true));

        Assert.Throws<ArgumentOutOfRangeException>(() => PacketSizing.MaxWireForFamily(20, ipv6: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketSizing.MaxWireForFamily(PacketSizing.MaxUdpPayload + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketSizing.MaxWireForFamily(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketSizing.IpTotal(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketSizing.WireFromIpTotal(27));
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketSizing.WireFromIpTotal(47, ipv6: true));
    }

    [Fact]
    public void Recompose_RebuildsThePayload_RegardlessOfChunkOrder()
    {
        var p = Canonical();
        byte[] payload = Enumerable.Range(0, 2000).Select(i => (byte)(i * 31 + 7)).ToArray();
        var chunks = p.Plan(payload.Length);
        Assert.Equal(2, chunks.Count);
        var parts = chunks.Select(c => new ReadOnlyMemory<byte>(payload, c.Off, c.Len)).ToArray();

        Assert.True(PacketSizing.TryRecompose(chunks, parts, out byte[] rebuilt));
        Assert.Equal(payload, rebuilt);

        var reversedChunks = chunks.Reverse().ToArray();
        var reversedParts = parts.Reverse().ToArray();
        Assert.True(PacketSizing.TryRecompose(reversedChunks, reversedParts, out byte[] reversed));
        Assert.Equal(payload, reversed);
    }

    [Fact]
    public void Recompose_RejectsGapsOverlapsBadLengthsAndImpossibleChunks()
    {
        var p = Canonical();
        byte[] payload = Enumerable.Range(0, 2000).Select(i => (byte)(i * 17 + 3)).ToArray();
        var chunks = p.Plan(payload.Length).ToArray();
        var parts = chunks.Select(c => new ReadOnlyMemory<byte>(payload, c.Off, c.Len)).ToArray();

        var gap = chunks.ToArray();
        gap[1] = gap[1] with { Off = gap[1].Off + 1 };
        Assert.False(PacketSizing.TryRecompose(gap, parts, out _));

        var overlap = chunks.ToArray();
        overlap[1] = overlap[1] with { Off = overlap[1].Off - 1 };
        Assert.False(PacketSizing.TryRecompose(overlap, parts, out _));

        var wrongLength = parts.ToArray();
        wrongLength[0] = wrongLength[0].Slice(1);
        Assert.False(PacketSizing.TryRecompose(chunks, wrongLength, out _));

        Assert.False(PacketSizing.TryRecompose(chunks, parts.Take(1).ToArray(), out _));
        Assert.False(PacketSizing.TryRecompose(Array.Empty<SizingChunk>(), Array.Empty<ReadOnlyMemory<byte>>(), out _));

        var negativeOffset = new[] { new SizingChunk(-1, 1, false, 1) };
        Assert.False(PacketSizing.TryRecompose(negativeOffset, new[] { new ReadOnlyMemory<byte>(new byte[1]) }, out _));
        var negativeLength = new[] { new SizingChunk(0, -1, false, 1) };
        Assert.False(PacketSizing.TryRecompose(negativeLength, new[] { ReadOnlyMemory<byte>.Empty }, out _));
        var duplicated = new[] { new SizingChunk(0, 1, false, 1), new SizingChunk(0, 1, false, 1) };
        Assert.False(PacketSizing.TryRecompose(duplicated, new[] { new ReadOnlyMemory<byte>(new byte[] { 1 }), new ReadOnlyMemory<byte>(new byte[] { 2 }) }, out _));
    }

    [Fact]
    public void Validate_RejectsNegativeOverheadAndEmptyHeadersAndUnknownPolicy()
    {
        Assert.Throws<ArgumentException>(() => new SizingParams(-1, 3, 9, 1452, default).Validate());
        Assert.Throws<ArgumentException>(() => new SizingParams(28, 0, 9, 1452, default).Validate());
        Assert.Throws<ArgumentException>(() => new SizingParams(28, 3, 0, 1452, default).Validate());
        Assert.Throws<ArgumentException>(() => new SizingParams(28, 3, 9, 1452, default, (SizePolicy)99).Validate());
        Assert.Throws<ArgumentException>(() => new SizingParams(28, 3, 9, 1452, new SizeWindow(-1, 10)).Validate());
    }
}

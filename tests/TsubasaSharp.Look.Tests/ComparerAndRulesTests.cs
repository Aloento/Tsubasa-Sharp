using Xunit;

namespace TsubasaSharp.Look.Tests;

public sealed class ComparerAndRulesTests
{
    [Fact]
    public void Compare_IdenticalShapes_IsExactAndWithinBudget()
    {
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        LookShapeComparison c = LookShapeComparer.Compare(shape, shape, clientBytes: 2500);
        Assert.True(c.DatagramCountMatch);
        Assert.True(c.ByteLengthsMatch);
        Assert.True(c.PacketClassesMatch);
        Assert.Equal(0L, c.QuadraticSizeDeviation);
        Assert.Null(c.FirstMismatch);
        Assert.Equal(6, c.ExpectedDatagrams);
        Assert.Equal(6, c.ActualDatagrams);
        Assert.Equal(6158, c.SiteBytes);
        Assert.Equal(6158, c.OurBytes);
        Assert.Equal(2500, c.ClientBytes);
        Assert.Equal(7500L, c.ThreeTimesBudget);
        Assert.True(c.WithinThreeTimes);
    }

    [Fact]
    public void Compare_MissingOrExtraDatagram_ReportsCountMismatchAndQ()
    {
        LookFirstFlightShape expected = ShapeFactory.BaseServerShape();
        LookFirstFlightShape missing = new(expected.Datagrams.Take(5).ToArray());
        LookShapeComparison fewer = LookShapeComparer.Compare(expected, missing);
        Assert.False(fewer.DatagramCountMatch);
        Assert.False(fewer.ByteLengthsMatch);
        Assert.False(fewer.PacketClassesMatch);
        Assert.Equal(1L, fewer.QuadraticSizeDeviation);
        Assert.Equal(new LookShapeMismatch("datagramCount", 5, -1), fewer.FirstMismatch);
        Assert.Null(fewer.ClientBytes);
        Assert.Null(fewer.ThreeTimesBudget);
        Assert.Null(fewer.WithinThreeTimes);

        var extraDatagram = new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 1250)], 7.5);
        LookFirstFlightShape extra = new(expected.Datagrams.Append(extraDatagram).ToArray());
        LookShapeComparison more = LookShapeComparer.Compare(expected, extra);
        Assert.False(more.DatagramCountMatch);
        Assert.Equal(1L, more.QuadraticSizeDeviation);
        Assert.Equal(new LookShapeMismatch("datagramCount", 6, -1), more.FirstMismatch);
        Assert.Equal(6, more.ExpectedDatagrams);
        Assert.Equal(7, more.ActualDatagrams);
        Assert.Equal(6158, more.SiteBytes);
        Assert.Equal(7408, more.OurBytes);
    }

    [Fact]
    public void Compare_OneByteLongerDatagram_PinpointsFirstByteMismatch()
    {
        LookFirstFlightShape expected = ShapeFactory.BaseServerShape();
        LookDatagramShape[] datagrams = expected.Datagrams.ToArray();
        datagrams[2] = new LookDatagramShape(1251, [LookPacketShape.Of(QuicPacketClass.Handshake, 1251)], 2.5);
        LookShapeComparison c = LookShapeComparer.Compare(expected, new LookFirstFlightShape(datagrams));
        Assert.True(c.DatagramCountMatch);
        Assert.False(c.ByteLengthsMatch);
        Assert.True(c.PacketClassesMatch);
        Assert.Equal(1L, c.QuadraticSizeDeviation);
        Assert.Equal(new LookShapeMismatch("bytes", 2, -1), c.FirstMismatch);
        Assert.Equal(6159, c.OurBytes);
    }

    [Fact]
    public void Compare_ClassSwap_IsReportedEvenWhenSizesMatch()
    {
        LookFirstFlightShape expected = ShapeFactory.BaseServerShape();
        LookDatagramShape[] datagrams = expected.Datagrams.ToArray();
        datagrams[2] = new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 1250)], 2.5);
        LookShapeComparison c = LookShapeComparer.Compare(expected, new LookFirstFlightShape(datagrams));
        Assert.True(c.ByteLengthsMatch);
        Assert.False(c.PacketClassesMatch);
        Assert.Equal(0L, c.QuadraticSizeDeviation);
        Assert.Equal(new LookShapeMismatch("packetClass", 2, 0), c.FirstMismatch);
    }

    [Fact]
    public void Compare_PacketCountDifference_IsReportedBeforeClass()
    {
        LookFirstFlightShape expected = ShapeFactory.BaseServerShape();
        LookDatagramShape[] datagrams = expected.Datagrams.ToArray();
        datagrams[2] = new LookDatagramShape(1250, [
            LookPacketShape.Of(QuicPacketClass.Handshake, 600),
            LookPacketShape.Of(QuicPacketClass.ShortHeader, 650),
        ], 2.5);
        LookShapeComparison c = LookShapeComparer.Compare(expected, new LookFirstFlightShape(datagrams));
        Assert.True(c.ByteLengthsMatch);
        Assert.False(c.PacketClassesMatch);
        Assert.Equal(0L, c.QuadraticSizeDeviation);
        Assert.Equal(new LookShapeMismatch("packetCount", 2, 1), c.FirstMismatch);
    }

    [Fact]
    public void Compare_ThreeTimesBudget_IsOnlyADiagnostic()
    {
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        LookShapeComparison under = LookShapeComparer.Compare(shape, shape, clientBytes: 2052);
        Assert.Equal(6156L, under.ThreeTimesBudget);
        Assert.False(under.WithinThreeTimes);
        Assert.Equal(0L, under.QuadraticSizeDeviation);

        LookShapeComparison exact = LookShapeComparer.Compare(shape, shape, clientBytes: 2053);
        Assert.Equal(6159L, exact.ThreeTimesBudget);
        Assert.True(exact.WithinThreeTimes);

        Assert.Throws<ArgumentOutOfRangeException>(() => LookShapeComparer.Compare(shape, shape, clientBytes: -1));
        Assert.Throws<ArgumentNullException>(() => LookShapeComparer.Compare(null!, shape));
        Assert.Throws<ArgumentNullException>(() => LookShapeComparer.Compare(shape, null!));
    }

    [Fact]
    public void Describe_ContainsDiagnostics()
    {
        LookFirstFlightShape shape = ShapeFactory.BaseServerShape();
        string same = LookShapeComparer.Describe(LookShapeComparer.Compare(shape, shape, clientBytes: 2500));
        Assert.Contains("Q=0", same);
        Assert.Contains("within3x=True", same);
        Assert.Contains("firstMismatch=none", same);
        LookFirstFlightShape missing = new(shape.Datagrams.Take(5).ToArray());
        string different = LookShapeComparer.Describe(LookShapeComparer.Compare(shape, missing));
        Assert.Contains("Q=1", different);
        Assert.Contains("firstMismatch=datagramCount@5:-1", different);
        Assert.Contains("within3x=n/a", different);
    }

    [Theory]
    [InlineData("example.test", "example.test", 443)]
    [InlineData(" Example.TEST. ", "example.test", 443)]
    [InlineData("example.test:8443", "example.test", 8443)]
    [InlineData("a-b.example:65535", "a-b.example", 65535)]
    [InlineData("localhost", "localhost", 443)]
    public void TryParse_AcceptsDnsHostAndPort(string input, string host, int port)
    {
        Assert.True(LookSiteRules.TryParse(input, out LookSiteAddress? address, out string? error));
        Assert.Null(error);
        Assert.NotNull(address);
        Assert.Equal(host, address!.Host);
        Assert.Equal(port, address.Port);
        Assert.Equal(host + ":" + port, address.ToString());
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:443")]
    [InlineData("::1")]
    [InlineData("[::1]:443")]
    [InlineData("example.test:0")]
    [InlineData("example.test:65536")]
    [InlineData("example.test:abc")]
    [InlineData("example.test:")]
    [InlineData("example.test:443:1")]
    [InlineData("a..b")]
    [InlineData("-a.example")]
    [InlineData("a-.example")]
    [InlineData("a_b.example")]
    [InlineData("a b.example")]
    [InlineData(".example.test")]
    [InlineData("https://example.test")]
    [InlineData("example.test/path")]
    public void TryParse_RejectsIpLiteralsAndMalformedSites(string input)
    {
        Assert.False(LookSiteRules.TryParse(input, out LookSiteAddress? address, out string? error));
        Assert.Null(address);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParse_RejectsEmptyAndOversizedInput()
    {
        foreach (string? input in new[] { null, "", "   ", new string('a', 254) })
        {
            Assert.False(LookSiteRules.TryParse(input, out LookSiteAddress? address, out string? error));
            Assert.Null(address);
            Assert.NotNull(error);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("a_b.example", false)]
    [InlineData("localhost", true)]
    [InlineData("Example.COM.", true)]
    public void TryNormalizeHost_NormalizesAndValidates(string? input, bool expected)
    {
        bool ok = LookSiteRules.TryNormalizeHost(input, out string normalized, out string? error);
        Assert.Equal(expected, ok);
        if (expected)
        {
            Assert.Equal(input!.Trim().TrimEnd('.').ToLowerInvariant(), normalized);
            Assert.Null(error);
        }
        else
        {
            Assert.Equal(string.Empty, normalized);
            Assert.NotNull(error);
        }
    }

    [Fact]
    public void ValidateForQuicLook_RequiresExplicitMatchingSite()
    {
        var site = new LookSiteAddress("example.test", 443);
        LookSiteRules.ValidateForQuicLook(site, "EXAMPLE.test.");

        LookConfigurationException missing = Assert.Throws<LookConfigurationException>(() => LookSiteRules.ValidateForQuicLook(null, "example.test"));
        Assert.Equal(LookErrorCodes.SiteRequired, missing.Code);
        Assert.Equal("E_LOOK_SITE_REQUIRED", missing.Code);

        foreach (string? sni in new[] { null, "", "other.test", "example.test.evil" })
        {
            LookConfigurationException error = Assert.Throws<LookConfigurationException>(() => LookSiteRules.ValidateForQuicLook(site, sni));
            Assert.Equal(LookErrorCodes.SiteUnsuitable, error.Code);
            Assert.Equal("E_LOOK_SITE_UNSUITABLE", error.Code);
        }
    }

    [Fact]
    public void ParseRequired_MapsFailuresToStableErrorCodes()
    {
        foreach (string? site in new[] { null, "", "  " })
        {
            LookConfigurationException missing = Assert.Throws<LookConfigurationException>(() => LookSiteRules.ParseRequired(site, "example.test"));
            Assert.Equal(LookErrorCodes.SiteRequired, missing.Code);
        }
        LookConfigurationException literal = Assert.Throws<LookConfigurationException>(() => LookSiteRules.ParseRequired("127.0.0.1", "127.0.0.1"));
        Assert.Equal(LookErrorCodes.SiteUnsuitable, literal.Code);
        LookConfigurationException mismatch = Assert.Throws<LookConfigurationException>(() => LookSiteRules.ParseRequired("example.test", "other.test"));
        Assert.Equal(LookErrorCodes.SiteUnsuitable, mismatch.Code);

        LookSiteAddress parsed = LookSiteRules.ParseRequired("Example.TEST.:8443", "example.test");
        Assert.Equal("example.test", parsed.Host);
        Assert.Equal(8443, parsed.Port);
        Assert.Equal("E_LOOK_CALIBRATION_FAILED", LookErrorCodes.CalibrationFailed);
        Assert.Equal("E_LOOK_EXPLICIT_FALLBACK_REQUIRED", LookErrorCodes.ExplicitFallbackRequired);
    }
}

using Xunit;

namespace TsubasaSharp.Look.Tests;

public sealed class ShapeAndJsonTests
{
    private static string VectorJson() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Vectors", "sample-issue-6158-synthetic.json"));

    [Fact]
    public void VectorJson_ParsesIntoOrderedSixDatagramShape()
    {
        LookCalibration calibration = LookShapeJson.Parse(VectorJson());
        Assert.Equal("look.example.test", calibration.SiteHost);
        Assert.Equal(443, calibration.SitePort);
        Assert.Equal("look.example.test", calibration.Sni);
        Assert.Equal("synthetic-template", calibration.Source);
        Assert.Single(calibration.Samples);

        LookFirstFlightShape shape = calibration.Samples[0];
        Assert.Equal(new[] { 40, 1250, 1250, 1250, 1250, 1118 }, shape.Datagrams.Select(d => d.Size).ToArray());
        Assert.Equal(6158, shape.TotalBytes);
        Assert.Equal(6, shape.DatagramCount);
        Assert.Equal(QuicPacketClass.Initial, shape.Datagrams[0].Packets[0].Class);
        Assert.True(shape.Datagrams[0].Packets[0].Acknowledges);
        Assert.Equal(QuicPacketClass.Initial, shape.Datagrams[1].Packets[0].Class);
        Assert.False(shape.Datagrams[1].Packets[0].Acknowledges);
        Assert.Equal([new CryptoRange(0, 1210)], shape.Datagrams[1].Packets[0].Crypto);
        Assert.Equal(QuicPacketClass.Handshake, shape.Datagrams[2].Packets[0].Class);
        Assert.Equal(QuicPacketClass.ShortHeader, shape.Datagrams[4].Packets[0].Class);
        Assert.Equal(6.25, shape.Datagrams[5].AfterMs);
        Assert.True(LookShapeValidator.ValidateSample(shape).IsValid);

        LookShapeCatalog catalog = LookShapeCatalog.LoadJson(VectorJson());
        Assert.False(catalog.IsExplicitTestFallback);
        Assert.Equal("synthetic-template", catalog.Source);
        Assert.Single(catalog.Samples);
        Assert.Empty(catalog.Rejected);

        // The JSON is an input sample: a 1210-byte ServerHello fits the 1250-byte
        // Initial with DCID 0 / SCID 8 and no ACK in that packet. No packet grows.
        byte[] hello = TestTls.ServerHello(0x1301, 0x11ec, 1120);
        Assert.Equal(1210, hello.Length);
        Assert.True(LookServerFlightPlanner.TryCreate(shape, ShapeFactory.Material(hello), out LookServerFlightPlan? plan, out LookRejectReason reason, out string message));
        Assert.Equal(LookRejectReason.None, reason);
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.ReplyDatagramIndex);
    }

    [Fact]
    public void JsonRoundTrip_PreservesShapeAndIsCanonical()
    {
        var calibration = new LookCalibration(
            "example.test", 8443, "example.test", [ShapeFactory.BaseServerShape()],
            new DateTimeOffset(2026, 12, 24, 1, 2, 3, TimeSpan.Zero)) { Source = "synthetic-unit" };

        string text = LookShapeJson.Write(calibration, indented: false);
        Assert.Contains("\"schemaVersion\":1", text);
        LookCalibration roundTripped = LookShapeJson.Parse(text);
        Assert.Equal(calibration.SiteHost, roundTripped.SiteHost);
        Assert.Equal(calibration.SitePort, roundTripped.SitePort);
        Assert.Equal(calibration.Sni, roundTripped.Sni);
        Assert.Equal(calibration.Source, roundTripped.Source);
        Assert.Equal(calibration.ObservedAt, roundTripped.ObservedAt);
        Assert.Single(roundTripped.Samples);

        LookShapeComparison comparison = LookShapeComparer.Compare(calibration.Samples[0], roundTripped.Samples[0], clientBytes: 2500);
        Assert.True(comparison.DatagramCountMatch);
        Assert.True(comparison.ByteLengthsMatch);
        Assert.True(comparison.PacketClassesMatch);
        Assert.Equal(0, comparison.QuadraticSizeDeviation);
        Assert.Equal(6158, roundTripped.Samples[0].TotalBytes);
        Assert.Equal(calibration.Samples[0].Datagrams.Select(d => d.AfterMs), roundTripped.Samples[0].Datagrams.Select(d => d.AfterMs));
        Assert.Equal(text, LookShapeJson.Write(roundTripped, indented: false));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[1,2,3]")]
    public void Json_MalformedOrMissingFields_ThrowsLookFormatException(string json)
    {
        Assert.Throws<LookFormatException>(() => LookShapeJson.Parse(json));
    }

    [Fact]
    public void Json_RejectsSchemaVersionOtherThanOne()
    {
        string json = VectorJson().Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2", StringComparison.Ordinal);
        LookFormatException error = Assert.Throws<LookFormatException>(() => LookShapeJson.Parse(json));
        Assert.Contains("schemaVersion", error.Message);
    }

    [Fact]
    public void Json_RejectsUnknownPacketClass()
    {
        string json = VectorJson().Replace("\"class\": \"short-header\"", "\"class\": \"mystery\"", StringComparison.Ordinal);
        LookFormatException error = Assert.Throws<LookFormatException>(() => LookShapeJson.Parse(json));
        Assert.Contains("mystery", error.Message);
    }

    public static IEnumerable<object[]> InvalidStructuralShapes()
    {
        yield return new object[] { "empty flight", new LookFirstFlightShape([]), LookRejectReason.EmptyFlight };
        yield return new object[] { "17 datagrams", ArrayShape(17, 10), LookRejectReason.TooManyDatagrams };
        yield return new object[] { "zero datagram", OneDatagram(new LookDatagramShape(0, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 0)])), LookRejectReason.InvalidDatagramSize };
        yield return new object[] { "NaN time", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 10)], double.NaN)), LookRejectReason.InvalidTiming };
        yield return new object[] { "negative time", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 10)], -1)), LookRejectReason.InvalidTiming };
        yield return new object[] { "empty datagram", OneDatagram(new LookDatagramShape(10, [])), LookRejectReason.EmptyDatagram };
        yield return new object[] { "packet larger than datagram", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 11)])), LookRejectReason.InvalidPacketSize };
        yield return new object[] { "packet sum mismatch", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 6), LookPacketShape.Of(QuicPacketClass.ShortHeader, 3)])), LookRejectReason.PacketSizesDoNotMatch };
        yield return new object[] { "undefined class", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of((QuicPacketClass)99, 10)])), LookRejectReason.UnknownPacketClass };
        yield return new object[] { "short header with ACK", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 10, acknowledges: true)])), LookRejectReason.UnexpectedMetadata };
        yield return new object[] { "handshake with CRYPTO", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.Handshake, 10, false, new CryptoRange(0, 1))])), LookRejectReason.UnexpectedMetadata };
        yield return new object[] { "negative crypto offset", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.Initial, 10, false, new CryptoRange(-1, 1))])), LookRejectReason.InvalidCryptoRange };
        yield return new object[] { "non-sentinel zero crypto", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.Initial, 10, false, new CryptoRange(1, 0))])), LookRejectReason.InvalidCryptoRange };
        yield return new object[] { "crypto past stream cap", OneDatagram(new LookDatagramShape(10, [LookPacketShape.Of(QuicPacketClass.Initial, 10, false, new CryptoRange(LookShapeLimits.MaxCryptoStreamBytes, 1))])), LookRejectReason.InvalidCryptoRange };
    }

    [Theory]
    [MemberData(nameof(InvalidStructuralShapes))]
    public void Validate_RejectsInvalidStructuralShape(string name, LookFirstFlightShape shape, LookRejectReason reason)
    {
        LookShapeValidationResult result = LookShapeValidator.Validate(shape);
        Assert.False(result.IsValid, name);
        Assert.Equal(reason, result.Reason);
        Assert.False(string.IsNullOrWhiteSpace(result.Message), name);
    }

    [Fact]
    public void ValidateSample_RequiresServerHelloCryptoAndHandshake()
    {
        var noHello = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true)]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        ]);
        LookShapeValidationResult helloResult = LookShapeValidator.ValidateSample(noHello);
        Assert.False(helloResult.IsValid);
        Assert.Equal(LookRejectReason.MissingServerHelloCrypto, helloResult.Reason);

        var noHandshake = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0))]),
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 1250)]),
        ]);
        LookShapeValidationResult handshakeResult = LookShapeValidator.ValidateSample(noHandshake);
        Assert.False(handshakeResult.IsValid);
        Assert.Equal(LookRejectReason.MissingHandshake, handshakeResult.Reason);
        Assert.True(LookShapeValidator.Validate(noHandshake).IsValid);
    }

    [Fact]
    public void Catalog_FiltersInvalidSamplesAndCapsAtFour()
    {
        LookFirstFlightShape valid = ShapeFactory.MinimalSample();
        var invalidNoHandshake = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 1))]),
        ]);
        var calibration = new LookCalibration("example.test", 443, "example.test",
            [valid, invalidNoHandshake, valid, valid, valid, valid, invalidNoHandshake],
            new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero)) { Source = "unit-test" };

        LookShapeCatalog catalog = LookShapeCatalog.FromCalibration(calibration, maxSamples: 4);
        Assert.Equal(4, catalog.Samples.Count);
        Assert.All(catalog.Samples, sample => Assert.True(LookShapeValidator.ValidateSample(sample).IsValid));
        Assert.Equal(2, catalog.Rejected.Count);
        Assert.All(catalog.Rejected, rejected => Assert.Equal(LookRejectReason.MissingHandshake, rejected.Reason));
        Assert.False(catalog.IsExplicitTestFallback);
        Assert.Equal("unit-test", catalog.Source);
    }

    [Fact]
    public void Catalog_AllInvalidSamples_ThrowsAndNeverFallsBack()
    {
        var noHandshake = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 1))]),
        ]);
        var calibration = new LookCalibration("example.test", 443, "example.test", [noHandshake],
            new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero));

        LookCalibrationException error = Assert.Throws<LookCalibrationException>(() => LookShapeCatalog.FromCalibration(calibration));
        Assert.Contains("Explicit fallback is required", error.Message);
        Assert.Contains("MissingHandshake", error.Message);

        string json = LookShapeJson.Write(calibration);
        Assert.Throws<LookCalibrationException>(() => LookShapeCatalog.LoadJson(json));
        Assert.Throws<ArgumentOutOfRangeException>(() => LookShapeCatalog.FromCalibration(calibration, maxSamples: 0));
        Assert.Throws<ArgumentNullException>(() => LookShapeCatalog.FromCalibration(null!));
    }

    [Fact]
    public void Catalog_ExplicitTestFallback_IsMarkedAndIsTwoDatagrams()
    {
        LookShapeCatalog catalog = LookShapeCatalog.CreateExplicitTestFallback();
        Assert.True(catalog.IsExplicitTestFallback);
        Assert.Equal("explicit-test-fallback", catalog.Source);
        Assert.Single(catalog.Samples);
        LookFirstFlightShape shape = catalog.Samples[0];
        Assert.Equal(new[] { 1250, 1250 }, shape.Datagrams.Select(d => d.Size).ToArray());
        Assert.True(LookShapeValidator.ValidateSample(shape).IsValid);
        Assert.Equal(QuicPacketClass.Initial, shape.Datagrams[0].Packets[0].Class);
        Assert.True(shape.Datagrams[0].Packets[0].Acknowledges);
        Assert.Equal([new CryptoRange(0, 0)], shape.Datagrams[0].Packets[0].Crypto);
        Assert.Equal(QuicPacketClass.Handshake, shape.Datagrams[1].Packets[0].Class);
    }

    private static LookFirstFlightShape OneDatagram(LookDatagramShape datagram) => new([datagram]);

    private static LookFirstFlightShape ArrayShape(int count, int size) =>
        new(Enumerable.Range(0, count)
            .Select(_ => new LookDatagramShape(size, [LookPacketShape.Of(QuicPacketClass.ShortHeader, size)]))
            .ToArray());
}

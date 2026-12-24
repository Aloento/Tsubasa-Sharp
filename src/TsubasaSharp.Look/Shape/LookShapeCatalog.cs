namespace TsubasaSharp.Look;

/// <summary>A validated set of first-flight samples, never silently replaced by a fallback.</summary>
public sealed class LookShapeCatalog
{
    private readonly IReadOnlyList<LookFirstFlightShape> _samples;

    private LookShapeCatalog(IReadOnlyList<LookFirstFlightShape> samples, IReadOnlyList<(LookFirstFlightShape Shape, LookRejectReason Reason, string Message)> rejected, bool isExplicitTestFallback, string source)
    {
        _samples = samples;
        Rejected = rejected;
        IsExplicitTestFallback = isExplicitTestFallback;
        Source = source;
    }

    public IReadOnlyList<LookFirstFlightShape> Samples => _samples;

    public IReadOnlyList<(LookFirstFlightShape Shape, LookRejectReason Reason, string Message)> Rejected { get; }

    /// <summary>True only for the test-only two-datagram shape source created by <see cref="CreateExplicitTestFallback"/>.</summary>
    public bool IsExplicitTestFallback { get; }

    public string Source { get; }

    /// <summary>
    /// Filters a calibration down to valid samples (up to <paramref name="maxSamples"/>) and
    /// throws when none remain. It never invents a fallback shape.
    /// </summary>
    public static LookShapeCatalog FromCalibration(LookCalibration calibration, int maxSamples = 4)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        if (maxSamples < 1 || maxSamples > 16)
            throw new ArgumentOutOfRangeException(nameof(maxSamples), maxSamples, "maxSamples must be between 1 and 16.");
        if (calibration.Samples is null)
            throw new LookCalibrationException("Calibration has no samples array.");

        var valid = new List<LookFirstFlightShape>();
        var rejected = new List<(LookFirstFlightShape, LookRejectReason, string)>();
        foreach (LookFirstFlightShape sample in calibration.Samples)
        {
            LookShapeValidationResult result = LookShapeValidator.ValidateSample(sample);
            if (!result.IsValid)
            {
                if (sample is not null)
                    rejected.Add((sample, result.Reason, result.Message ?? string.Empty));
                continue;
            }
            if (valid.Count < maxSamples)
                valid.Add(sample);
        }

        if (valid.Count == 0)
        {
            string detail = rejected.Count == 0
                ? "no samples were provided"
                : string.Join("; ", rejected.Select(r => r.Item2 + ": " + r.Item3));
            throw new LookCalibrationException("Calibration contains no usable first-flight sample (" + detail + "). Explicit fallback is required; look=quic does not fall back automatically.");
        }

        return new LookShapeCatalog(valid.ToArray(), rejected.ToArray(), isExplicitTestFallback: false, calibration.Source);
    }

    /// <summary>Parses calibration JSON, validates every sample and keeps at most four valid ones.</summary>
    public static LookShapeCatalog LoadJson(string json, int maxSamples = 4) =>
        FromCalibration(LookShapeJson.Parse(json), maxSamples);

    /// <summary>
    /// Test-only, explicit two-datagram upstream-compatible fallback: one 1250-byte Initial
    /// carrying ACK + the whole ServerHello and one 1250-byte Handshake. This is not a
    /// production look path and is never selected when calibration parsing fails.
    /// </summary>
    public static LookShapeCatalog CreateExplicitTestFallback()
    {
        LookFirstFlightShape shape = new([
            new LookDatagramShape(1250, [
                LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0)),
            ]),
            new LookDatagramShape(1250, [
                LookPacketShape.Of(QuicPacketClass.Handshake, 1250),
            ]),
        ]);
        return new LookShapeCatalog([shape], [], isExplicitTestFallback: true, "explicit-test-fallback");
    }
}

/// <summary>Injectable random source so shape selection and packet filling are testable.</summary>
public interface ILookRandom
{
    void Fill(Span<byte> destination);
    int NextInt(int maxExclusive);
}

/// <summary>Default random source backed by <see cref="System.Security.Cryptography.RandomNumberGenerator"/>.</summary>
public sealed class SystemLookRandom : ILookRandom
{
    public static SystemLookRandom Shared { get; } = new();

    public void Fill(Span<byte> destination) => System.Security.Cryptography.RandomNumberGenerator.Fill(destination);

    public int NextInt(int maxExclusive) => System.Security.Cryptography.RandomNumberGenerator.GetInt32(maxExclusive);
}

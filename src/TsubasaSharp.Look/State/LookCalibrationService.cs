namespace TsubasaSharp.Look;

/// <summary>ADR section 4 shape source: ready samples plus explicit refresh.</summary>
public interface ILookShapeSource
{
    bool TryGetReady(out IReadOnlyList<LookFirstFlightShape> samples);
    ValueTask<bool> RefreshAsync(CancellationToken ct);
}

public enum LookCalibrationState
{
    NotCalibrated = 0,
    Ready = 1,
    Degraded = 2,
}

/// <summary>Refresh cadence and retry bounds from ADR D1 (values match upstream defaults).</summary>
public sealed record LookRefreshPolicy
{
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromHours(6);
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromHours(6);
    public int MaxSamples { get; init; } = 4;

    public static LookRefreshPolicy Default { get; } = new();

    internal void Validate()
    {
        if (RefreshInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RefreshInterval));
        if (RetryBaseDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RetryBaseDelay));
        if (RetryMaxDelay < RetryBaseDelay)
            throw new ArgumentOutOfRangeException(nameof(RetryMaxDelay), RetryMaxDelay, "RetryMaxDelay must not be less than RetryBaseDelay.");
        if (MaxSamples is < 1 or > 4)
            throw new ArgumentOutOfRangeException(nameof(MaxSamples), MaxSamples, "MaxSamples must be between 1 and 4.");
    }
}

/// <summary>
/// Calibration state machine: first failure leaves look not-ready, a later failure
/// keeps the last-good samples in Degraded state, and retries back off from five
/// minutes to six hours. It never substitutes a shorter fallback shape.
/// </summary>
public sealed class LookCalibrationService : ILookShapeSource
{
    private readonly ISiteFirstFlightProbe _probe;
    private readonly LookSiteAddress _site;
    private readonly string _sni;
    private readonly LookRefreshPolicy _policy;
    private readonly TimeProvider _timeProvider;
    private LookFirstFlightShape[]? _samples;
    private LookCalibrationState _state = LookCalibrationState.NotCalibrated;
    private DateTimeOffset? _lastSuccessAt;
    private DateTimeOffset? _nextRefreshAt;
    private string? _lastError;
    private int _consecutiveFailures;

    public LookCalibrationService(
        ISiteFirstFlightProbe probe,
        LookSiteAddress site,
        string sni,
        LookRefreshPolicy? policy = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(site);
        LookSiteRules.ValidateForQuicLook(site, sni);
        _policy = policy ?? LookRefreshPolicy.Default;
        _policy.Validate();
        _probe = probe;
        _site = site;
        _sni = sni;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public LookCalibrationState State => _state;
    public DateTimeOffset? LastSuccessAt => _lastSuccessAt;
    public DateTimeOffset? NextRefreshAt => _nextRefreshAt;
    public string? LastError => _lastError;
    public string? LastErrorCode => _lastError is null ? null : LookErrorCodes.CalibrationFailed;
    public int ConsecutiveFailures => _consecutiveFailures;
    public LookSiteAddress Site => _site;

    /// <summary>The last-known-good samples, or null before the first successful calibration.</summary>
    public IReadOnlyList<LookFirstFlightShape>? Samples => _samples;

    public bool TryGetReady(out IReadOnlyList<LookFirstFlightShape> samples)
    {
        LookFirstFlightShape[]? current = _samples;
        if (current is { Length: > 0 })
        {
            samples = current;
            return true;
        }
        samples = [];
        return false;
    }

    public async ValueTask<bool> RefreshAsync(CancellationToken ct)
    {
        LookCalibration calibration;
        LookShapeCatalog catalog;
        try
        {
            calibration = await _probe.ProbeAsync(_site.Host, _site.Port, _sni, ct).ConfigureAwait(false);
            catalog = LookShapeCatalog.FromCalibration(calibration, _policy.MaxSamples);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is LookProbeException or LookCalibrationException or LookConfigurationException or IOException or TimeoutException or System.Net.Sockets.SocketException or InvalidOperationException or ArgumentException)
        {
            RecordFailure(ex.Message);
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        _samples = catalog.Samples.Take(_policy.MaxSamples).ToArray();
        _state = LookCalibrationState.Ready;
        _lastSuccessAt = calibration.ObservedAt;
        _nextRefreshAt = now + _policy.RefreshInterval;
        _lastError = null;
        _consecutiveFailures = 0;
        return true;
    }

    private void RecordFailure(string message)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        _consecutiveFailures++;
        _lastError = message;
        _state = _samples is { Length: > 0 } ? LookCalibrationState.Degraded : LookCalibrationState.NotCalibrated;

        TimeSpan delay = _policy.RetryBaseDelay;
        for (int i = 1; i < _consecutiveFailures && delay < _policy.RetryMaxDelay; i++)
            delay = delay > _policy.RetryMaxDelay / 2 ? _policy.RetryMaxDelay : delay * 2;
        if (delay > _policy.RetryMaxDelay)
            delay = _policy.RetryMaxDelay;
        _nextRefreshAt = now + delay;
    }
}

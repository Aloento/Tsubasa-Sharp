using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.Look.Tests;

public sealed class ProbeAndCalibrationTests
{
    private sealed class ScriptedProbe : ISiteFirstFlightProbe
    {
        private readonly Queue<Func<CancellationToken, Task<LookCalibration>>> _steps = new();
        public int Calls { get; private set; }

        public ScriptedProbe Then(Func<CancellationToken, Task<LookCalibration>> step)
        {
            _steps.Enqueue(step);
            return this;
        }

        public Task<LookCalibration> ProbeAsync(string siteHost, int sitePort, string sni, CancellationToken ct)
        {
            Calls++;
            if (_steps.Count == 0)
                throw new InvalidOperationException("No scripted probe step remains.");
            return _steps.Dequeue()(ct);
        }
    }

    private static LookSiteAddress Site => new("example.test", 443);

    private static LookCalibration Calibration(DateTimeOffset observedAt, params LookFirstFlightShape[] samples) =>
        new("example.test", 443, "example.test", samples.Length == 0 ? [ShapeFactory.MinimalSample()] : samples, observedAt)
        {
            Source = "scripted",
        };

    private static Func<CancellationToken, Task<LookCalibration>> Success(DateTimeOffset observedAt, params LookFirstFlightShape[] samples) =>
        _ => Task.FromResult(Calibration(observedAt, samples));

    private static Func<CancellationToken, Task<LookCalibration>> Failure(LookProbeError error, string message) =>
        _ => Task.FromException<LookCalibration>(new LookProbeException(error, message));

    private static LookCalibrationService CreateService(ISiteFirstFlightProbe probe, FixedTimeProvider time, LookRefreshPolicy? policy = null, string sni = "Example.TEST.") =>
        new(probe, Site, sni, policy, time);

    [Fact]
    public void InitialState_IsNotCalibrated_AndNeverReady()
    {
        var time = new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        LookCalibrationService service = CreateService(new ScriptedProbe(), time);
        Assert.Equal(LookCalibrationState.NotCalibrated, service.State);
        Assert.False(service.TryGetReady(out IReadOnlyList<LookFirstFlightShape> samples));
        Assert.Empty(samples);
        Assert.Null(service.LastSuccessAt);
        Assert.Null(service.NextRefreshAt);
        Assert.Null(service.LastError);
        Assert.Null(service.LastErrorCode);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.Null(service.Samples);
        Assert.Equal("example.test", service.Site.Host);
        Assert.Equal(443, service.Site.Port);
    }

    [Fact]
    public async Task FirstFailure_StaysNotCalibrated_WithFiveMinuteRetry()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var time = new FixedTimeProvider(now);
        var probe = new ScriptedProbe().Then(Failure(LookProbeError.Retry, "site sent Retry"));
        LookCalibrationService service = CreateService(probe, time);

        Assert.False(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal(LookCalibrationState.NotCalibrated, service.State);
        Assert.False(service.TryGetReady(out _));
        Assert.Null(service.Samples);
        Assert.Null(service.LastSuccessAt);
        Assert.Equal(1, service.ConsecutiveFailures);
        Assert.Equal("site sent Retry", service.LastError);
        Assert.Equal(LookErrorCodes.CalibrationFailed, service.LastErrorCode);
        Assert.Equal(now.AddMinutes(5), service.NextRefreshAt);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task Success_MakesReady_WithSixHourRefresh()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset observed = now.AddMinutes(-1);
        var time = new FixedTimeProvider(now);
        LookFirstFlightShape good = ShapeFactory.MinimalSample();
        var probe = new ScriptedProbe().Then(Success(observed, good));
        LookCalibrationService service = CreateService(probe, time);

        Assert.True(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal(LookCalibrationState.Ready, service.State);
        Assert.True(service.TryGetReady(out IReadOnlyList<LookFirstFlightShape> samples));
        Assert.Single(samples);
        Assert.Same(good, samples[0]);
        Assert.NotNull(service.Samples);
        Assert.Single(service.Samples!);
        Assert.Same(good, service.Samples![0]);
        Assert.Equal(observed, service.LastSuccessAt!.Value);
        Assert.Equal(now.AddHours(6), service.NextRefreshAt!.Value);
        Assert.Null(service.LastError);
        Assert.Null(service.LastErrorCode);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task RefreshFailures_KeepLastGood_Degraded_AndBackOffFromFiveMinutesToSixHours()
    {
        var baseNow = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var time = new FixedTimeProvider(baseNow);
        DateTimeOffset observed = baseNow;
        LookFirstFlightShape good = ShapeFactory.MinimalSample();
        var probe = new ScriptedProbe().Then(Success(observed, good));
        LookCalibrationService service = CreateService(probe, time);
        Assert.True(await service.RefreshAsync(CancellationToken.None));

        int[] expectedMinutes = [5, 10, 20, 40, 80, 160, 320, 360, 360];
        for (int i = 1; i <= expectedMinutes.Length; i++)
        {
            time.Now = baseNow.AddHours(i);
            probe.Then(Failure(LookProbeError.NoValidSample, "refresh failure " + i));
            Assert.False(await service.RefreshAsync(CancellationToken.None));
            Assert.Equal(LookCalibrationState.Degraded, service.State);
            Assert.Equal(i, service.ConsecutiveFailures);
            Assert.Equal("refresh failure " + i, service.LastError);
            Assert.Equal(LookErrorCodes.CalibrationFailed, service.LastErrorCode);
            Assert.Equal(time.Now.AddMinutes(expectedMinutes[i - 1]), service.NextRefreshAt!.Value);
            Assert.Equal(observed, service.LastSuccessAt!.Value);
            Assert.True(service.TryGetReady(out IReadOnlyList<LookFirstFlightShape> kept));
            Assert.Single(kept);
            Assert.Same(good, kept[0]);
            Assert.Single(service.Samples!);
        }

        Assert.Equal(10, probe.Calls);
        DateTimeOffset newObserved = baseNow.AddHours(20);
        LookFirstFlightShape replacement = ShapeFactory.BaseServerShape();
        time.Now = baseNow.AddHours(9);
        probe.Then(Success(newObserved, replacement));
        Assert.True(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal(LookCalibrationState.Ready, service.State);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.Null(service.LastError);
        Assert.Null(service.LastErrorCode);
        Assert.Equal(newObserved, service.LastSuccessAt!.Value);
        Assert.Equal(time.Now.AddHours(6), service.NextRefreshAt!.Value);
        Assert.Same(replacement, service.Samples![0]);
        Assert.Single(service.Samples!);
        Assert.Equal(11, probe.Calls);
    }

    [Fact]
    public async Task InvalidCalibration_CountsAsFailure_AndNeverFallsBack()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var time = new FixedTimeProvider(now);
        var invalid = new LookFirstFlightShape([
            new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 1))]),
        ]);
        var probe = new ScriptedProbe().Then(_ => Task.FromResult(Calibration(now, invalid)));
        LookCalibrationService service = CreateService(probe, time);

        Assert.False(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal(LookCalibrationState.NotCalibrated, service.State);
        Assert.False(service.TryGetReady(out _));
        Assert.Null(service.Samples);
        Assert.Equal(1, service.ConsecutiveFailures);
        Assert.Contains("MissingHandshake", service.LastError);
        Assert.Equal(LookErrorCodes.CalibrationFailed, service.LastErrorCode);
        Assert.Equal(now.AddMinutes(5), service.NextRefreshAt!.Value);
    }

    [Fact]
    public async Task PolicyMaxSamples_TruncatesCatalog()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var time = new FixedTimeProvider(now);
        LookFirstFlightShape first = ShapeFactory.MinimalSample();
        LookFirstFlightShape second = ShapeFactory.BaseServerShape();
        LookFirstFlightShape third = ShapeFactory.MinimalSample();
        var probe = new ScriptedProbe().Then(Success(now, first, second, third));
        LookCalibrationService service = CreateService(probe, time, new LookRefreshPolicy { MaxSamples = 2 });

        Assert.True(await service.RefreshAsync(CancellationToken.None));
        Assert.Equal(2, service.Samples!.Count);
        Assert.Same(first, service.Samples[0]);
        Assert.Same(second, service.Samples[1]);
        Assert.True(service.TryGetReady(out IReadOnlyList<LookFirstFlightShape> ready));
        Assert.Equal(2, ready.Count);
    }

    [Fact]
    public async Task Cancellation_IsRethrown_WithoutChangingStateOrFailureCount()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        var time = new FixedTimeProvider(now);
        using var cts = new CancellationTokenSource();
        var probe = new ScriptedProbe().Then(ct =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Calibration(now));
        });
        LookCalibrationService service = CreateService(probe, time);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RefreshAsync(cts.Token).AsTask());
        Assert.Equal(LookCalibrationState.NotCalibrated, service.State);
        Assert.Equal(0, service.ConsecutiveFailures);
        Assert.Null(service.LastError);
        Assert.Null(service.NextRefreshAt);
        Assert.False(service.TryGetReady(out _));
    }

    [Fact]
    public void ConfigurationAndPolicy_AreValidated()
    {
        var time = new FixedTimeProvider(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var probe = new ScriptedProbe();
        Assert.Throws<ArgumentNullException>(() => new LookCalibrationService(null!, Site, "example.test", null, time));
        Assert.Throws<ArgumentNullException>(() => new LookCalibrationService(probe, null!, "example.test", null, time));
        LookConfigurationException mismatch = Assert.Throws<LookConfigurationException>(() => new LookCalibrationService(probe, Site, "other.test", null, time));
        Assert.Equal(LookErrorCodes.SiteUnsuitable, mismatch.Code);
        LookConfigurationException literal = Assert.Throws<LookConfigurationException>(() => new LookCalibrationService(probe, new LookSiteAddress("127.0.0.1", 443), "127.0.0.1", null, time));
        Assert.Equal(LookErrorCodes.SiteUnsuitable, literal.Code);

        LookRefreshPolicy[] invalidPolicies =
        [
            new LookRefreshPolicy { RefreshInterval = TimeSpan.Zero },
            new LookRefreshPolicy { RefreshInterval = TimeSpan.FromHours(-1) },
            new LookRefreshPolicy { RetryBaseDelay = TimeSpan.Zero },
            new LookRefreshPolicy { RetryBaseDelay = TimeSpan.FromHours(7) },
            new LookRefreshPolicy { RetryMaxDelay = TimeSpan.FromMinutes(1) },
            new LookRefreshPolicy { MaxSamples = 0 },
            new LookRefreshPolicy { MaxSamples = 5 },
        ];
        foreach (LookRefreshPolicy policy in invalidPolicies)
            Assert.Throws<ArgumentOutOfRangeException>(() => new LookCalibrationService(probe, Site, "example.test", policy, time));

        LookRefreshPolicy defaults = LookRefreshPolicy.Default;
        Assert.Equal(TimeSpan.FromHours(6), defaults.RefreshInterval);
        Assert.Equal(TimeSpan.FromMinutes(5), defaults.RetryBaseDelay);
        Assert.Equal(TimeSpan.FromHours(6), defaults.RetryMaxDelay);
        Assert.Equal(4, defaults.MaxSamples);
    }

    [Fact]
    public void ProbeOptions_DefaultsAndValidation()
    {
        LookProbeOptions defaults = LookProbeOptions.Default;
        Assert.Equal(4, defaults.Samples);
        Assert.Equal(8, defaults.MaxAttempts);
        Assert.Equal(TimeSpan.FromMilliseconds(700), defaults.ReadWait);
        Assert.Equal(TimeSpan.FromMilliseconds(100), defaults.FlightGap);
        Assert.Equal(24, defaults.MaxDatagrams);
        Assert.Equal(1250, defaults.DatagramSize);
        _ = new UdpLookSiteProbe();

        LookProbeOptions[] invalid =
        [
            new LookProbeOptions { Samples = 0 },
            new LookProbeOptions { Samples = 5 },
            new LookProbeOptions { Samples = 4, MaxAttempts = 3 },
            new LookProbeOptions { ReadWait = TimeSpan.Zero },
            new LookProbeOptions { FlightGap = TimeSpan.Zero },
            new LookProbeOptions { MaxDatagrams = 0 },
            new LookProbeOptions { MaxDatagrams = 25 },
            new LookProbeOptions { DatagramSize = 1199 },
            new LookProbeOptions { DatagramSize = 16385 },
        ];
        foreach (LookProbeOptions options in invalid)
            Assert.Throws<ArgumentOutOfRangeException>(() => new UdpLookSiteProbe(options));
    }

    [Fact]
    public async Task Probe_RejectsBadSiteConfiguration_BeforeDns()
    {
        var probe = new UdpLookSiteProbe(new LookProbeOptions { Samples = 1, MaxAttempts = 1, ReadWait = TimeSpan.FromMilliseconds(20), FlightGap = TimeSpan.FromMilliseconds(20) });
        LookConfigurationException literal = await Assert.ThrowsAsync<LookConfigurationException>(async () => await probe.ProbeAsync("127.0.0.1", 443, "127.0.0.1", CancellationToken.None));
        Assert.Equal(LookErrorCodes.SiteUnsuitable, literal.Code);
        LookConfigurationException port = await Assert.ThrowsAsync<LookConfigurationException>(async () => await probe.ProbeAsync("example.test", 0, "example.test", CancellationToken.None));
        Assert.Equal(LookErrorCodes.SiteUnsuitable, port.Code);
        LookConfigurationException mismatch = await Assert.ThrowsAsync<LookConfigurationException>(async () => await probe.ProbeAsync("example.test", 443, "other.test", CancellationToken.None));
        Assert.Equal(LookErrorCodes.SiteUnsuitable, mismatch.Code);
    }

    [Fact]
    public async Task Probe_NoResponse_RetriesAndFailsWithNoValidSample()
    {
        using var sink = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)sink.LocalEndPoint!).Port;
        var probe = new UdpLookSiteProbe(new LookProbeOptions
        {
            Samples = 1,
            MaxAttempts = 2,
            ReadWait = TimeSpan.FromMilliseconds(50),
            FlightGap = TimeSpan.FromMilliseconds(20),
        });

        var stopwatch = Stopwatch.StartNew();
        // Cancellation timers and the outer wait run on the thread pool, which can be busy with the rest of the test suite.
        // The attempt count is the retry contract; wall-clock duration is not a useful upper bound on shared runners.
        LookProbeException error = await Assert.ThrowsAsync<LookProbeException>(async () => await probe.ProbeAsync("localhost", port, "localhost", CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(120));
        stopwatch.Stop();
        Assert.Equal(LookProbeError.NoValidSample, error.Error);
        Assert.Contains("NoResponse", error.Message);
        Assert.Contains("2 attempt(s)", error.Message);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(70), $"The two read waits should take at least 70 ms; elapsed {stopwatch.Elapsed.TotalMilliseconds:0} ms.");
    }
}

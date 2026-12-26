using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Obfs;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliSocks5ControlTests
{
    private const string ProfileEnvName = "TSUBASA_M6_PROFILE_PW";
    private const string ProfileEnvValue = "control-profile-env-value";
    private const string FallbackEnvName = "TSUBASA_PASSWORD";
    private const string FallbackEnvValue = "control-fallback-value-not-used";
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(30);

    private static ClientProfile Profile(int serverPort, string envName, ObfsPrefix obfs = ObfsPrefix.Off, bool harq = false, bool reorder = false, int repairs = 8) => new()
    {
        Name = "control-profile",
        ServerHost = "127.0.0.1",
        ServerPort = serverPort,
        PasswordEnvironmentVariable = envName,
        FecGeneration = 16,
        FecRepairs = repairs,
        Harq = harq,
        Reorder = reorder,
        ObfsPrefix = obfs,
    };

    private static string SaveProfile(TempDir dir, ClientProfile profile, string fileName = "profile.json")
    {
        string path = Path.Combine(dir.Path, fileName);
        new ProfileStore(path).Save(profile);
        return path;
    }

    private static RunOptions Parse(string[] args, IReadOnlyDictionary<string, string?> environment)
        => CommandLine.Parse(args, name => environment.TryGetValue(name, out string? value) ? value : null);

    private static RunOptions Parse(string[] args, params (string Name, string? Value)[] environment)
    {
        var lookup = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in environment) lookup[pair.Name] = pair.Value;
        return Parse(args, lookup);
    }

    [Fact]
    public void Profile_SuppliesServerObfsPasswordAndDefaultListen()
    {
        using var dir = new TempDir();
        string path = SaveProfile(dir, Profile(42000, ProfileEnvName, ObfsPrefix.Tls, harq: true, reorder: true));
        var requested = new List<string>();
        RunOptions options = CommandLine.Parse(new[] { "socks5", "--profile", path }, name =>
        {
            requested.Add(name);
            return name == ProfileEnvName ? ProfileEnvValue : "wrong-fallback-value";
        });

        Assert.Equal("socks5", options.Command);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 1080), options.Listen);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 42000), options.Target);
        Assert.Equal(ProfileEnvValue, options.Password);
        Assert.Equal(ObfsPrefixStyle.TlsRecord, options.Obfs);
        Assert.False(options.Control);
        Assert.False(options.AdaptiveFec);
        Assert.Equal(new[] { ProfileEnvName }, requested);
        Assert.NotNull(options.ProfileWarning);
        Assert.Contains("control-profile", options.ProfileWarning);
        Assert.Contains("fecGeneration=16", options.ProfileWarning);
        Assert.Contains("fecRepairs=8", options.ProfileWarning);
        Assert.Contains("harq=true", options.ProfileWarning);
        Assert.Contains("reorder=true", options.ProfileWarning);
        Assert.Contains("do not apply in socks5 stream mode", options.ProfileWarning);
        Assert.Contains("ignored", options.ProfileWarning);
    }

    [Fact]
    public void Profile_ExplicitFlagsOverrideProfileAndControlIsAccepted()
    {
        using var dir = new TempDir();
        string path = SaveProfile(dir, Profile(42000, ProfileEnvName, ObfsPrefix.Tls, harq: true, reorder: true));
        RunOptions options = Parse(new[]
        {
            "socks5", "--profile", path, "--listen", "127.0.0.1:0", "--server", "127.0.0.1:43000",
            "--password", "cli-flag-value", "--obfs", "--obfs-prefix", "random", "--control",
        });
        Assert.Equal(IPAddress.Loopback, options.Listen.Address);
        Assert.Equal(0, options.Listen.Port);
        Assert.Equal(43000, options.Target!.Port);
        Assert.Equal("cli-flag-value", options.Password);
        Assert.Equal(ObfsPrefixStyle.Random, options.Obfs);
        Assert.True(options.Control);
        Assert.NotNull(options.ProfileWarning);
    }

    [Fact]
    public void Profile_ObfsPrecedenceFollowsDocumentedRules()
    {
        using var dir = new TempDir();
        string tlsPath = SaveProfile(dir, Profile(42000, ProfileEnvName, ObfsPrefix.Tls), "tls.json");
        string randomPath = SaveProfile(dir, Profile(42000, ProfileEnvName, ObfsPrefix.Random), "random.json");
        string offPath = SaveProfile(dir, Profile(42000, ProfileEnvName, ObfsPrefix.Off), "off.json");
        var env = new Dictionary<string, string?> { [ProfileEnvName] = ProfileEnvValue };

        Assert.Equal(ObfsPrefixStyle.TlsRecord, Parse(new[] { "socks5", "--profile", tlsPath }, env).Obfs);
        Assert.Equal(ObfsPrefixStyle.TlsRecord, Parse(new[] { "socks5", "--profile", tlsPath, "--obfs" }, env).Obfs);
        Assert.Equal(ObfsPrefixStyle.Random, Parse(new[] { "socks5", "--profile", tlsPath, "--obfs-prefix", "random" }, env).Obfs);
        Assert.Equal(ObfsPrefixStyle.Random, Parse(new[] { "socks5", "--profile", randomPath }, env).Obfs);
        Assert.Equal(ObfsPrefixStyle.Random, Parse(new[] { "socks5", "--profile", randomPath, "--obfs-prefix", "none" }, env).Obfs);
        Assert.Null(Parse(new[] { "socks5", "--profile", offPath }, env).Obfs);
        Assert.Equal(ObfsPrefixStyle.Random, Parse(new[] { "socks5", "--profile", offPath, "--obfs" }, env).Obfs);
        Assert.Equal(ObfsPrefixStyle.TlsRecord, Parse(new[] { "socks5", "--profile", offPath, "--obfs", "--obfs-prefix", "tls" }, env).Obfs);

        CommandLineException ex = Assert.Throws<CommandLineException>(() => Parse(new[] { "socks5", "--profile", offPath, "--obfs-prefix", "tls" }, env));
        Assert.Contains("--obfs-prefix requires --obfs", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Profile_MissingPasswordEnvironmentVariable_IsClearAndNeverFallsBack(string? envValue)
    {
        using var dir = new TempDir();
        string path = SaveProfile(dir, Profile(42000, ProfileEnvName));
        var requested = new List<string>();
        CommandLineException ex = Assert.Throws<CommandLineException>(() => CommandLine.Parse(
            new[] { "socks5", "--profile", path, "--control" },
            name =>
            {
                requested.Add(name);
                return name == FallbackEnvName ? FallbackEnvValue : envValue;
            }));

        Assert.Contains("control-profile", ex.Message);
        Assert.Contains(ProfileEnvName, ex.Message);
        Assert.Contains("not set or empty", ex.Message);
        Assert.DoesNotContain(FallbackEnvValue, ex.Message);
        Assert.DoesNotContain(ProfileEnvValue, ex.Message);
        Assert.Equal(new[] { ProfileEnvName }, requested);
    }

    [Fact]
    public void Profile_MissingOrMalformedFile_IsReportedAsCommandLineError()
    {
        using var dir = new TempDir();
        string missing = Path.Combine(dir.Path, "does-not-exist.json");
        CommandLineException missingEx = Assert.Throws<CommandLineException>(() => Parse(new[] { "socks5", "--profile", missing }, new Dictionary<string, string?>()));
        Assert.Contains("--profile", missingEx.Message);
        Assert.Contains(missing, missingEx.Message);

        string malformed = Path.Combine(dir.Path, "malformed.json");
        File.WriteAllText(malformed, "{ not json");
        CommandLineException malformedEx = Assert.Throws<CommandLineException>(() => Parse(new[] { "socks5", "--profile", malformed }, new Dictionary<string, string?>()));
        Assert.Contains("--profile", malformedEx.Message);
        Assert.Contains(malformed, malformedEx.Message);

        string blank = Path.Combine(dir.Path, "blank.json");
        File.WriteAllText(blank, "   ");
        Assert.Throws<CommandLineException>(() => Parse(new[] { "socks5", "--profile", blank }, new Dictionary<string, string?>()));
    }

    [Fact]
    public void ControlAndProfile_AreSocks5Only_AndDefaultsWithoutProfileAreUnchanged()
    {
        var legacyEnv = new Dictionary<string, string?> { [FallbackEnvName] = FallbackEnvValue };
        CommandLineException controlEx = Assert.Throws<CommandLineException>(() => Parse(
            new[] { "client", "--listen", "127.0.0.1:41000", "--server", "127.0.0.1:42000", "--password", "x", "--control" }, legacyEnv));
        Assert.Contains("unknown option '--control'", controlEx.Message);
        CommandLineException relayEx = Assert.Throws<CommandLineException>(() => Parse(
            new[] { "relay", "--listen", "127.0.0.1:41000", "--password", "x", "--profile", "unused.json" }, legacyEnv));
        Assert.Contains("unknown option '--profile'", relayEx.Message);

        RunOptions legacy = Parse(new[] { "socks5", "--listen", "127.0.0.1:41000", "--server", "127.0.0.1:42000" }, legacyEnv);
        Assert.Equal(FallbackEnvValue, legacy.Password);
        Assert.False(legacy.Control);
        Assert.Null(legacy.ProfileWarning);
        Assert.Null(legacy.Obfs);
        Assert.Equal(41000, legacy.Listen.Port);
        Assert.False(legacy.AdaptiveFec);

        Assert.Throws<CommandLineException>(() => Parse(new[] { "socks5", "--server", "127.0.0.1:42000" }, legacyEnv));

        RunOptions ephemeral = Parse(new[] { "socks5", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:42000" }, legacyEnv);
        Assert.Equal(0, ephemeral.Listen.Port);
        CommandLineException clientZero = Assert.Throws<CommandLineException>(() => Parse(
            new[] { "client", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:42000", "--password", "x" }, legacyEnv));
        Assert.Contains("port must be 1..65535", clientZero.Message);

        CommandLineException controlValue = Assert.Throws<CommandLineException>(() => Parse(new[] { "socks5", "--control=1" }, legacyEnv));
        Assert.Contains("--control takes no value", controlValue.Message);
    }

    [Fact]
    public void Help_DocumentsControlProfileAndMeasurementContract()
    {
        var socks = new StringWriter();
        CommandLine.WriteSocks5(socks);
        string text = socks.ToString();
        foreach (string expected in new[]
        {
            "--profile", "--control", "Precedence", "every 500 ms", "bytesUp", "bytesDown",
            "activeConnections", "totalConnections", "timestampMs", "stopped", "127.0.0.1:1080",
            "ignored", "do not apply in socks5 stream mode", "payload bytes", "OS-assigned port",
            "mixed", "SOCKS5 + HTTP", "absolute-form", "origin-form", "HTTP proxy",
        })
        {
            Assert.Contains(expected, text);
        }

        var general = new StringWriter();
        CommandLine.WriteGeneral(general);
        Assert.Contains("--profile", general.ToString());
        Assert.Contains("--control", general.ToString());
        Assert.Contains("HTTP proxy", general.ToString());
    }

    [Fact]
    public void Counters_TrackConnectionsAndBytes()
    {
        var counters = new Socks5Counters();
        Assert.Equal(new Socks5Statistics(0, 0, 0, 0), counters.Snapshot());
        counters.ConnectionAccepted();
        counters.ConnectionAccepted();
        counters.ConnectionClosed();
        counters.AddBytesUp(1024);
        counters.AddBytesUp(0);
        counters.AddBytesUp(-5);
        counters.AddBytesDown(512);
        counters.AddBytesDown(0);
        Assert.Equal(new Socks5Statistics(1, 2, 1024, 512), counters.Snapshot());
        counters.ConnectionClosed();
        Assert.Equal(0, counters.Snapshot().ActiveConnections);
        Assert.Equal(2, counters.Snapshot().TotalConnections);
    }

    [Fact]
    public async Task Counters_SnapshotsStayCoherentUnderConcurrentUpdates()
    {
        const int workers = 4;
        const int iterations = 1500;
        const int bytesPerIteration = 3;
        var counters = new Socks5Counters();
        using var start = new ManualResetEventSlim(false);
        using var stopReaders = new CancellationTokenSource();
        const int readerCount = 2;
        var firstSamples = Enumerable.Range(0, readerCount)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        Task[] writers = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
        {
            start.Wait();
            for (int i = 0; i < iterations; i++)
            {
                counters.ConnectionAccepted();
                counters.AddBytesUp(bytesPerIteration);
                counters.AddBytesDown(bytesPerIteration);
                counters.ConnectionClosed();
            }
        })).ToArray();
        Task<int>[] readers = Enumerable.Range(0, readerCount).Select(readerIndex => Task.Run(() =>
        {
            int samples = 0;
            start.Wait();
            while (!stopReaders.IsCancellationRequested)
            {
                Socks5Statistics snapshot = counters.Snapshot();
                Assert.InRange(snapshot.ActiveConnections, 0, snapshot.TotalConnections);
                Assert.True(snapshot.BytesUp >= snapshot.BytesDown, $"bytesUp={snapshot.BytesUp} bytesDown={snapshot.BytesDown}");
                Assert.True(snapshot.BytesUp <= snapshot.TotalConnections * bytesPerIteration, $"bytesUp={snapshot.BytesUp} total={snapshot.TotalConnections}");
                samples++;
                // Signal only after a successful snapshot so the test never depends on the
                // writers being slow enough for readers to get scheduled first.
                if (samples == 1)
                    firstSamples[readerIndex].TrySetResult();
                Thread.SpinWait(64);
            }
            return samples;
        })).ToArray();
        start.Set();
        await Task.WhenAll(firstSamples.Select(source => source.Task)).WaitAsync(TimeSpan.FromSeconds(30));
        await Task.WhenAll(writers);
        stopReaders.Cancel();
        int[] samples = await Task.WhenAll(readers);
        Assert.All(samples, count => Assert.True(count > 0, "a reader did not sample"));
        Socks5Statistics final = counters.Snapshot();
        Assert.Equal(0, final.ActiveConnections);
        Assert.Equal(workers * iterations, final.TotalConnections);
        Assert.Equal(workers * iterations * (long)bytesPerIteration, final.BytesUp);
        Assert.Equal(final.BytesUp, final.BytesDown);
    }

    [Fact]
    public async Task SpawnedCli_ProfileWithMissingPassword_FailsCleanlyWithoutStdoutOrSecretLeak()
    {
        using var dir = new TempDir();
        string path = SaveProfile(dir, Profile(41111, ProfileEnvName));
        await using ChildCli child = ChildCli.Start(
            new[] { "socks5", "--profile", path, "--control" },
            new Dictionary<string, string?> { [ProfileEnvName] = null, [FallbackEnvName] = FallbackEnvValue });
        int exitCode = await child.WaitForExitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, exitCode);
        Assert.Empty(child.StdoutSnapshot());
        string stderr = child.StderrText();
        Assert.Contains(ProfileEnvName, stderr);
        Assert.Contains("not set or empty", stderr);
        Assert.DoesNotContain(FallbackEnvValue, stderr);
        Assert.DoesNotContain(ProfileEnvValue, stderr);
    }

    [Fact]
    public async Task SpawnedCli_MissingOrMalformedProfile_ExitsNonzeroWithStderrOnly()
    {
        using var dir = new TempDir();
        string missing = Path.Combine(dir.Path, "no-such-profile.json");
        await using (ChildCli child = ChildCli.Start(new[] { "socks5", "--profile", missing, "--control" }, new Dictionary<string, string?>()))
        {
            Assert.NotEqual(0, await child.WaitForExitAsync(TimeSpan.FromSeconds(30)));
            Assert.Empty(child.StdoutSnapshot());
            Assert.Contains("--profile", child.StderrText());
            Assert.Contains(missing, child.StderrText());
        }

        string malformed = Path.Combine(dir.Path, "malformed.json");
        File.WriteAllText(malformed, "{ not json");
        await using (ChildCli child = ChildCli.Start(new[] { "socks5", "--profile", malformed, "--control" }, new Dictionary<string, string?>()))
        {
            Assert.NotEqual(0, await child.WaitForExitAsync(TimeSpan.FromSeconds(30)));
            Assert.Empty(child.StdoutSnapshot());
            Assert.Contains("--profile", child.StderrText());
            Assert.Contains(malformed, child.StderrText());
        }
    }

    [Fact]
    public async Task SpawnedCli_ControlEventsAndEchoPath_ReportCoherentCounters()
    {
        using var dir = new TempDir();
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(ProfileEnvValue);
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        await using var echo = new EchoServer();
        try
        {
            string path = SaveProfile(dir, Profile(relayPort, ProfileEnvName, harq: true, reorder: true));
            await using ChildCli child = ChildCli.Start(
                new[] { "socks5", "--profile", path, "--listen", "127.0.0.1:0", "--control" },
                new Dictionary<string, string?> { [ProfileEnvName] = ProfileEnvValue, [FallbackEnvName] = "control-wrong-fallback-value" });

            (int readyIndex, JsonElement ready) = await child.WaitForEventAsync("ready", 0, null, EventTimeout);
            Assert.Equal(1, ready.GetProperty("v").GetInt32());
            Assert.Equal("socks5", ready.GetProperty("command").GetString());
            string listen = ready.GetProperty("listen").GetString()!;
            Assert.True(listen.StartsWith("127.0.0.1:", StringComparison.Ordinal), listen);
            Assert.True(IPEndPoint.TryParse(listen, out IPEndPoint? listenEndPoint), listen);
            Assert.NotNull(listenEndPoint);
            Assert.NotEqual(0, listenEndPoint!.Port);
            Assert.Equal($"127.0.0.1:{relayPort}", ready.GetProperty("server").GetString());
            AssertJsonPropertyNames(ready, "v", "event", "command", "listen", "server");

            (int immediateIndex, JsonElement immediate) = await child.WaitForEventAsync("stats", readyIndex + 1, null, TimeSpan.FromSeconds(5));
            Assert.Equal(readyIndex + 1, immediateIndex);
            Assert.Equal(0, immediate.GetProperty("activeConnections").GetInt64());
            Assert.Equal(0, immediate.GetProperty("totalConnections").GetInt64());
            Assert.Equal(0, immediate.GetProperty("bytesUp").GetInt64());
            Assert.Equal(0, immediate.GetProperty("bytesDown").GetInt64());
            Assert.True(immediate.GetProperty("timestampMs").GetInt64() > 1_700_000_000_000L);
            AssertJsonPropertyNames(immediate, "v", "event", "timestampMs", "activeConnections", "totalConnections", "bytesUp", "bytesDown");

            (_, string warningLine) = await child.WaitForStderrAsync(
                line => line.Contains("warning", StringComparison.Ordinal) && line.Contains("do not apply in socks5 stream mode", StringComparison.Ordinal),
                EventTimeout);
            Assert.Contains("control-profile", warningLine);
            Assert.Contains("fecGeneration=", warningLine);
            Assert.Contains("fecRepairs=", warningLine);
            Assert.Contains("harq=", warningLine);
            Assert.Contains("reorder=", warningLine);

            byte[] payload = new byte[4096];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 31) + 7);
            int activeIndex;
            using (TcpClient client = await ConnectSocks5Async(listenEndPoint.Port, echo.Port))
            {
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync(payload, CancellationToken.None);
                byte[] echoed = new byte[payload.Length];
                await stream.ReadExactlyAsync(echoed, CancellationToken.None);
                Assert.Equal(payload, echoed);

                JsonElement activeStats;
                (activeIndex, activeStats) = await child.WaitForEventAsync(
                    "stats", immediateIndex + 1,
                    root => root.GetProperty("activeConnections").GetInt64() == 1,
                    EventTimeout);
                Assert.Equal(1, activeStats.GetProperty("totalConnections").GetInt64());
                Assert.Equal((long)payload.Length, activeStats.GetProperty("bytesUp").GetInt64());
                Assert.Equal((long)payload.Length, activeStats.GetProperty("bytesDown").GetInt64());
            }

            (_, JsonElement closedStats) = await child.WaitForEventAsync(
                "stats", activeIndex + 1,
                root => root.GetProperty("activeConnections").GetInt64() == 0 && root.GetProperty("totalConnections").GetInt64() == 1,
                EventTimeout);
            Assert.Equal((long)payload.Length, closedStats.GetProperty("bytesUp").GetInt64());
            Assert.Equal((long)payload.Length, closedStats.GetProperty("bytesDown").GetInt64());

            long[] stamps = child.StatsTimestamps();
            Assert.True(stamps.Length >= 3, $"expected ready-time, active and closed stats events, saw {stamps.Length}");
            // The payload timestampMs is wall-clock time and can step when a CI VM adjusts its clock.
            // Measure cadence with the monotonic Stopwatch time at which each stdout line was received.
            double[] arrivalGapsMs = child.StatsArrivalGapsMilliseconds();
            Assert.Equal(stamps.Length - 1, arrivalGapsMs.Length);
            for (int i = 0; i < arrivalGapsMs.Length; i++)
            {
                double gap = arrivalGapsMs[i];
                Assert.True(gap >= 400, $"stats arrival gap {i + 1} was {gap:F1} ms; the timer period is 500 ms");
                Assert.True(gap < 10_000, $"stats arrival gap {i + 1} was {gap:F1} ms; timer appears stalled");
            }

            child.AssertOnlyDocumentedEvents();
            int warningCount = child.StderrLinesSnapshot().Count(line => line.Contains("warning", StringComparison.Ordinal));
            Assert.Equal(1, warningCount);
            Assert.Contains("ready listen=", string.Join("\n", child.StderrLinesSnapshot()));
        }
        finally
        {
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task SpawnedCli_WithoutControl_LeavesStdoutEmpty()
    {
        using var dir = new TempDir();
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(ProfileEnvValue);
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        try
        {
            string path = SaveProfile(dir, Profile(relayPort, ProfileEnvName));
            await using ChildCli child = ChildCli.Start(
                new[] { "socks5", "--profile", path, "--listen", "127.0.0.1:0" },
                new Dictionary<string, string?> { [ProfileEnvName] = ProfileEnvValue });
            (_, string readyLine) = await child.WaitForStderrAsync(
                line => line.Contains("ready listen=", StringComparison.Ordinal), EventTimeout);
            Assert.Contains("listen=127.0.0.1:", readyLine);
            await child.WaitForStderrAsync(line => line.Contains("warning", StringComparison.Ordinal), EventTimeout);
            await Task.Delay(300);
            Assert.Empty(child.StdoutSnapshot());
            Assert.Equal(1, child.StderrLinesSnapshot().Count(line => line.Contains("warning", StringComparison.Ordinal)));
        }
        finally
        {
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_ControlStream_EmitsFinalStatsAndStoppedOnCancellation()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(ProfileEnvValue);
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        await using var echo = new EchoServer();
        using var proxyCts = new CancellationTokenSource();
        var capture = new CaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "ready"),
                EventTimeout, () => $"no ready event on the injected control stream: {capture.Text}");
            List<JsonElement> initial = ParseControlEvents(capture.Text);
            Assert.Equal("ready", EventName(initial[0]));
            Assert.Equal("stats", EventName(initial[1]));
            Assert.Equal(0, initial[1].GetProperty("totalConnections").GetInt64());
            IPEndPoint listenEndPoint = IPEndPoint.Parse(initial[0].GetProperty("listen").GetString()!);

            byte[] payload = new byte[2048];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 17) + 3);
            using (TcpClient client = await ConnectSocks5Async(listenEndPoint.Port, echo.Port))
            {
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync(payload, CancellationToken.None);
                byte[] echoed = new byte[payload.Length];
                await stream.ReadExactlyAsync(echoed, CancellationToken.None);
                Assert.Equal(payload, echoed);
                await WaitUntilAsync(
                    () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "stats" && root.GetProperty("activeConnections").GetInt64() == 1),
                    EventTimeout, () => $"no active stats event on the injected control stream: {capture.Text}");
            }

            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(TimeSpan.FromSeconds(20)));
            List<JsonElement> events = ParseControlEvents(capture.Text);
            Assert.Equal("stopped", EventName(events[^1]));
            JsonElement finalStats = events[^2];
            Assert.Equal("stats", EventName(finalStats));
            Assert.Equal(0, finalStats.GetProperty("activeConnections").GetInt64());
            Assert.Equal(1, finalStats.GetProperty("totalConnections").GetInt64());
            Assert.Equal((long)payload.Length, finalStats.GetProperty("bytesUp").GetInt64());
            Assert.Equal((long)payload.Length, finalStats.GetProperty("bytesDown").GetInt64());
            Assert.Equal(2, events.Count(root => EventName(root) == "stats" && root.GetProperty("bytesUp").GetInt64() == payload.Length));
            int lastConnectionIndex = events.FindLastIndex(root => EventName(root) == "connection");
            Assert.True(lastConnectionIndex >= 0 && lastConnectionIndex < events.Count - 2,
                "expected a flushed connection event before the final stats and stopped events");
            JsonElement finalConnection = events[lastConnectionIndex];
            AssertJsonPropertyNames(finalConnection, "v", "event", "id", "protocol", "targetHost", "targetPort",
                "connectedAtMs", "closedAtMs", "bytesUp", "bytesDown", "state", "error");
            Assert.Equal(1, finalConnection.GetProperty("v").GetInt32());
            Assert.True(finalConnection.GetProperty("id").GetInt64() > 0);
            Assert.Equal("socks5", finalConnection.GetProperty("protocol").GetString());
            Assert.Equal("127.0.0.1", finalConnection.GetProperty("targetHost").GetString());
            Assert.Equal(echo.Port, finalConnection.GetProperty("targetPort").GetInt32());
            Assert.Equal("closed", finalConnection.GetProperty("state").GetString());
            Assert.Equal((long)payload.Length, finalConnection.GetProperty("bytesUp").GetInt64());
            Assert.Equal((long)payload.Length, finalConnection.GetProperty("bytesDown").GetInt64());
            Assert.Equal(JsonValueKind.Null, finalConnection.GetProperty("error").ValueKind);
            Assert.True(finalConnection.GetProperty("closedAtMs").GetInt64() >=
                finalConnection.GetProperty("connectedAtMs").GetInt64());
            Assert.Contains(events, root => EventName(root) == "connection" && root.GetProperty("state").GetString() == "open");
            Assert.Contains(events, root => EventName(root) == "connection" && root.GetProperty("state").GetString() == "closed");
            Assert.Single(events, root => EventName(root) == "ready");
            Assert.Single(events, root => EventName(root) == "stopped");
            Assert.Equal(1, events[^1].GetProperty("v").GetInt32());
            AssertJsonPropertyNames(events[^1], "v", "event");
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task InjectedControl_ReportsUnreachableRelayWhileLocalStatsContinue()
    {
        int relayPort = GetFreeUdpPort();
        byte[] testPsk = PasswordKeyDerivation.DerivePsk("control-health-probe-test-value-01");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), testPsk, relayCts.Token));
        await Task.Delay(250);
        using var proxyCts = new CancellationTokenSource();
        var capture = new CaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), testPsk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "health" && root.GetProperty("peerReachable").GetBoolean()),
                EventTimeout, () => $"no reachable health event on the injected control stream: '{capture.Text}' proxyStatus={proxyTask.Status} proxyError={proxyTask.Exception}");

            relayCts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(20)));
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "health" && !root.GetProperty("peerReachable").GetBoolean()),
                TimeSpan.FromSeconds(15), () => $"relay loss was never reported as unreachable: {capture.Text}");
            Assert.False(proxyTask.IsCompleted, "The local engine must remain up so its counters and health can be observed.");

            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(TimeSpan.FromSeconds(20)));
            List<JsonElement> events = ParseControlEvents(capture.Text);
            int lastHealth = events.FindLastIndex(root => EventName(root) == "health");
            int lastStatsBeforeStop = events.FindLastIndex(root => EventName(root) == "stats");
            Assert.True(lastHealth >= 0 && !events[lastHealth].GetProperty("peerReachable").GetBoolean());
            Assert.True(lastStatsBeforeStop > lastHealth, "Local stats must keep flowing after the relay becomes unreachable.");
            Assert.Equal("stopped", EventName(events[^1]));
            Assert.Equal("stats", EventName(events[^2]));
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task InjectedControl_ConnectionEventWriteFailureDoesNotBreakProxy()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("control-control-failure-test-value");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        await using var echo = new EchoServer();
        using var proxyCts = new CancellationTokenSource();
        var capture = new FaultingControlStream { BlockConnectionWrites = false };
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "ready"),
                EventTimeout, () => $"no ready event before the injected control failure: {capture.Text}");
            List<JsonElement> initial = ParseControlEvents(capture.Text);
            IPEndPoint listenEndPoint = IPEndPoint.Parse(initial[0].GetProperty("listen").GetString()!);

            byte[] payload = new byte[128];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 11) + 5);
            using (TcpClient first = await ConnectSocks5Async(listenEndPoint.Port, echo.Port))
            {
                NetworkStream stream = first.GetStream();
                await stream.WriteAsync(payload, CancellationToken.None);
                byte[] echoed = new byte[payload.Length];
                await stream.ReadExactlyAsync(echoed, CancellationToken.None);
                Assert.Equal(payload, echoed);
                await capture.ConnectionWriteObserved.WaitAsync(TimeSpan.FromSeconds(15));

                // The first flow is still open and the stats writer has failed. Proxying must continue.
                byte[] secondPayload = new byte[256];
                for (int i = 0; i < secondPayload.Length; i++) secondPayload[i] = (byte)((i * 23) + 9);
                using (TcpClient second = await ConnectSocks5Async(listenEndPoint.Port, echo.Port))
                {
                    NetworkStream secondStream = second.GetStream();
                    await secondStream.WriteAsync(secondPayload, CancellationToken.None);
                    byte[] secondEchoed = new byte[secondPayload.Length];
                    await secondStream.ReadExactlyAsync(secondEchoed, CancellationToken.None);
                    Assert.Equal(secondPayload, secondEchoed);
                }
            }

            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.True(capture.ConnectionWriteObserved.IsCompletedSuccessfully);
        }
        finally
        {
            capture.Release();
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task InjectedControl_BlockedConnectionEventWriteDoesNotBlockProxy()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("control-control-slow-test-value");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        await using var echo = new EchoServer();
        using var proxyCts = new CancellationTokenSource();
        var capture = new FaultingControlStream { BlockConnectionWrites = true };
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture));
        try
        {
            await WaitUntilAsync(
                () => ParseControlEvents(capture.Text).Any(root => EventName(root) == "ready"),
                EventTimeout, () => $"no ready event on the gated control stream: {capture.Text}");
            List<JsonElement> initial = ParseControlEvents(capture.Text);
            IPEndPoint listenEndPoint = IPEndPoint.Parse(initial[0].GetProperty("listen").GetString()!);

            byte[] payload = new byte[128];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 13) + 1);
            using (TcpClient first = await ConnectSocks5Async(listenEndPoint.Port, echo.Port))
            {
                NetworkStream stream = first.GetStream();
                await stream.WriteAsync(payload, CancellationToken.None);
                byte[] echoed = new byte[payload.Length];
                await stream.ReadExactlyAsync(echoed, CancellationToken.None);
                Assert.Equal(payload, echoed);
                await capture.ConnectionWriteObserved.WaitAsync(TimeSpan.FromSeconds(15));

                // The stats loop is blocked inside a control write. A new flow must still be served.
                byte[] secondPayload = new byte[256];
                for (int i = 0; i < secondPayload.Length; i++) secondPayload[i] = (byte)((i * 31) + 7);
                using (TcpClient second = await ConnectSocks5Async(listenEndPoint.Port, echo.Port))
                {
                    NetworkStream secondStream = second.GetStream();
                    await secondStream.WriteAsync(secondPayload, CancellationToken.None);
                    byte[] secondEchoed = new byte[secondPayload.Length];
                    await secondStream.ReadExactlyAsync(secondEchoed, CancellationToken.None);
                    Assert.Equal(secondPayload, secondEchoed);
                }
            }

            capture.Release();
            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        finally
        {
            capture.Release();
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.ConnectionRefused)]
    [InlineData(SocketError.HostDown)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.NetworkDown)]
    [InlineData(SocketError.NetworkReset)]
    [InlineData(SocketError.NetworkUnreachable)]
    public void TransientUdpReceiveErrorsDoNotStopTheLocalProxy(SocketError error)
    {
        Assert.True(StreamRelayRuntime.IsTransientTunnelReceiveError(error));
    }

    [Theory]
    [InlineData(SocketError.OperationAborted)]
    [InlineData(SocketError.NotSocket)]
    [InlineData(SocketError.AccessDenied)]
    [InlineData(SocketError.InvalidArgument)]
    [InlineData(SocketError.TimedOut)]
    [InlineData(SocketError.MessageSize)]
    public void FatalUdpReceiveErrorsStillFailTheTunnelLoop(SocketError error)
    {
        Assert.False(StreamRelayRuntime.IsTransientTunnelReceiveError(error));
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.ConnectionRefused)]
    public void HandshakeRetriesOnlyPortUnreachableIndications(SocketError error)
    {
        Assert.True(StreamRelayRuntime.IsTransientHandshakeError(error));
    }

    [Theory]
    [InlineData(SocketError.HostDown)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.NetworkDown)]
    [InlineData(SocketError.NetworkReset)]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.OperationAborted)]
    [InlineData(SocketError.TimedOut)]
    [InlineData(SocketError.AccessDenied)]
    public void HandshakePermanentSocketErrorsFailImmediately(SocketError error)
    {
        Assert.False(StreamRelayRuntime.IsTransientHandshakeError(error));
    }

    [Fact]
    public async Task RelayServer_NegotiatesDatagramCapability_AndRejectsLoopbackUdpOpen()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("relay-udp-cli-test-value");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Connect(new IPEndPoint(IPAddress.Loopback, relayPort));
            var buffer = new byte[4096];
            HandshakeInitiatorResult? finished = null;
            using var handshakeCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (finished is null)
            {
                var initiator = new HandshakeInitiator(
                    psk, ProtocolConstants.Version, ProtocolConstants.Version,
                    ProtocolV2.CapTsm | RelayDatagramProtocol.Capability);
                try
                {
                    socket.Send(initiator.CreateInit());
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(handshakeCts.Token);
                    attempt.CancelAfter(TimeSpan.FromMilliseconds(250));
                    int received = await socket.ReceiveAsync(buffer, SocketFlags.None, attempt.Token);
                    HandshakeInitiatorResult result = initiator.Finish(buffer.AsSpan(0, received));
                    Assert.True(result.Succeeded, $"handshake failed: {result.Error}");
                    finished = result;
                }
                catch (OperationCanceledException) when (!handshakeCts.IsCancellationRequested)
                {
                    // The relay has not bound its socket yet; retry with a fresh initiator.
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
                {
                    // Before the relay binds, Windows surfaces the ICMP port-unreachable for an
                    // earlier probe as WSAECONNRESET on the connected UDP socket. Retry within
                    // the same bounded handshake deadline instead of failing the test.
                }
            }

            using Session session = finished!.Session!;
            Assert.NotEqual(0UL, session.NegotiatedCapabilities & ProtocolV2.CapTsm);
            Assert.NotEqual(0UL, session.NegotiatedCapabilities & RelayDatagramProtocol.Capability);

            socket.Send(session.Send(RelayDatagramProtocol.BuildOpenFrame(7, "127.0.0.1", 9)));
            using var replyCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            int replyBytes = await socket.ReceiveAsync(buffer, SocketFlags.None, replyCts.Token);
            SessionOpenResult opened = session.Open(buffer.AsSpan(0, replyBytes));
            Assert.Equal(SessionOpenStatus.Ok, opened.Status);
            Assert.NotNull(opened.Plaintext);
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext!);
            Assert.True(parsed.Success, $"outer frame rejected: {parsed.Error}");
            Assert.NotNull(parsed.Split);
            Assert.True(RelayDatagramProtocol.TryParseFrame(parsed.Split!.FrameBytes, out RelayDatagramPacket packet), "expected a relay datagram frame");
            Assert.Equal(RelayDatagramPacketType.OpenError, packet.Type);
            Assert.Equal(7u, packet.FlowId);
            Assert.Equal(RelayDatagramOpenError.TargetNotAllowed, packet.Error);
        }
        finally
        {
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = Directory.CreateTempSubdirectory("tsubasa-control-").FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task WaitQuietlyAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> describe)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed >= timeout) throw new TimeoutException(describe());
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    private static void AssertJsonPropertyNames(JsonElement element, params string[] expected)
    {
        string[] actual = element.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        string[] wanted = expected.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(wanted, actual);
    }

    private static string EventName(JsonElement element)
        => element.TryGetProperty("event", out JsonElement value) ? value.GetString() ?? string.Empty : string.Empty;

    private static List<JsonElement> ParseControlEvents(string text)
    {
        var events = new List<JsonElement>();
        int start = 0;
        while (true)
        {
            int newline = text.IndexOf('\n', start);
            if (newline < 0) break;
            string line = text[start..newline];
            start = newline + 1;
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            events.Add(doc.RootElement.Clone());
        }
        return events;
    }

    private static async Task<TcpClient> ConnectSocks5Async(int proxyPort, int targetPort)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, proxyPort, CancellationToken.None);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, CancellationToken.None);
            byte[] greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, CancellationToken.None);
            Assert.Equal(new byte[] { 5, 0 }, greeting);
            byte[] request = { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(targetPort >> 8), (byte)(targetPort & 0xFF) };
            await stream.WriteAsync(request, CancellationToken.None);
            byte[] replyHead = new byte[4];
            await stream.ReadExactlyAsync(replyHead, CancellationToken.None);
            Assert.Equal(new byte[] { 5, 0, 0, 1 }, replyHead);
            byte[] replyTail = new byte[6];
            await stream.ReadExactlyAsync(replyTail, CancellationToken.None);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    if (_cts.IsCancellationRequested) break;
                    continue;
                }
                _ = Task.Run(() => EchoAsync(client));
            }
        }

        private async Task EchoAsync(TcpClient client)
        {
            CancellationToken token = _cts.Token;
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    byte[] buffer = new byte[8192];
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                        if (read == 0) return;
                        await stream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class CaptureStream : Stream
    {
        private readonly object _sync = new();
        private readonly MemoryStream _buffer = new();

        public string Text
        {
            get
            {
                lock (_sync) return Encoding.UTF8.GetString(_buffer.GetBuffer(), 0, checked((int)_buffer.Length));
            }
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_sync) _buffer.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_sync) _buffer.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FaultingControlStream : Stream
    {
        private const string ConnectionEventMarker = "\"event\":\"connection\"";
        private readonly object _sync = new();
        private readonly MemoryStream _buffer = new();
        private readonly ManualResetEventSlim _blockGate = new(false);
        private readonly TaskCompletionSource _connectionWriteObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _interrupted;

        public bool BlockConnectionWrites { get; init; }

        public Task ConnectionWriteObserved => _connectionWriteObserved.Task;

        public string Text
        {
            get
            {
                lock (_sync) return Encoding.UTF8.GetString(_buffer.GetBuffer(), 0, checked((int)_buffer.Length));
            }
        }

        public void Release() => _blockGate.Set();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Handle(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Handle(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Handle(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private void Handle(ReadOnlySpan<byte> buffer)
        {
            bool interrupt = false;
            lock (_sync)
            {
                _buffer.Write(buffer);
                if (!_interrupted && Text.Contains(ConnectionEventMarker, StringComparison.Ordinal))
                {
                    _interrupted = true;
                    interrupt = true;
                }
            }

            if (!interrupt) return;
            _connectionWriteObserved.TrySetResult();
            if (BlockConnectionWrites)
            {
                if (!_blockGate.Wait(TimeSpan.FromSeconds(30)))
                    throw new IOException("injected control stream block timed out");
                return;
            }

            throw new IOException("injected control stream failure");
        }
    }

    private sealed class ChildCli : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly object _sync = new();
        private readonly List<string> _stdout = new();
        private readonly List<long> _stdoutArrivalTimestamps = new();
        private readonly List<string> _stderr = new();
        private readonly Task _stdoutPump;
        private readonly Task _stderrPump;

        private ChildCli(Process process)
        {
            _process = process;
            _stdoutPump = PumpAsync(process.StandardOutput, _stdout, _stdoutArrivalTimestamps);
            _stderrPump = PumpAsync(process.StandardError, _stderr);
        }

        public static ChildCli Start(string[] args, IReadOnlyDictionary<string, string?> environment)
        {
            string exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");
            if (!File.Exists(exe)) throw new InvalidOperationException($"CLI host not found next to the test assembly: {exe}");
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            };
            foreach (string arg in args) info.ArgumentList.Add(arg);
            info.Environment.Remove("TSUBASA_PASSWORD");
            foreach (var pair in environment)
            {
                if (pair.Value is null) info.Environment.Remove(pair.Key);
                else info.Environment[pair.Key] = pair.Value;
            }
            Process process = Process.Start(info) ?? throw new InvalidOperationException("failed to spawn the CLI process");
            return new ChildCli(process);
        }

        private async Task PumpAsync(StreamReader reader, List<string> target, List<long>? arrivalTimestamps = null)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    long receivedAt = Stopwatch.GetTimestamp();
                    lock (_sync)
                    {
                        target.Add(line);
                        arrivalTimestamps?.Add(receivedAt);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }

        public IReadOnlyList<string> StdoutSnapshot()
        {
            lock (_sync) return _stdout.ToArray();
        }

        public IReadOnlyList<string> StderrLinesSnapshot()
        {
            lock (_sync) return _stderr.ToArray();
        }

        public string StderrText() => string.Join("\n", StderrLinesSnapshot());

        private string Describe(string message)
        {
            bool exited;
            int exitCode = -1;
            try
            {
                exited = _process.HasExited;
                if (exited) exitCode = _process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                exited = false;
            }
            return $"{message}\nexited={exited} exitCode={exitCode}\nstdout:\n{string.Join("\n", StdoutSnapshot())}\nstderr:\n{StderrText()}";
        }

        public async Task<(int Index, JsonElement Event)> WaitForEventAsync(string eventName, int afterIndex, Func<JsonElement, bool>? predicate, TimeSpan timeout)
        {
            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                lock (_sync)
                {
                    for (int i = afterIndex; i < _stdout.Count; i++)
                    {
                        JsonDocument doc;
                        try { doc = JsonDocument.Parse(_stdout[i]); }
                        catch (JsonException) { continue; }
                        using (doc)
                        {
                            JsonElement root = doc.RootElement;
                            if (root.TryGetProperty("event", out JsonElement evt) && evt.GetString() == eventName && (predicate is null || predicate(root)))
                                return (i, root.Clone());
                        }
                    }
                }
                if (stopwatch.Elapsed >= timeout)
                    throw new TimeoutException(Describe($"timed out waiting for JSON event '{eventName}' after stdout index {afterIndex}"));
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        public async Task<(int Index, string Line)> WaitForStderrAsync(Func<string, bool> predicate, TimeSpan timeout)
        {
            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                lock (_sync)
                {
                    for (int i = 0; i < _stderr.Count; i++)
                        if (predicate(_stderr[i])) return (i, _stderr[i]);
                }
                if (stopwatch.Elapsed >= timeout)
                    throw new TimeoutException(Describe("timed out waiting for the expected stderr line"));
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        public async Task<int> WaitForExitAsync(TimeSpan timeout)
        {
            try { await _process.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TimeoutException(Describe($"CLI process did not exit within {timeout}")); }
            try { await Task.WhenAll(_stdoutPump, _stderrPump).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            return _process.ExitCode;
        }

        public long[] StatsTimestamps()
        {
            var stamps = new List<long>();
            lock (_sync)
            {
                foreach (string line in _stdout)
                {
                    using var doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("event", out JsonElement evt) && evt.GetString() == "stats")
                        stamps.Add(root.GetProperty("timestampMs").GetInt64());
                }
            }
            return stamps.ToArray();
        }

        public double[] StatsArrivalGapsMilliseconds()
        {
            var arrivals = new List<long>();
            lock (_sync)
            {
                for (int i = 0; i < _stdout.Count; i++)
                {
                    using var doc = JsonDocument.Parse(_stdout[i]);
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("event", out JsonElement evt) && evt.GetString() == "stats")
                        arrivals.Add(_stdoutArrivalTimestamps[i]);
                }
            }
            var gaps = new double[Math.Max(0, arrivals.Count - 1)];
            for (int i = 1; i < arrivals.Count; i++)
                gaps[i - 1] = (arrivals[i] - arrivals[i - 1]) * 1000.0 / Stopwatch.Frequency;
            return gaps;
        }

        public void AssertOnlyDocumentedEvents()
        {
            foreach (string line in StdoutSnapshot())
            {
                using var doc = JsonDocument.Parse(line);
                JsonElement root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("v").GetInt32());
                string eventName = EventName(root);
                switch (eventName)
                {
                    case "ready":
                        AssertJsonPropertyNames(root, "v", "event", "command", "listen", "server");
                        Assert.Equal("socks5", root.GetProperty("command").GetString());
                        break;
                    case "stats":
                        AssertJsonPropertyNames(root, "v", "event", "timestampMs", "activeConnections", "totalConnections", "bytesUp", "bytesDown");
                        break;
                    case "health":
                        AssertJsonPropertyNames(root, "v", "event", "peerReachable");
                        Assert.True(root.GetProperty("peerReachable").ValueKind is JsonValueKind.True or JsonValueKind.False);
                        break;
                    case "connection":
                        AssertJsonPropertyNames(root, "v", "event", "id", "protocol", "targetHost", "targetPort",
                            "connectedAtMs", "closedAtMs", "bytesUp", "bytesDown", "state", "error");
                        Assert.True(root.GetProperty("id").GetInt64() > 0);
                        break;
                    case "stopped":
                        AssertJsonPropertyNames(root, "v", "event");
                        break;
                    default:
                        Assert.Fail($"undocumented control event '{eventName}' on stdout: {line}");
                        break;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }
            try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            try { await Task.WhenAll(_stdoutPump, _stderrPump).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            _process.Dispose();
        }
    }
}

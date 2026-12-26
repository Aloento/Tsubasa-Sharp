using static TsubasaSharp.Client.Core.Tests.ClientSessionTestKit;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientSessionControllerTests
{
    [Fact]
    public void InitialSnapshot_IsDisconnectedAtRevisionZero()
    {
        var controller = new ClientSessionController();

        ClientSessionSnapshot snapshot = controller.Snapshot;

        Assert.Equal(0L, snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, snapshot.State);
        Assert.Null(snapshot.Profile);
        Assert.Null(snapshot.ProxyHost);
        Assert.Null(snapshot.ProxyPort);
        Assert.Null(snapshot.ErrorMessage);
        Assert.Equal(0L, snapshot.ActiveConnections);
        Assert.Equal(0L, snapshot.TotalConnections);
        Assert.Equal(0L, snapshot.BytesUp);
        Assert.Equal(0L, snapshot.BytesDown);
        Assert.Null(snapshot.ConnectedSince);
        Assert.Null(snapshot.LastStatsAt);
        Assert.False(snapshot.IsActive);
        Assert.NotEqual(default, snapshot.UpdatedAt);
        Assert.Empty(controller.Logs);
    }

    [Fact]
    public async Task Start_Ready_PublishesActualEndpointAndStrictProfileEnvelope()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        string cliPath = temp.CreateFakeCli();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, cliPath));
        ClientProfile profile = MakeProfile();

        var states = new List<ClientConnectionState>();
        controller.Changed += () =>
        {
            lock (states)
            {
                states.Add(controller.Snapshot.State);
            }
        };

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();

        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);
        Assert.Equal(profile, controller.Snapshot.Profile);
        Assert.Null(controller.Snapshot.ProxyHost);
        Assert.Null(controller.Snapshot.ProxyPort);
        Assert.Null(controller.Snapshot.ErrorMessage);
        Assert.True(controller.Snapshot.IsActive);
        Assert.Single(host.Requests);

        ClientEngineStartInfo request = host.Requests[0];
        Assert.Equal(Path.GetFullPath(cliPath), request.FileName);
        Assert.Contains(' ', request.FileName);
        Assert.Contains(' ', request.ProfilePath);
        Assert.Equal(profile.PasswordEnvironmentVariable, request.PasswordEnvironmentVariable);
        Assert.Equal(
            new[] { "socks5", "--profile", request.ProfilePath, "--listen", "127.0.0.1:0", "--protocol", "mixed", "--control" },
            request.Arguments.ToArray());
        Assert.True(File.Exists(request.ProfilePath));
        Assert.Equal(profile, new ProfileStore(request.ProfilePath).Load());

        process.EmitReady("127.0.0.1:54321");
        ClientSessionSnapshot connected = await start;
        ClientSessionSnapshot snapshot = controller.Snapshot;

        Assert.Equal(ClientConnectionState.Connected, connected.State);
        Assert.Equal(ClientConnectionState.Connected, snapshot.State);
        Assert.Equal("127.0.0.1", snapshot.ProxyHost);
        Assert.Equal(54321, snapshot.ProxyPort);
        Assert.NotNull(snapshot.ConnectedSince);
        Assert.Null(snapshot.ErrorMessage);
        Assert.True(snapshot.IsActive);
        Assert.Equal(snapshot, connected);
        Assert.True(connected.Revision > 0);
        Assert.Equal(profile, snapshot.Profile);

        await WaitUntilAsync(() =>
        {
            lock (states)
            {
                return states.Contains(ClientConnectionState.Connecting) &&
                       states.Contains(ClientConnectionState.Connected);
            }
        }, "Changed did not publish the connecting and connected states.");
        Assert.Contains(controller.Logs, entry => entry.Message.Contains("127.0.0.1:54321", StringComparison.Ordinal));
        Assert.DoesNotContain(controller.Logs, entry => entry.Level == ClientSessionLogLevel.Error);

        ClientSessionSnapshot stopped = await controller.StopAsync();

        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Equal(stopped.Revision, controller.Snapshot.Revision);
        Assert.Null(controller.Snapshot.ProxyHost);
        Assert.Null(controller.Snapshot.ProxyPort);
        Assert.Null(controller.Snapshot.Profile);
        Assert.Null(controller.Snapshot.ConnectedSince);
        Assert.Equal(1, process.StopCallCount);
        Assert.True(process.HasExited);
        Assert.Equal(1, process.DisposeCallCount);
        Assert.Equal(TimeSpan.FromMilliseconds(600), process.LastStopGracePeriod);
        Assert.False(File.Exists(request.ProfilePath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(request.ProfilePath)!));
    }

    [Fact]
    public async Task Start_ResolvesProxyProtocolProviderForEveryLaunch()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        string cliPath = temp.CreateFakeCli();
        ClientProxyProtocol selected = ClientProxyProtocol.HttpOnly;
        await using var controller = new ClientSessionController(
            MakeOptions(host, temp, cliPath, proxyProtocolProvider: () => selected));

        Task<ClientSessionSnapshot> firstStart = controller.StartAsync(MakeProfile());
        FakeEngineProcess firstProcess = await host.NextProcessAsync();
        firstProcess.EmitReady("127.0.0.1:43111");
        await firstStart;

        ClientEngineStartInfo firstRequest = host.Requests[0];
        int firstProtocolIndex = firstRequest.Arguments.ToList().IndexOf("--protocol");
        Assert.True(firstProtocolIndex > 0);
        Assert.Equal("http", firstRequest.Arguments[firstProtocolIndex + 1]);
        Assert.Equal("--control", firstRequest.Arguments[firstProtocolIndex + 2]);
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);
        await controller.StopAsync();

        selected = ClientProxyProtocol.Socks5Only;
        Task<ClientSessionSnapshot> secondStart = controller.StartAsync(MakeProfile());
        FakeEngineProcess secondProcess = await host.NextProcessAsync();
        secondProcess.EmitReady("127.0.0.1:43112");
        await secondStart;

        Assert.Equal(2, host.Requests.Count);
        ClientEngineStartInfo secondRequest = host.Requests[1];
        int secondProtocolIndex = secondRequest.Arguments.ToList().IndexOf("--protocol");
        Assert.True(secondProtocolIndex > 0);
        Assert.Equal("socks5", secondRequest.Arguments[secondProtocolIndex + 1]);
        Assert.Equal("--control", secondRequest.Arguments[secondProtocolIndex + 2]);
        Assert.DoesNotContain(secondRequest.Arguments, argument => argument.Contains("password", StringComparison.OrdinalIgnoreCase));
        await controller.StopAsync();
    }

    [Fact]
    public async Task Stats_UpdateCountersAndAdvanceRevision()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41001");
        await start;
        ClientSessionSnapshot before = controller.Snapshot;

        process.EmitStats(active: 3, total: 9, up: 1000, down: 2500, timestampMs: 123456);
        await WaitUntilAsync(() => controller.Snapshot.BytesUp == 1000);
        ClientSessionSnapshot after = controller.Snapshot;

        Assert.Equal(3L, after.ActiveConnections);
        Assert.Equal(9L, after.TotalConnections);
        Assert.Equal(1000L, after.BytesUp);
        Assert.Equal(2500L, after.BytesDown);
        Assert.NotNull(after.LastStatsAt);
        Assert.True(after.Revision > before.Revision);
        Assert.Equal(ClientConnectionState.Connected, after.State);

        process.EmitStats(active: 0, total: 10, up: 2000, down: 3000);
        await WaitUntilAsync(() => controller.Snapshot.BytesDown == 3000);

        Assert.Equal(0L, controller.Snapshot.ActiveConnections);
        Assert.Equal(10L, controller.Snapshot.TotalConnections);
        Assert.Equal(2000L, controller.Snapshot.BytesUp);
        Assert.True(controller.Snapshot.Revision > after.Revision);

        await controller.StopAsync();
    }

    [Fact]
    public async Task UnreachablePeerHealth_IsNotRevivedByFreshActivityStats()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41021");
        await start;

        process.EmitStats(active: 1, total: 1, up: 10, down: 20);
        await WaitUntilAsync(() => controller.Snapshot.Health == ClientSessionHealth.Healthy);

        process.EmitHealth(reachable: false);
        await WaitUntilAsync(() => controller.Snapshot.Health == ClientSessionHealth.Unhealthy);

        process.EmitStats(active: 0, total: 2, up: 30, down: 40);
        await WaitUntilAsync(() => controller.Snapshot.TotalConnections == 2);
        Assert.Equal(ClientSessionHealth.Unhealthy, controller.Snapshot.Health);
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);

        process.EmitHealth(reachable: true);
        await WaitUntilAsync(() => controller.Snapshot.Health == ClientSessionHealth.Healthy);

        await controller.StopAsync();
    }

    [Fact]
    public async Task Revision_IsMonotonicAcrossLifecycleStatsLogsAndStop()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        long r0 = controller.Snapshot.Revision;
        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        long rConnecting = controller.Snapshot.Revision;
        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);
        Assert.True(rConnecting > r0);

        process.EmitReady("127.0.0.1:41002");
        await start;
        long rConnected = controller.Snapshot.Revision;
        Assert.True(rConnected > rConnecting);

        process.EmitStats(1, 2, 3, 4);
        await WaitUntilAsync(() => controller.Snapshot.TotalConnections == 2);
        long rStats = controller.Snapshot.Revision;
        Assert.True(rStats > rConnected);

        process.EmitStderr("plain engine line");
        await WaitUntilAsync(() => controller.Logs.Any(entry => entry.Message == "plain engine line"));
        long rLog = controller.Snapshot.Revision;
        Assert.True(rLog > rStats);

        ClientSessionSnapshot stopped = await controller.StopAsync();
        Assert.True(stopped.Revision > rLog);
        Assert.Equal(stopped.Revision, controller.Snapshot.Revision);
    }

    [Fact]
    public async Task UnexpectedExitAfterConnected_PublishesErrorAndAllowsRetry()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess first = await host.NextProcessAsync();
        first.EmitReady("127.0.0.1:41003");
        ClientSessionSnapshot connected = await start;
        string profilePath = host.Requests[0].ProfilePath;
        Assert.Equal(ClientConnectionState.Connected, connected.State);

        first.Exit(7);
        await WaitUntilAsync(() => controller.Snapshot.State == ClientConnectionState.Error);
        ClientSessionSnapshot error = controller.Snapshot;

        Assert.Equal(ClientConnectionState.Error, error.State);
        Assert.Contains("exited unexpectedly", error.ErrorMessage);
        Assert.Contains("7", error.ErrorMessage);
        Assert.Null(error.ProxyHost);
        Assert.Null(error.ProxyPort);
        Assert.Null(error.ConnectedSince);
        Assert.Equal(profile, error.Profile);
        Assert.True(error.Revision > connected.Revision);
        Assert.Contains(
            controller.Logs,
            entry => entry.Level == ClientSessionLogLevel.Error &&
                     entry.Message.Contains("exited unexpectedly", StringComparison.Ordinal));
        await WaitUntilAsync(() => !File.Exists(profilePath), "The temporary profile was not deleted after the exit.");

        Task<ClientSessionSnapshot> retry = controller.StartAsync(profile);
        FakeEngineProcess second = await host.NextProcessAsync();
        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);
        second.EmitReady("127.0.0.1:41004");
        ClientSessionSnapshot retried = await retry;

        Assert.Equal(ClientConnectionState.Connected, retried.State);
        Assert.Equal(41004, retried.ProxyPort);
        Assert.Null(retried.ErrorMessage);
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal(1, first.DisposeCallCount);
        await controller.StopAsync();
    }

    [Fact]
    public async Task ExitBeforeReady_ReturnsErrorSnapshotAndCleansUp()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        string profilePath = host.Requests[0].ProfilePath;

        process.Exit(3);
        ClientSessionSnapshot snapshot = await start;

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Contains("exited before it became ready", snapshot.ErrorMessage);
        Assert.Contains("3", snapshot.ErrorMessage);
        Assert.Null(snapshot.ProxyHost);
        Assert.Null(snapshot.ProxyPort);
        Assert.Null(snapshot.ConnectedSince);
        Assert.Equal(profile, snapshot.Profile);
        Assert.Equal(profile, controller.Snapshot.Profile);
        Assert.True(process.HasExited);
        Assert.False(File.Exists(profilePath));
        Assert.Equal(0, process.StopCallCount);
        Assert.Equal(1, process.DisposeCallCount);
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
    }

    [Fact]
    public async Task ReadyTimeout_PublishesErrorAndKillsProcess()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(
            MakeOptions(host, temp, temp.CreateFakeCli(), readyTimeout: TimeSpan.FromMilliseconds(150)));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        string profilePath = host.Requests[0].ProfilePath;

        ClientSessionSnapshot snapshot = await start;

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Contains("Timed out waiting for the engine to become ready", snapshot.ErrorMessage);
        Assert.Null(snapshot.ProxyHost);
        Assert.Null(snapshot.ProxyPort);
        Assert.Null(snapshot.ConnectedSince);
        Assert.Equal(profile, snapshot.Profile);
        Assert.Equal(1, process.StopCallCount);
        Assert.True(process.HasExited);
        Assert.Equal(1, process.DisposeCallCount);
        Assert.False(File.Exists(profilePath));

        long revision = controller.Snapshot.Revision;
        process.EmitReady("127.0.0.1:55555");
        await Task.Delay(80);
        Assert.Equal(ClientConnectionState.Error, controller.Snapshot.State);
        Assert.Equal(revision, controller.Snapshot.Revision);
    }

    [Fact]
    public async Task StopWhileConnecting_DisconnectsStopsProcessAndCompletesStart()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);

        ClientSessionSnapshot stopped = await controller.StopAsync();

        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Null(stopped.Profile);
        Assert.Null(stopped.ProxyHost);
        Assert.Null(stopped.ProxyPort);
        Assert.Null(stopped.ErrorMessage);
        Assert.Equal(1, process.StopCallCount);
        Assert.True(process.HasExited);

        ClientSessionSnapshot startResult = await start;
        Assert.Equal(ClientConnectionState.Disconnected, startResult.State);
        Assert.Null(startResult.ErrorMessage);
        Assert.Equal(stopped.Revision, startResult.Revision);

        process.EmitReady("127.0.0.1:49999");
        await Task.Delay(50);
        Assert.Equal(ClientConnectionState.Disconnected, controller.Snapshot.State);
    }

    [Fact]
    public async Task StopFromError_ClearsErrorAndReturnsDisconnected()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        process.Exit(2);
        ClientSessionSnapshot error = await start;
        Assert.Equal(ClientConnectionState.Error, error.State);
        long revisionBeforeStop = controller.Snapshot.Revision;

        ClientSessionSnapshot stopped = await controller.StopAsync();

        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Null(stopped.ErrorMessage);
        Assert.Null(stopped.Profile);
        Assert.Null(stopped.ProxyHost);
        Assert.Null(stopped.ProxyPort);
        Assert.Null(stopped.ConnectedSince);
        Assert.Equal(0L, stopped.ActiveConnections);
        Assert.Equal(0L, stopped.TotalConnections);
        Assert.Equal(0L, stopped.BytesUp);
        Assert.Equal(0L, stopped.BytesDown);
        Assert.True(stopped.Revision > revisionBeforeStop);
        Assert.Equal(stopped.Revision, controller.Snapshot.Revision);

        long revisionAfterStop = controller.Snapshot.Revision;
        ClientSessionSnapshot again = await controller.StopAsync();
        Assert.Equal(revisionAfterStop, again.Revision);
        Assert.Equal(revisionAfterStop, controller.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, again.State);
    }

    [Fact]
    public async Task StopWhileLaunchPending_DisconnectsWithoutLeakingTemp()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.StartHandler = async (_, cancellationToken) =>
        {
            await gate.Task.WaitAsync(cancellationToken);
            throw new InvalidOperationException("unreachable");
        };
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        await WaitUntilAsync(() => host.Requests.Count == 1);
        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);

        ClientSessionSnapshot stopped = await controller.StopAsync();

        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Equal(ClientConnectionState.Disconnected, controller.Snapshot.State);
        ClientSessionSnapshot startResult = await start;
        Assert.Equal(ClientConnectionState.Disconnected, startResult.State);
        Assert.Null(startResult.ErrorMessage);
        await WaitUntilAsync(() => Directory.Exists(SessionsRoot(temp)) && Directory.GetDirectories(SessionsRoot(temp)).Length == 0);
    }

    [Fact]
    public async Task Start_MissingCli_PublishesStableErrorAndCleansUp()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        string missingCli = Path.Combine(temp.Root, "missing cli", "tsubasa-sharp.exe");
        await using var controller = new ClientSessionController(MakeOptions(host, temp, missingCli));

        ClientSessionSnapshot snapshot = await controller.StartAsync(MakeProfile());

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Contains("The tsubasa-sharp CLI was not found", snapshot.ErrorMessage);
        Assert.Null(snapshot.ProxyHost);
        Assert.Null(snapshot.ProxyPort);
        Assert.Empty(host.Requests);
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
        Assert.Equal(ClientConnectionState.Error, controller.Snapshot.State);
    }

    [Fact]
    public async Task Start_HostFailure_RedactsErrorAndPublishesError()
    {
        using var temp = new TempTestDirectory();
        const string fixtureText = "fixture-secret-host-failure";
        var host = new FakeEngineHost
        {
            StartHandler = (_, _) => throw new InvalidOperationException(
                "launch failed TSUBASA_TEST_PASSWORD" + "=" + fixtureText)
        };
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));

        ClientSessionSnapshot snapshot = await controller.StartAsync(MakeProfile());

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Contains("Could not start the engine", snapshot.ErrorMessage);
        Assert.DoesNotContain(fixtureText, snapshot.ErrorMessage);
        Assert.Contains("[REDACTED]", snapshot.ErrorMessage);
        Assert.DoesNotContain(controller.Logs, entry => entry.Message.Contains(fixtureText, StringComparison.Ordinal));
        Assert.Single(host.Requests);
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
    }

    [Fact]
    public async Task Start_InvalidProfile_ThrowsWithoutChangingStateOrLaunching()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile invalid = MakeProfile() with { ServerPort = 0 };

        await Assert.ThrowsAsync<ClientProfileValidationException>(() => controller.StartAsync(invalid));
        await Assert.ThrowsAsync<ArgumentNullException>(() => controller.StartAsync(null!));

        Assert.Equal(0L, controller.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, controller.Snapshot.State);
        Assert.Empty(host.Requests);
        Assert.False(Directory.Exists(SessionsRoot(temp)));
    }
}

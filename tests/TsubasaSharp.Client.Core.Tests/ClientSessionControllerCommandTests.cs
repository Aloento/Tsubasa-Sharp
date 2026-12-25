using static TsubasaSharp.Client.Core.Tests.ClientSessionTestKit;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientSessionControllerCommandTests
{
    [Fact]
    public async Task Start_SameProfile_IsIdempotentAndJoinsPendingStart()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> first = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        long connectingRevision = controller.Snapshot.Revision;

        Task<ClientSessionSnapshot> joined = controller.StartAsync(profile);
        await Task.Delay(30);
        Assert.False(joined.IsCompleted);
        Assert.Single(host.Requests);

        process.EmitReady("127.0.0.1:41005");
        ClientSessionSnapshot firstResult = await first;
        ClientSessionSnapshot joinedResult = await joined;

        Assert.Equal(ClientConnectionState.Connected, firstResult.State);
        Assert.Equal(firstResult, joinedResult);
        Assert.Single(host.Requests);

        long connectedRevision = controller.Snapshot.Revision;
        ClientSessionSnapshot repeated = await controller.StartAsync(profile);
        Assert.Equal(controller.Snapshot, repeated);
        Assert.Equal(connectedRevision, repeated.Revision);
        Assert.True(repeated.Revision > connectingRevision);
        Assert.Single(host.Requests);
        Assert.Equal(0, process.StopCallCount);

        await controller.StopAsync();
    }

    [Fact]
    public async Task Start_DifferentProfile_ThrowsConflictAndLeavesSessionUntouched()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile active = MakeProfile("profile-a");
        ClientProfile requested = MakeProfile("profile-b");

        Task<ClientSessionSnapshot> start = controller.StartAsync(active);
        FakeEngineProcess process = await host.NextProcessAsync();

        ClientSessionConflictException whileConnecting = await Assert.ThrowsAsync<ClientSessionConflictException>(
            () => controller.StartAsync(requested));
        Assert.Equal(active, whileConnecting.ActiveProfile);
        Assert.Equal(requested, whileConnecting.RequestedProfile);
        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);
        Assert.Single(host.Requests);

        process.EmitReady("127.0.0.1:41006");
        await start;

        ClientSessionConflictException whileConnected = await Assert.ThrowsAsync<ClientSessionConflictException>(
            () => controller.StartAsync(requested));
        Assert.Equal(active, whileConnected.ActiveProfile);
        Assert.Equal(requested, whileConnected.RequestedProfile);
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);
        Assert.Equal(41006, controller.Snapshot.ProxyPort);
        Assert.Equal(0, process.StopCallCount);
        Assert.Single(host.Requests);

        await controller.StopAsync();
    }

    [Fact]
    public async Task RestartAsync_StopsCurrentEngineAndStartsRequestedProfile()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile firstProfile = MakeProfile("profile-a");
        ClientProfile secondProfile = MakeProfile("profile-b");

        Task<ClientSessionSnapshot> firstStart = controller.StartAsync(firstProfile);
        FakeEngineProcess firstProcess = await host.NextProcessAsync();
        firstProcess.EmitReady("127.0.0.1:41010");
        await firstStart;

        Task<ClientSessionSnapshot> restart = controller.RestartAsync(secondProfile);
        FakeEngineProcess secondProcess = await host.NextProcessAsync();

        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);
        Assert.Equal(secondProfile, controller.Snapshot.Profile);
        Assert.Equal(1, firstProcess.StopCallCount);
        Assert.True(firstProcess.HasExited);

        secondProcess.EmitReady("127.0.0.1:41007");
        ClientSessionSnapshot result = await restart;

        Assert.Equal(ClientConnectionState.Connected, result.State);
        Assert.Equal(secondProfile, result.Profile);
        Assert.Equal(41007, result.ProxyPort);
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal(0, secondProcess.StopCallCount);

        await controller.StopAsync();
        Assert.Equal(1, secondProcess.StopCallCount);
    }

    [Fact]
    public async Task Start_CancellationWhileWaitingForReady_StopsEngineAndThrows()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        using var cancellation = new CancellationTokenSource();

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile(), cancellation.Token);
        FakeEngineProcess process = await host.NextProcessAsync();
        Assert.Equal(ClientConnectionState.Connecting, controller.Snapshot.State);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await start);

        Assert.Equal(ClientConnectionState.Disconnected, controller.Snapshot.State);
        Assert.Null(controller.Snapshot.ErrorMessage);
        Assert.Equal(1, process.StopCallCount);
        Assert.True(process.HasExited);
        Assert.Equal(1, process.DisposeCallCount);
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
    }

    [Fact]
    public async Task StopAsync_WithAlreadyCanceledToken_StillInitiatesDisconnectAndCleanup()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41009");
        await start;
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.StopAsync(cancellation.Token));

        Assert.Equal(ClientConnectionState.Disconnected, controller.Snapshot.State);
        Assert.Null(controller.Snapshot.ProxyHost);
        await WaitUntilAsync(() => process.HasExited && process.DisposeCallCount == 1);
        Assert.Equal(1, process.StopCallCount);
        await controller.StopAsync();
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));
    }

    [Fact]
    public async Task Changed_IsRaisedForLogsAndClearLogsOutsideTheInternalLock()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));

        int changedCalls = 0;
        int lockFreeReads = 0;
        controller.Changed += () =>
        {
            Interlocked.Increment(ref changedCalls);
            // If Changed were raised while holding the controller lock, this independent-thread
            // Snapshot read would block until the handler returned and the join would fail. Use a
            // dedicated thread rather than the shared thread pool, which can be saturated by other
            // tests on CI and produce a false lock-contention failure.
            bool readCompleted = false;
            var reader = new Thread(() =>
            {
                _ = controller.Snapshot;
                readCompleted = true;
            })
            {
                IsBackground = true,
                Name = "ClientSessionControllerChangedLockProbe",
            };
            reader.Start();
            if (reader.Join(TimeSpan.FromSeconds(5)) && readCompleted)
            {
                Interlocked.Increment(ref lockFreeReads);
            }
        };

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41016");
        await start;

        int callsAfterReady = Volatile.Read(ref changedCalls);
        process.EmitStderr("changed-for-log");
        await WaitUntilAsync(() => Volatile.Read(ref changedCalls) > callsAfterReady);
        Assert.Contains(controller.Logs, entry => entry.Message == "changed-for-log");

        int callsBeforeClear = Volatile.Read(ref changedCalls);
        controller.ClearLogs();
        Assert.True(Volatile.Read(ref changedCalls) > callsBeforeClear);

        int callsBeforeNoOpClear = Volatile.Read(ref changedCalls);
        controller.ClearLogs();
        Assert.Equal(callsBeforeNoOpClear, Volatile.Read(ref changedCalls));

        // Changed handlers run synchronously on the emitting thread. The last handler may still be
        // probing the lock after changedCalls was incremented, so wait for every probe to finish.
        await WaitUntilAsync(() => Volatile.Read(ref lockFreeReads) == Volatile.Read(ref changedCalls));
        Assert.True(Volatile.Read(ref changedCalls) >= 4);
        Assert.Equal(Volatile.Read(ref changedCalls), Volatile.Read(ref lockFreeReads));
        await controller.StopAsync();
    }

    [Fact]
    public async Task ClearLogs_ClearsBoundedLogAndBumpsRevisionOnlyWhenNeeded()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41011");
        await start;
        process.EmitStderr("before clear");
        await WaitUntilAsync(() => controller.Logs.Any(entry => entry.Message == "before clear"));

        long revisionBeforeClear = controller.Snapshot.Revision;
        ClientSessionSnapshot cleared = controller.ClearLogs();
        Assert.Empty(controller.Logs);
        Assert.True(cleared.Revision > revisionBeforeClear);
        Assert.Equal(cleared.Revision, controller.Snapshot.Revision);

        long revisionAfterClear = cleared.Revision;
        ClientSessionSnapshot secondClear = controller.ClearLogs();
        Assert.Equal(revisionAfterClear, secondClear.Revision);

        process.EmitStderr("after clear");
        await WaitUntilAsync(() => controller.Logs.Count == 1);
        Assert.Equal("after clear", controller.Logs[0].Message);
        await controller.StopAsync();
    }

    [Fact]
    public async Task Logs_AreBoundedChronologicalCopies()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(
            MakeOptions(host, temp, temp.CreateFakeCli(), logCapacity: 5));

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41012");
        await start;

        for (int i = 0; i < 20; i++)
        {
            process.EmitStderr("stderr-line-" + i);
        }

        await WaitUntilAsync(() =>
            controller.Logs.Count == 5 && controller.Logs[4].Message == "stderr-line-19");

        IReadOnlyList<ClientSessionLogEntry> logs = controller.Logs;
        Assert.Equal(5, logs.Count);
        Assert.Equal(
            new[] { "stderr-line-15", "stderr-line-16", "stderr-line-17", "stderr-line-18", "stderr-line-19" },
            logs.Select(entry => entry.Message).ToArray());
        Assert.All(logs, entry => Assert.Equal(ClientSessionLogLevel.Info, entry.Level));
        Assert.All(logs, entry => Assert.NotEqual(default, entry.Timestamp));

        IReadOnlyList<ClientSessionLogEntry> secondCopy = controller.Logs;
        Assert.NotSame(logs, secondCopy);
        Assert.Equal(logs, secondCopy);
        await controller.StopAsync();
    }

    [Fact]
    public async Task LogsAndErrorText_RedactSecretsFromStderrAndMalformedStdout()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41013");
        await start;

        const string fixtureText = "s3cr3t-fixture-value";
        const string basicCredential = "dGVzdC11c2VyOnRlc3QtcGFzcw==";

        process.EmitStderr("TSUBASA_TEST_PASSWORD" + "=" + fixtureText);
        process.EmitStderr("password" + "=" + fixtureText);
        process.EmitStderr("Authorization: Bearer " + fixtureText);
        process.EmitStderr("Authorization: Basic " + basicCredential);
        process.EmitStderr("--" + "password " + fixtureText);
        process.EmitStderr($$"""{"password":"{{fixtureText}}","token":"{{fixtureText}}"}""");
        process.EmitStdout("not-json token" + "=" + fixtureText);

        await WaitUntilAsync(
            () => controller.Logs.Count(entry => entry.Message.Contains("[REDACTED]", StringComparison.Ordinal)) >= 7,
            "The redacted engine lines were not recorded.");

        string allLogs = string.Join("\n", controller.Logs.Select(entry => entry.Message));
        Assert.DoesNotContain(fixtureText, allLogs);
        Assert.DoesNotContain(basicCredential, allLogs);
        Assert.Contains(
            controller.Logs,
            entry => entry.Level == ClientSessionLogLevel.Warning &&
                     entry.Message.Contains("Ignored malformed engine output line", StringComparison.Ordinal));
        Assert.Contains(
            controller.Logs,
            entry => entry.Message.Contains("TSUBASA_TEST_PASSWORD", StringComparison.Ordinal) &&
                     entry.Message.Contains("[REDACTED]", StringComparison.Ordinal));
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);
        Assert.Null(controller.Snapshot.ErrorMessage);
        await controller.StopAsync();
    }

    [Fact]
    public async Task MalformedStdout_IsWarningAndUnknownEventsAreIgnoredWhileStatsStillApply()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41014");
        await start;
        long revisionAfterReady = controller.Snapshot.Revision;

        process.EmitStdout("this is not json");
        process.EmitStdout("""{"v":1,"event":"stats","activeConnections":"oops"}""");
        process.EmitStdout("""{"v":99,"event":"stats","activeConnections":1}""");

        await WaitUntilAsync(
            () => controller.Logs.Count(entry => entry.Level == ClientSessionLogLevel.Warning) >= 3);

        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);
        long revisionAfterWarnings = controller.Snapshot.Revision;
        Assert.True(revisionAfterWarnings > revisionAfterReady);

        process.EmitStdout("""{"v":1,"event":"mystery","value":42}""");
        await Task.Delay(80);
        Assert.Equal(revisionAfterWarnings, controller.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);

        process.EmitStats(active: 2, total: 4, up: 8, down: 16, timestampMs: 1);
        await WaitUntilAsync(() => controller.Snapshot.BytesDown == 16);

        Assert.Equal(2L, controller.Snapshot.ActiveConnections);
        Assert.Equal(4L, controller.Snapshot.TotalConnections);
        Assert.Equal(8L, controller.Snapshot.BytesUp);
        Assert.Equal(16L, controller.Snapshot.BytesDown);
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);
        await controller.StopAsync();
    }

    [Fact]
    public async Task Changed_HandlerExceptionsAreIsolatedAndHandlersMayReadState()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));

        int throwingCalls = 0;
        int readingCalls = 0;
        controller.Changed += () =>
        {
            Interlocked.Increment(ref throwingCalls);
            throw new InvalidOperationException("subscriber failure");
        };
        controller.Changed += () =>
        {
            Interlocked.Increment(ref readingCalls);
            _ = controller.Snapshot;
            _ = controller.Logs;
        };

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41015");
        ClientSessionSnapshot connected = await start;

        Assert.Equal(ClientConnectionState.Connected, connected.State);
        Assert.True(Volatile.Read(ref throwingCalls) >= 2);
        Assert.True(Volatile.Read(ref readingCalls) >= 2);

        int visitsBeforeStats = Volatile.Read(ref readingCalls);
        process.EmitStats(1, 1, 1, 1);
        await WaitUntilAsync(() => controller.Snapshot.BytesDown == 1);
        await WaitUntilAsync(() => Volatile.Read(ref readingCalls) > visitsBeforeStats);
        Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);
        Assert.True(Volatile.Read(ref throwingCalls) >= 3);

        await controller.StopAsync();
    }

    [Fact]
    public async Task DisposeAsync_StopsEngineIsIdempotentAndRejectsFurtherStarts()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41008");
        await start;

        await controller.DisposeAsync();

        Assert.Equal(ClientConnectionState.Disconnected, controller.Snapshot.State);
        Assert.Null(controller.Snapshot.ProxyHost);
        Assert.Equal(1, process.StopCallCount);
        Assert.True(process.HasExited);
        Assert.Equal(1, process.DisposeCallCount);
        Assert.Empty(Directory.GetDirectories(SessionsRoot(temp)));

        await controller.DisposeAsync();
        Assert.Equal(1, process.StopCallCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => controller.StartAsync(profile));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => controller.RestartAsync(profile));

        ClientSessionSnapshot afterDispose = await controller.StopAsync();
        Assert.Equal(ClientConnectionState.Disconnected, afterDispose.State);
    }

    [Fact]
    public async Task DisposeAsync_WhileConnectingStopsEngineAndCompletesStartDisconnected()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        await using var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        ClientProfile profile = MakeProfile();

        Task<ClientSessionSnapshot> start = controller.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();

        await controller.DisposeAsync();

        Assert.Equal(ClientConnectionState.Disconnected, controller.Snapshot.State);
        Assert.Equal(1, process.StopCallCount);
        Assert.True(process.HasExited);
        ClientSessionSnapshot startResult = await start;
        Assert.Equal(ClientConnectionState.Disconnected, startResult.State);
        Assert.Null(startResult.ErrorMessage);
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class NodeLatencyProbeTests
{
    private const string SensitiveMarker = "sensitive-marker-do-not-echo";

    public static TheoryData<TimeSpan> InvalidTimeouts => new()
    {
        TimeSpan.Zero,
        TimeSpan.FromSeconds(-1),
        Timeout.InfiniteTimeSpan,
        NodeLatencyProbe.MaxTimeout + TimeSpan.FromMilliseconds(1),
    };

    private static ClientProfile ProfileFor(int port, string host = "127.0.0.1") =>
        ClientProfile.Basic with { ServerHost = host, ServerPort = port };

    private static int GetUnusedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ProbeAsync_LoopbackListener_Succeeds_WithElapsedTime()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var probe = new NodeLatencyProbe();
            ClientProfile profile = ProfileFor(port);

            NodeLatencyResult result = await probe.ProbeAsync(profile, TimeSpan.FromSeconds(5));

            Assert.Equal(NodeLatencyState.Success, result.State);
            Assert.True(result.IsSuccess);
            Assert.Null(result.Error);
            Assert.NotNull(result.Elapsed);
            Assert.True(result.Elapsed.Value >= TimeSpan.Zero);
            Assert.True(result.Elapsed.Value < TimeSpan.FromSeconds(5));

            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(accepted.Connected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ProbeAsync_HostAndPortOverload_ConnectsToLoopback()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var probe = new NodeLatencyProbe();

            NodeLatencyResult result = await probe.ProbeAsync("127.0.0.1", port, TimeSpan.FromSeconds(5));

            Assert.Equal(NodeLatencyState.Success, result.State);
            Assert.NotNull(result.Elapsed);
            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(accepted.Connected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ProbeAsync_IPv6Loopback_SucceedsWhenThePlatformSupportsIt()
    {
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            listener.Start();
        }
        catch (SocketException)
        {
            return;
        }

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var probe = new NodeLatencyProbe();

            NodeLatencyResult result = await probe.ProbeAsync("::1", port, TimeSpan.FromSeconds(5));

            Assert.Equal(NodeLatencyState.Success, result.State);
            Assert.NotNull(result.Elapsed);
            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(accepted.Connected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ProbeAsync_ClosedLoopbackPort_FailsWithoutElapsedTime()
    {
        int port = GetUnusedLoopbackPort();
        var probe = new NodeLatencyProbe();

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(port), TimeSpan.FromSeconds(5));

        Assert.Equal(NodeLatencyState.Failed, result.State);
        Assert.False(result.IsSuccess);
        Assert.Null(result.Elapsed);
        Assert.NotNull(result.Error);
        Assert.InRange(result.Error.Length, 1, NodeLatencyProbe.MaxErrorLength);
        Assert.DoesNotContain("127.0.0.1", result.Error);
    }

    [Fact]
    public async Task ProbeAsync_Timeout_IsEnforcedEvenWhenConnectorIgnoresCancellation()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? seenHost = null;
        int seenPort = 0;
        var probe = new NodeLatencyProbe((host, port, _) =>
        {
            seenHost = host;
            seenPort = port;
            return never.Task;
        });
        var stopwatch = Stopwatch.StartNew();

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(43210, "node.example.test"), TimeSpan.FromMilliseconds(50));

        Assert.Equal(NodeLatencyState.Timeout, result.State);
        Assert.Null(result.Elapsed);
        Assert.NotNull(result.Error);
        Assert.InRange(result.Error.Length, 1, NodeLatencyProbe.MaxErrorLength);
        Assert.Equal("node.example.test", seenHost);
        Assert.Equal(43210, seenPort);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ProbeAsync_Timeout_IsReportedWhenConnectorHonorsItsToken()
    {
        var probe = new NodeLatencyProbe(static async (_, _, ct) => await Task.Delay(Timeout.InfiniteTimeSpan, ct));

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(443), TimeSpan.FromMilliseconds(30));

        Assert.Equal(NodeLatencyState.Timeout, result.State);
        Assert.Null(result.Elapsed);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task ProbeAsync_PreCancelledToken_ReturnsCancelledWithoutCallingConnector()
    {
        int calls = 0;
        var probe = new NodeLatencyProbe((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(443), TimeSpan.FromSeconds(5), cts.Token);

        Assert.Equal(NodeLatencyState.Cancelled, result.State);
        Assert.Null(result.Elapsed);
        Assert.NotNull(result.Error);
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task ProbeAsync_CallerCancellation_ReturnsCancelledEvenWhenConnectorIgnoresCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new NodeLatencyProbe((_, _, _) =>
        {
            started.TrySetResult();
            return never.Task;
        });
        using var cts = new CancellationTokenSource();

        Task<NodeLatencyResult> probeTask = probe.ProbeAsync(ProfileFor(443), TimeSpan.FromSeconds(30), cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cts.Cancel();
        NodeLatencyResult result = await probeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(NodeLatencyState.Cancelled, result.State);
        Assert.Null(result.Elapsed);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task ProbeAsync_Success_MeasuresConnectorDuration()
    {
        var probe = new NodeLatencyProbe(async (_, _, ct) => await Task.Delay(30, ct));

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(443), TimeSpan.FromSeconds(5));

        Assert.Equal(NodeLatencyState.Success, result.State);
        Assert.Null(result.Error);
        Assert.NotNull(result.Elapsed);
        Assert.True(result.Elapsed.Value >= TimeSpan.FromMilliseconds(20));
        Assert.True(result.Elapsed.Value < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ProbeAsync_FailedConnector_ErrorIsBoundedAndDoesNotEchoExceptionText()
    {
        var probe = new NodeLatencyProbe((_, _, _) =>
            Task.FromException(new InvalidOperationException(SensitiveMarker + " " + new string('x', 500))));

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(443), TimeSpan.FromSeconds(5));

        Assert.Equal(NodeLatencyState.Failed, result.State);
        Assert.Null(result.Elapsed);
        Assert.Equal("Connection failed: InvalidOperationException.", result.Error);

        var ioProbe = new NodeLatencyProbe((_, _, _) => Task.FromException(new IOException(SensitiveMarker)));
        NodeLatencyResult ioResult = await ioProbe.ProbeAsync(ProfileFor(443), TimeSpan.FromSeconds(5));
        Assert.Equal(NodeLatencyState.Failed, ioResult.State);
        Assert.Equal("Connection failed: the socket reported an I/O error.", ioResult.Error);
        Assert.DoesNotContain(SensitiveMarker, ioResult.Error!);
    }

    [Fact]
    public async Task ProbeAsync_ConnectorThrowingSynchronously_IsReportedAsFailure()
    {
        var probe = new NodeLatencyProbe((_, _, _) => throw new SocketException((int)SocketError.ConnectionRefused));

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(443), TimeSpan.FromSeconds(5));

        Assert.Equal(NodeLatencyState.Failed, result.State);
        Assert.Null(result.Elapsed);
        Assert.Equal("Connection failed: ConnectionRefused.", result.Error);
    }

    [Fact]
    public async Task ProbeAsync_ConnectorReturningNull_IsReportedAsFailure()
    {
        var probe = new NodeLatencyProbe((_, _, _) => null!);

        NodeLatencyResult result = await probe.ProbeAsync(ProfileFor(443), TimeSpan.FromSeconds(5));

        Assert.Equal(NodeLatencyState.Failed, result.State);
        Assert.Null(result.Elapsed);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [MemberData(nameof(InvalidTimeouts))]
    public async Task ProbeAsync_InvalidTimeout_ThrowsArgumentOutOfRange(TimeSpan timeout)
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => probe.ProbeAsync(ProfileFor(443), timeout));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => probe.ProbeAsync("127.0.0.1", 443, timeout));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => probe.ProbeManyAsync(new[] { ProfileFor(443) }, timeout));
    }

    [Fact]
    public async Task ProbeAsync_InvalidProfile_ThrowsValidationException_WithoutCallingConnector()
    {
        int calls = 0;
        var probe = new NodeLatencyProbe((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        ClientProfile invalid = ClientProfile.Basic with { ServerPort = 0 };

        ClientProfileValidationException error = await Assert.ThrowsAsync<ClientProfileValidationException>(
            () => probe.ProbeAsync(invalid, TimeSpan.FromSeconds(1)));

        Assert.Equal(nameof(ClientProfile.ServerPort), error.Field);
        Assert.Equal(0, Volatile.Read(ref calls));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => probe.ProbeAsync((ClientProfile)null!, TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData("", 443)]
    [InlineData(" ", 443)]
    [InlineData("bad host", 443)]
    [InlineData("bad\thost", 443)]
    [InlineData("127.0.0.1", 0)]
    [InlineData("127.0.0.1", 65536)]
    public async Task ProbeAsync_HostAndPortOverload_RejectsInvalidEndpoint(string host, int port)
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.CompletedTask);

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => probe.ProbeAsync(host, port, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ProbeAsync_HostAndPortOverload_NullHost_ThrowsArgumentNullException()
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => probe.ProbeAsync((string)null!, 443, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ProbeManyAsync_BoundsConcurrency_AndReturnsAllSuccesses()
    {
        const int total = 9;
        const int limit = 3;
        ClientProfile[] profiles = Enumerable.Range(0, total).Select(i => ProfileFor(4000 + i)).ToArray();
        var reachedLimit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        int maxActive = 0;
        int started = 0;

        var probe = new NodeLatencyProbe((_, _, ct) =>
        {
            int current = Interlocked.Increment(ref active);
            UpdateMax(ref maxActive, current);
            if (Interlocked.Increment(ref started) == limit)
            {
                reachedLimit.TrySetResult();
            }

            return WaitForReleaseAsync(ct);

            async Task WaitForReleaseAsync(CancellationToken token)
            {
                try
                {
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }
        });

        Task<IReadOnlyList<NodeLatencyResult>> manyTask = probe.ProbeManyAsync(
            profiles,
            TimeSpan.FromSeconds(10),
            maxConcurrency: limit);
        await reachedLimit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);

        Assert.Equal(limit, Volatile.Read(ref started));
        Assert.Equal(limit, Volatile.Read(ref maxActive));
        Assert.Equal(limit, Volatile.Read(ref active));

        release.TrySetResult();
        IReadOnlyList<NodeLatencyResult> results = await manyTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(total, results.Count);
        Assert.All(results, static result => Assert.Equal(NodeLatencyState.Success, result.State));
        Assert.All(results, static result => Assert.NotNull(result.Elapsed));
        Assert.Equal(limit, Volatile.Read(ref maxActive));
        Assert.Equal(0, Volatile.Read(ref active));

        static void UpdateMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value &&
                   Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }

    [Fact]
    public async Task ProbeManyAsync_IsolatesIndividualFailuresTimeoutsAndInvalidProfiles()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new NodeLatencyProbe((host, _, _) => host switch
        {
            "ok-a.test" or "ok-b.test" => Task.CompletedTask,
            "refused.test" => Task.FromException(new SocketException((int)SocketError.ConnectionRefused)),
            "timeout.test" => never.Task,
            _ => Task.FromException(new IOException(SensitiveMarker)),
        });

        ClientProfile[] profiles =
        [
            ProfileFor(4101, "ok-a.test"),
            ProfileFor(4102, "refused.test"),
            ProfileFor(0, "invalid.test"),
            ProfileFor(4103, "timeout.test"),
            null!,
            ProfileFor(4104, "ok-b.test"),
        ];

        IReadOnlyList<NodeLatencyResult> results = await probe.ProbeManyAsync(
            profiles,
            TimeSpan.FromMilliseconds(60),
            maxConcurrency: 4);

        Assert.Equal(profiles.Length, results.Count);
        Assert.Equal(NodeLatencyState.Success, results[0].State);
        Assert.NotNull(results[0].Elapsed);

        Assert.Equal(NodeLatencyState.Failed, results[1].State);
        Assert.Null(results[1].Elapsed);
        Assert.Equal("Connection failed: ConnectionRefused.", results[1].Error);

        Assert.Equal(NodeLatencyState.Failed, results[2].State);
        Assert.Null(results[2].Elapsed);
        Assert.NotNull(results[2].Error);
        Assert.Contains("ServerPort", results[2].Error!);

        Assert.Equal(NodeLatencyState.Timeout, results[3].State);
        Assert.Null(results[3].Elapsed);
        Assert.NotNull(results[3].Error);

        Assert.Equal(NodeLatencyState.Failed, results[4].State);
        Assert.Null(results[4].Elapsed);
        Assert.NotNull(results[4].Error);

        Assert.Equal(NodeLatencyState.Success, results[5].State);
        Assert.NotNull(results[5].Elapsed);
        Assert.All(
            results,
            static result => Assert.True(result.Error is null || result.Error.Length <= NodeLatencyProbe.MaxErrorLength));
    }

    [Fact]
    public async Task ProbeManyAsync_CallerCancellation_PropagatesOperationCanceledException()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var probe = new NodeLatencyProbe((_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) >= 2)
            {
                started.TrySetResult();
            }

            return never.Task;
        });
        ClientProfile[] profiles = Enumerable.Range(0, 5).Select(i => ProfileFor(4200 + i)).ToArray();
        using var cts = new CancellationTokenSource();

        Task<IReadOnlyList<NodeLatencyResult>> manyTask = probe.ProbeManyAsync(
            profiles,
            TimeSpan.FromSeconds(30),
            maxConcurrency: 2,
            cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manyTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task ProbeManyAsync_PreCancelledToken_ThrowsWithoutCallingConnector()
    {
        int calls = 0;
        var probe = new NodeLatencyProbe((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => probe.ProbeManyAsync(new[] { ProfileFor(443) }, TimeSpan.FromSeconds(1), ct: cts.Token));
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task ProbeManyAsync_InvalidMaxConcurrency_ThrowsArgumentOutOfRange(int maxConcurrency)
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => probe.ProbeManyAsync(new[] { ProfileFor(443) }, TimeSpan.FromSeconds(1), maxConcurrency));
    }

    [Fact]
    public async Task ProbeManyAsync_NullProfiles_ThrowsArgumentNullException()
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => probe.ProbeManyAsync(null!, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ProbeManyAsync_EmptyInput_ReturnsEmptyList()
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.CompletedTask);

        IReadOnlyList<NodeLatencyResult> results =
            await probe.ProbeManyAsync(Array.Empty<ClientProfile>(), TimeSpan.FromSeconds(1));

        Assert.Empty(results);
    }
}

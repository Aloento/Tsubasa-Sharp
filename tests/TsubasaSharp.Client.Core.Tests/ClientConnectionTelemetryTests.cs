using System.Globalization;
using System.Text.Json;
using static TsubasaSharp.Client.Core.Tests.ClientSessionTestKit;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientConnectionTelemetryTests
{
    [Fact]
    public async Task ConnectionEventsUpdateRowsNewestFirstAndLeaveAggregateStatsAlone()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var (controller, process) = await StartConnectedAsync(temp, host);
        await using var owned = controller;

        process.EmitStats(active: 4, total: 11, up: 9000, down: 8000, timestampMs: 123456);
        await WaitUntilAsync(() => controller.Snapshot.BytesUp == 9000);
        ClientSessionSnapshot afterStats = controller.Snapshot;
        Assert.Empty(controller.Snapshot.ConnectionRows);

        process.EmitStdout(Connection(id: 1, state: "open", connectedAtMs: 1000, bytesUp: 10, bytesDown: 20));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 1);
        ClientSessionSnapshot openSnapshot = controller.Snapshot;
        IReadOnlyList<ClientConnectionRow> rowsBefore = openSnapshot.ConnectionRows;
        ClientConnectionRow open = rowsBefore[0];
        Assert.Equal(1, open.Id);
        Assert.Equal(ClientConnectionProtocol.Socks5, open.Protocol);
        Assert.Equal("127.0.0.1", open.TargetHost);
        Assert.Equal(443, open.TargetPort);
        Assert.Equal("127.0.0.1:443", open.Target);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1000), open.ConnectedAt);
        Assert.Null(open.ClosedAt);
        Assert.Equal(10, open.BytesUp);
        Assert.Equal(20, open.BytesDown);
        Assert.Equal(ClientConnectionRowState.Open, open.State);
        Assert.True(open.IsOpen);
        Assert.Null(open.Error);

        process.EmitStdout(Connection(id: 1, state: "closed", connectedAtMs: 1000, closedAtMs: 2500, bytesUp: 30, bytesDown: 40));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows is [ { State: ClientConnectionRowState.Closed } ]);
        ClientSessionSnapshot closedSnapshot = controller.Snapshot;
        Assert.Single(closedSnapshot.ConnectionRows);
        ClientConnectionRow closed = closedSnapshot.ConnectionRows[0];
        Assert.Equal(1, closed.Id);
        Assert.False(closed.IsOpen);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(2500), closed.ClosedAt);
        Assert.Equal(30, closed.BytesUp);
        Assert.Equal(40, closed.BytesDown);
        Assert.Null(closed.Error);
        Assert.True(closedSnapshot.Revision > openSnapshot.Revision);
        // Previously published snapshots and their row collections are immutable.
        Assert.Same(rowsBefore, openSnapshot.ConnectionRows);
        Assert.True(rowsBefore[0].IsOpen);
        Assert.Equal(20, rowsBefore[0].BytesDown);

        process.EmitStdout(Connection(id: 2, protocol: "http-connect", targetHost: "::1", targetPort: 8443));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 2);
        ClientConnectionRow connect = controller.Snapshot.ConnectionRows[0];
        Assert.Equal(2, connect.Id);
        Assert.Equal(ClientConnectionProtocol.HttpConnect, connect.Protocol);
        Assert.Equal("::1", connect.TargetHost);
        Assert.Equal(8443, connect.TargetPort);
        Assert.Equal("[::1]:8443", connect.Target);

        process.EmitStdout(Connection(
            id: 3, protocol: "http-plain", targetHost: null, targetPort: null, connectedAtMs: 2000,
            closedAtMs: 3000, state: "rejected", error: "upstream refused"));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 3);
        ClientConnectionRow plain = controller.Snapshot.ConnectionRows[0];
        Assert.Equal(3, plain.Id);
        Assert.Equal(ClientConnectionProtocol.HttpPlain, plain.Protocol);
        Assert.Null(plain.TargetHost);
        Assert.Null(plain.TargetPort);
        Assert.Null(plain.Target);
        Assert.Equal(ClientConnectionRowState.Rejected, plain.State);
        Assert.Equal("upstream refused", plain.Error);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(3000), plain.ClosedAt);

        process.EmitStdout(Connection(id: 4, protocol: "unknown", targetHost: null, targetPort: null));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 4);
        Assert.Equal(new long[] { 4, 3, 2, 1 }, controller.Snapshot.ConnectionRows.Select(row => row.Id).ToArray());
        Assert.Equal(ClientConnectionProtocol.Unknown, controller.Snapshot.ConnectionRows[0].Protocol);
        Assert.Null(controller.Snapshot.ConnectionRows[0].Target);

        ClientSessionSnapshot final = controller.Snapshot;
        Assert.Equal(afterStats.ActiveConnections, final.ActiveConnections);
        Assert.Equal(afterStats.TotalConnections, final.TotalConnections);
        Assert.Equal(afterStats.BytesUp, final.BytesUp);
        Assert.Equal(afterStats.BytesDown, final.BytesDown);
        Assert.Equal(afterStats.LastStatsAt, final.LastStatsAt);
        Assert.Equal(4, final.ActiveConnections);
        Assert.Equal(11, final.TotalConnections);
        Assert.Equal(9000, final.BytesUp);
        Assert.Equal(8000, final.BytesDown);
        Assert.True(final.Revision > afterStats.Revision);

        var mutable = new List<ClientConnectionRow> { final.ConnectionRows[0] };
        ClientSessionSnapshot handcrafted = final with { ConnectionRows = mutable };
        mutable.Clear();
        Assert.Single(handcrafted.ConnectionRows);
        var backing = Assert.IsAssignableFrom<IList<ClientConnectionRow>>(handcrafted.ConnectionRows);
        Assert.True(backing.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => backing.Add(handcrafted.ConnectionRows[0]));
        Assert.Empty((final with { ConnectionRows = null! }).ConnectionRows);
    }

    [Fact]
    public async Task MalformedConnectionEventsAreIgnoredWithoutChangingRowsOrLeakingRawText()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var (controller, process) = await StartConnectedAsync(temp, host);
        await using var owned = controller;

        process.EmitStdout(Connection(id: 1));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 1);
        IReadOnlyList<ClientConnectionRow> rowsBefore = controller.Snapshot.ConnectionRows;

        string[] malformed =
        [
            "not json",
            "{\"v\":1,\"event\":\"connection\",\"id\":2}",
            Connection(id: 0),
            Connection(id: 2, protocol: "ftp"),
            Connection(id: 2, state: "bogus"),
            Connection(id: 2, targetPort: null),
            Connection(id: 2, targetHost: null),
            Connection(id: 2, targetPort: 0),
            Connection(id: 2, targetPort: 65536),
            Connection(id: 2, closedAtMs: 500),
            Connection(id: 2, state: "closed", closedAtMs: null),
            Connection(id: 2, state: "closed", connectedAtMs: 1000, closedAtMs: 900),
            Connection(id: 2, bytesUp: -1),
            Connection(id: 2, bytesDown: -1),
            Connection(id: 2, error: "secret unit-test-provider-password"),
            Connection(id: 2, targetHost: "bad host"),
            Connection(id: 2, state: "closed", closedAtMs: 2000, error: "Bearer abcdefghijklmnop").Replace("\"id\":2", "\"id\":\"2\""),
        ];
        foreach (string line in malformed)
        {
            process.EmitStdout(line);
        }

        await WaitUntilAsync(() =>
            controller.Logs.Count(entry => entry.Level == ClientSessionLogLevel.Warning) == malformed.Length &&
            controller.Logs.Count(entry =>
                entry.Level == ClientSessionLogLevel.Warning &&
                entry.Message == "Ignored malformed connection event.") == malformed.Length - 1);
        ClientSessionSnapshot snapshot = controller.Snapshot;
        Assert.Same(rowsBefore, snapshot.ConnectionRows);
        Assert.Single(snapshot.ConnectionRows);
        Assert.Equal(1, snapshot.ConnectionRows[0].Id);
        Assert.True(snapshot.ConnectionRows[0].IsOpen);
        Assert.All(
            controller.Logs.Where(entry =>
                entry.Level == ClientSessionLogLevel.Warning &&
                entry.Message == "Ignored malformed connection event."),
            entry => Assert.Equal("Ignored malformed connection event.", entry.Message));
        Assert.DoesNotContain(controller.Logs, entry =>
            entry.Message.Contains(DefaultProviderPassword, StringComparison.Ordinal) ||
            entry.Message.Contains("abcdefghijklmnop", StringComparison.Ordinal));

        process.EmitStdout(Connection(id: 1, state: "closed", closedAtMs: 2500, error: "closed safely"));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows is [ { State: ClientConnectionRowState.Closed } ]);
        Assert.True(rowsBefore[0].IsOpen, "The malformed batch must not have mutated the earlier collection.");
    }

    [Fact]
    public async Task ConnectionErrorsAreRedactedAndBounded()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var (controller, process) = await StartConnectedAsync(temp, host);
        await using var owned = controller;

        process.EmitStdout(Connection(
            id: 1, state: "rejected", closedAtMs: 2000,
            error: "dial failed " + DefaultProviderPassword + " Bearer abcdefghijklmnop\r\nnext"));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 1);
        string? error = controller.Snapshot.ConnectionRows[0].Error;
        Assert.NotNull(error);
        Assert.DoesNotContain(DefaultProviderPassword, error, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefghijklmnop", error, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", error, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", error, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", error, StringComparison.Ordinal);

        process.EmitStdout(Connection(
            id: 2, state: "failed", closedAtMs: 2000,
            error: "unit-test-provider-password " + new string('x', 400)));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 2);
        string? longError = controller.Snapshot.ConnectionRows[0].Error;
        Assert.NotNull(longError);
        Assert.True(longError.Length <= 256, $"error length was {longError.Length}");
        Assert.Equal(256, longError.Length);
        Assert.DoesNotContain(DefaultProviderPassword, longError, StringComparison.Ordinal);
        Assert.StartsWith("[REDACTED] ", longError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectionCapacityEvictsOldestWithoutMovingUpdatedRowsOrChangingTotals()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var (controller, process) = await StartConnectedAsync(temp, host, connectionCapacity: 3);
        await using var owned = controller;

        process.EmitStats(active: 7, total: 50, up: 999, down: 888, timestampMs: 555);
        await WaitUntilAsync(() => controller.Snapshot.TotalConnections == 50);

        foreach (long id in new long[] { 1, 2, 3 })
        {
            process.EmitStdout(Connection(id: id));
        }

        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 3);
        Assert.Equal(new long[] { 3, 2, 1 }, Ids(controller));

        process.EmitStdout(Connection(id: 2, state: "closed", closedAtMs: 2000, bytesUp: 5, bytesDown: 6));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Any(row =>
            row.Id == 2 && row.State == ClientConnectionRowState.Closed));
        Assert.Equal(new long[] { 3, 2, 1 }, Ids(controller));
        ClientConnectionRow updated = controller.Snapshot.ConnectionRows[1];
        Assert.Equal(5, updated.BytesUp);
        Assert.Equal(6, updated.BytesDown);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(2000), updated.ClosedAt);

        process.EmitStdout(Connection(id: 4));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows[0].Id == 4);
        Assert.Equal(new long[] { 4, 3, 2 }, Ids(controller));

        process.EmitStdout(Connection(id: 5));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows[0].Id == 5);
        ClientSessionSnapshot snapshot = controller.Snapshot;
        Assert.Equal(new long[] { 5, 4, 3 }, Ids(controller));
        Assert.Equal(3, snapshot.ConnectionRows.Count);
        Assert.DoesNotContain(snapshot.ConnectionRows, row => row.Id is 1 or 2);
        Assert.Equal(7, snapshot.ActiveConnections);
        Assert.Equal(50, snapshot.TotalConnections);
        Assert.Equal(999, snapshot.BytesUp);
        Assert.Equal(888, snapshot.BytesDown);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ClientSessionController(new ClientSessionOptions { ConnectionCapacity = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClientSessionController(new ClientSessionOptions { ConnectionCapacity = -2 }));
    }

    [Fact]
    public async Task StopUnexpectedExitAndDisposeClearConnectionRows()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var (controller, process) = await StartConnectedAsync(temp, host);
        await using var owned = controller;

        process.EmitStdout(Connection(id: 1));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 1);
        ClientSessionSnapshot stopped = await controller.StopAsync();
        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Empty(stopped.ConnectionRows);
        Assert.Empty(controller.Snapshot.ConnectionRows);

        Task<ClientSessionSnapshot> retry = controller.StartAsync(MakeProfile());
        FakeEngineProcess second = await host.NextProcessAsync();
        second.EmitReady("127.0.0.1:41002");
        await retry;
        second.EmitStdout(Connection(id: 1));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 1);
        second.Exit(7);
        await WaitUntilAsync(() => controller.Snapshot.State == ClientConnectionState.Error);
        Assert.Equal(ClientLifecycleState.Error, controller.Snapshot.Lifecycle);
        Assert.Empty(controller.Snapshot.ConnectionRows);

        using var temp2 = new TempTestDirectory();
        var host2 = new FakeEngineHost();
        var (disposeController, disposeProcess) = await StartConnectedAsync(temp2, host2);
        await using var ownedDispose = disposeController;
        disposeProcess.EmitStdout(Connection(id: 9));
        await WaitUntilAsync(() => disposeController.Snapshot.ConnectionRows.Count == 1);
        await disposeController.DisposeAsync();
        Assert.Equal(ClientConnectionState.Disconnected, disposeController.Snapshot.State);
        Assert.Empty(disposeController.Snapshot.ConnectionRows);
        Assert.True(disposeProcess.HasExited);
    }

    [Fact]
    public async Task ConnectionEventsBeforeReadyAndAfterStopAreIgnored()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var controller = new ClientSessionController(MakeOptions(host, temp, temp.CreateFakeCli()));
        await using var owned = controller;

        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitStdout(Connection(id: 1));
        process.EmitReady("127.0.0.1:41001");
        await start;
        Assert.Empty(controller.Snapshot.ConnectionRows);

        process.EmitStdout(Connection(id: 2));
        await WaitUntilAsync(() => controller.Snapshot.ConnectionRows.Count == 1);
        await controller.StopAsync();
        process.EmitStdout(Connection(id: 3));
        await Task.Delay(100);
        Assert.Empty(controller.Snapshot.ConnectionRows);
    }

    private static async Task<(ClientSessionController Controller, FakeEngineProcess Process)> StartConnectedAsync(
        TempTestDirectory temp,
        FakeEngineHost host,
        int connectionCapacity = ClientSessionOptions.DefaultConnectionCapacity)
    {
        var controller = new ClientSessionController(
            MakeOptions(host, temp, temp.CreateFakeCli(), connectionCapacity: connectionCapacity));
        Task<ClientSessionSnapshot> start = controller.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:41001");
        ClientSessionSnapshot snapshot = await start;
        Assert.Equal(ClientConnectionState.Connected, snapshot.State);
        return (controller, process);
    }

    private static long[] Ids(ClientSessionController controller)
        => controller.Snapshot.ConnectionRows.Select(row => row.Id).ToArray();

    private static string Connection(
        long id = 1,
        string protocol = "socks5",
        string? targetHost = "127.0.0.1",
        int? targetPort = 443,
        long connectedAtMs = 1000,
        long? closedAtMs = null,
        long bytesUp = 0,
        long bytesDown = 0,
        string state = "open",
        string? error = null)
    {
        string hostJson = targetHost is null ? "null" : JsonSerializer.Serialize(targetHost);
        string portJson = targetPort?.ToString(CultureInfo.InvariantCulture) ?? "null";
        string closedJson = closedAtMs?.ToString(CultureInfo.InvariantCulture) ?? "null";
        string errorJson = error is null ? "null" : JsonSerializer.Serialize(error);
        return $$"""{"v":1,"event":"connection","id":{{id}},"protocol":"{{protocol}}","targetHost":{{hostJson}},"targetPort":{{portJson}},"connectedAtMs":{{connectedAtMs}},"closedAtMs":{{closedJson}},"bytesUp":{{bytesUp}},"bytesDown":{{bytesDown}},"state":"{{state}}","error":{{errorJson}}}""";
    }
}

using VpnHood.Net.Packets;

namespace TsubasaSharp.TcpStack.Tests;

public sealed class LifecycleTests
{
    private static ITcpConnectionHandler UnusedHandler()
        => new DelegateHandler(static (_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));

    [Fact]
    public async Task AcceptLoop_WhenIdle_WaitsWithoutSpinningThenStopsAndDisposesResourcesOnce()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());

        Assert.Equal(1, harness.Stack.ListenAnyCalls);
        Assert.Equal(1, harness.Listener.AcceptAllCalls);
        Assert.Equal(0, harness.Listener.AcceptCalls);
        Assert.Equal(0, harness.Listener.StopCalls);
        Assert.Equal(0, harness.Listener.DisposeCalls);
        Assert.False(harness.Listener.Exited.IsCompleted);
        Assert.Equal(0, harness.Stack.ProcessIncomingCalls);
        TcpTerminatorStatistics idle = harness.Terminator.GetStatistics();
        Assert.Equal(0, idle.AcceptedConnections);
        Assert.Equal(0, idle.ActiveConnections);
        Assert.Equal(0, idle.CompletedConnections);
        Assert.Equal(0, idle.FailedConnections);
        Assert.Equal(0, idle.AcceptLoopErrors);

        await harness.Terminator.DisposeAsync();
        await harness.Listener.Exited.WithTimeout("the idle accept loop to exit");

        Assert.Equal(1, harness.Listener.StopCalls);
        Assert.Equal(1, harness.Listener.DisposeCalls);
        Assert.Equal(1, harness.Stack.DisposeCalls);
        Assert.Equal(1, harness.Stack.DropAllConnectionsCalls);
        Assert.Equal(0, harness.Terminator.GetStatistics().AcceptLoopErrors);
        Assert.Equal(0, harness.Terminator.GetStatistics().ActiveConnections);
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotentUnderConcurrentCalls_AndDoesNotDisposeTheBorrowedSink()
    {
        RecordingSink sink = new();
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler(), sink);
        VpnHoodTcpTerminator terminator = harness.Terminator;

        Task first = terminator.DisposeAsync().AsTask();
        Task second = terminator.DisposeAsync().AsTask();
        Task third = terminator.DisposeAsync().AsTask();
        await Task.WhenAll(first, second, third).WithTimeout("three concurrent dispose calls");
        await terminator.DisposeAsync();
        await terminator.DisposeAsync();

        Assert.Equal(1, harness.Listener.StopCalls);
        Assert.Equal(1, harness.Listener.DisposeCalls);
        Assert.Equal(1, harness.Stack.DisposeCalls);
        Assert.Equal(1, harness.Stack.DropAllConnectionsCalls);
        Assert.True(harness.Listener.Exited.IsCompleted);
        Assert.False(sink.Disposed);
        Assert.Equal(0, sink.DisposeCalls);
        Assert.Equal(0, terminator.GetStatistics().AcceptLoopErrors);
        Assert.Equal(0, terminator.GetStatistics().FailedConnections);
        Assert.Equal(0, terminator.GetStatistics().CompletedConnections);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_StopsActiveFlow_CleansItsStreams_ThenDisposesListenerAndStack()
    {
        FakeLog log = new();
        FakeTcpStack stack = new(log);
        RecordingSink sink = new();
        DuplexStreamPair clientPair = DuplexStreamPair.Create();
        DuplexStreamPair upstreamPair = DuplexStreamPair.Create();
        TaskCompletionSource handlerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DelegateHandler handler = new((_, _) =>
        {
            handlerEntered.TrySetResult();
            return ValueTask.FromResult<Stream>(upstreamPair.A);
        });
        VpnHoodTcpTerminator terminator = new(
            handler,
            stack,
            sink,
            new VpnHoodTcpTerminatorOptions { HandlerTimeout = TimeSpan.FromSeconds(10) });
        try
        {
            await stack.Listener.Accepting.WithTimeout("the direct accept loop to start");
            FakeTcpClient client = new(clientPair.A, TestEndpoints.Destination, TestEndpoints.Source, log, "flow-client");
            stack.Listener.Enqueue(client);
            await handlerEntered.Task.WithTimeout("the handler to be entered");
            await TestTimeout.UntilAsync(
                () => terminator.GetStatistics().ActiveConnections == 1,
                "the flow to become active");

            await terminator.DisposeAsync().AsTask().WithTimeout("disposal with an active flow");

            Assert.True(client.IsDisposed);
            Assert.Equal(1, client.DisposeAsyncCalls);
            byte[] scratch = new byte[1];
            int clientRead = await clientPair.B.ReadAsync(scratch.AsMemory()).AsTask()
                .WithTimeout("client stream EOF after disposal");
            int upstreamRead = await upstreamPair.B.ReadAsync(scratch.AsMemory()).AsTask()
                .WithTimeout("upstream stream EOF after disposal");
            Assert.Equal(0, clientRead);
            Assert.Equal(0, upstreamRead);

            TcpTerminatorStatistics stats = terminator.GetStatistics();
            Assert.Equal(0, stats.ActiveConnections);
            Assert.Equal(1, stats.AcceptedConnections);
            Assert.Equal(1, stats.FailedConnections);
            Assert.Equal(0, stats.CompletedConnections);
            Assert.Equal(0, stats.RejectedConnections);
            Assert.Equal(0, stats.HandlerExceptions);
            Assert.Equal(0, stats.HandlerTimeouts);
            Assert.Equal(0, stats.RelayErrors);
            Assert.Equal(0, stats.AcceptLoopErrors);
            Assert.Equal(1, stack.Listener.StopCalls);
            Assert.Equal(1, stack.Listener.DisposeCalls);
            Assert.Equal(1, stack.DropAllConnectionsCalls);
            Assert.Equal(1, stack.DisposeCalls);
            Assert.False(sink.Disposed);

            string[] events = log.Snapshot();
            int stop = Array.IndexOf(events, "listener.stop");
            int clientDisposed = Array.IndexOf(events, "flow-client.dispose");
            int listenerDisposed = Array.IndexOf(events, "listener.dispose");
            int stackDisposed = Array.IndexOf(events, "stack.dispose");
            string joined = string.Join(", ", events);
            Assert.True(stop >= 0, "listener.stop missing from: " + joined);
            Assert.True(clientDisposed >= 0, "flow-client.dispose missing from: " + joined);
            Assert.True(listenerDisposed >= 0, "listener.dispose missing from: " + joined);
            Assert.True(stackDisposed >= 0, "stack.dispose missing from: " + joined);
            Assert.True(stop < listenerDisposed, "listener must stop before it is disposed: " + joined);
            Assert.True(clientDisposed < listenerDisposed, "active flow must be cleaned before listener disposal: " + joined);
            Assert.True(listenerDisposed < stackDisposed, "stack must be disposed last: " + joined);
        }
        finally
        {
            await terminator.DisposeAsync();
            await sink.DisposeAsync();
        }
    }
}


using System.Text;
using TsubasaSharp.Rules;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneLifecycleTests
{
    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        return result.Engine!;
    }

    [Fact]
    public async Task StartAsync_IsIdempotent_CancelStopsLoop_AndDisposesResourcesOnce()
    {
        var device = new FakeTunDevice();
        var direct = new RecordingDirectTcpConnector();
        var proxy = new RecordingProxyTcpConnector();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = direct,
            ProxyTcpConnector = proxy,
            EnableDirectUdpTransport = false,
        });
        using var cts = new CancellationTokenSource();
        Task firstStart = plane.StartAsync(cts.Token);
        Assert.True(firstStart.IsCompletedSuccessfully);
        Task secondStart = plane.StartAsync(CancellationToken.None);
        Assert.True(secondStart.IsCompletedSuccessfully);
        Task run = plane.RunAsync(CancellationToken.None).AsTask();
        Assert.False(plane.Completion.IsCompleted);
        Assert.True(plane.GetSnapshot().Started);
        await TestWait.UntilAsync(() => device.ReadCalls >= 1, "the pipeline loop to start reading from the device");

        await cts.CancelAsync();
        await run.WithTimeout(what: "run completion after caller cancellation");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.False(state.Disposed);
        Assert.True(device.Disposed);
        Assert.Equal(1, direct.DisposeCalls);
        Assert.Equal(1, proxy.DisposeCalls);
        Assert.Equal(0, state.CleanupFailures);
        Assert.Equal(0, state.RunFailures);
        Assert.True(plane.Completion.IsCompletedSuccessfully);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await plane.StartAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await plane.RunAsync());

        await plane.DisposeAsync();
        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Disposed);
        Assert.Equal(1, direct.DisposeCalls);
        Assert.Equal(1, proxy.DisposeCalls);
        Assert.Equal(0, state.CleanupFailures);
        Assert.True(plane.IsDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await plane.StartAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await plane.RunAsync());
    }

    [Fact]
    public async Task DisposeAsync_BeforeStart_ClosesDeviceAndConnectors_AndIsIdempotent()
    {
        var device = new FakeTunDevice();
        var direct = new RecordingDirectTcpConnector();
        var proxy = new RecordingProxyTcpConnector();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = direct,
            ProxyTcpConnector = proxy,
            EnableDirectUdpTransport = false,
        });

        await plane.DisposeAsync();
        await plane.DisposeAsync();
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.True(state.Disposed);
        Assert.False(state.Started);
        Assert.False(state.Completed);
        Assert.Equal(0, state.CleanupFailures);
        Assert.True(device.Disposed);
        Assert.Equal(0, device.ReadCalls);
        Assert.Equal(1, direct.DisposeCalls);
        Assert.Equal(1, proxy.DisposeCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await plane.RunAsync());
    }

    [Fact]
    public async Task DisposeAsync_WhileRunning_CancelsLoop_AndCompletesCleanly()
    {
        var device = new FakeTunDevice();
        var direct = new RecordingDirectTcpConnector();
        var proxy = new RecordingProxyTcpConnector();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = direct,
            ProxyTcpConnector = proxy,
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();
        Task completion = plane.Completion;
        await TestWait.UntilAsync(() => device.ReadCalls >= 1, "the pipeline loop to start reading from the device");

        await plane.DisposeAsync();
        await plane.DisposeAsync();
        Assert.True(completion.IsCompletedSuccessfully);
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.True(state.Started);
        Assert.True(state.Completed);
        Assert.True(state.Disposed);
        Assert.True(device.Disposed);
        Assert.Equal(1, direct.DisposeCalls);
        Assert.Equal(1, proxy.DisposeCalls);
        Assert.Equal(0, state.CleanupFailures);
        Assert.Equal(0, state.RunFailures);
    }

    [Fact]
    public async Task CleanupFailure_IsCounted_AndRemainingResourcesAreStillDisposed()
    {
        var device = new FakeTunDevice { DisposeException = new IOException("simulated device dispose failure") };
        var direct = new RecordingDirectTcpConnector();
        var proxy = new RecordingProxyTcpConnector();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = direct,
            ProxyTcpConnector = proxy,
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();
        await TestWait.UntilAsync(() => device.ReadCalls >= 1, "the pipeline loop to start reading from the device");

        await plane.DisposeAsync();
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(state.Disposed);
        Assert.True(device.Disposed);
        Assert.True(state.CleanupFailures >= 1);
        Assert.Equal(1, direct.DisposeCalls);
        Assert.Equal(1, proxy.DisposeCalls);
        Assert.Equal(0, state.RunFailures);
    }

    [Fact]
    public async Task Connectors_AreDisposedAfterPipelineAndDevice()
    {
        var device = new FakeTunDevice();
        var connector = new OrderRecordingTcpConnector(device);
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = connector,
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();
        await TestWait.UntilAsync(() => device.ReadCalls >= 1, "the pipeline loop to start reading from the device");

        await plane.DisposeAsync();
        Assert.Equal(1, connector.DisposeCalls);
        Assert.True(connector.DeviceWasDisposedWhenConnectorDisposed);
        Assert.True(device.Disposed);
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
        await connector.Disposed.WithTimeout(what: "connector disposal notification");
    }

    [Fact]
    public async Task DeviceReadFailure_CompletesPlaneWithoutThrowing_AndIsCounted()
    {
        var device = new FakeTunDevice { ReadException = new IOException("simulated device read failure") };
        var direct = new RecordingDirectTcpConnector();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = direct,
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();

        await plane.Completion.WithTimeout(what: "data plane completion after a device read failure");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.Equal(1, state.Pipeline.DeviceReadErrors);
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(0, state.CleanupFailures);
        Assert.True(device.Disposed);
        Assert.Equal(1, device.ReadCalls);
        Assert.Equal(1, direct.DisposeCalls);

        await plane.DisposeAsync();
        Assert.True(plane.GetSnapshot().Disposed);
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    [Fact]
    public async Task ProtectedDirectTcpConnector_ProtectsSocket_ThenEchoesOverLoopback()
    {
        await using LoopbackTcpEchoServer echo = new();
        Socket? protectedSocket = null;
        int protectCalls = 0;
        var protector = new DelegateSocketProtector(socket =>
        {
            Assert.Null(protectedSocket);
            protectedSocket = socket;
            Interlocked.Increment(ref protectCalls);
        });
        var connector = new ProtectedDirectTcpConnector(protector);
        byte[] payload = Encoding.UTF8.GetBytes("protected direct socket echo payload");

        await using Stream stream = await connector.ConnectAsync(new IPEndPoint(IPAddress.Loopback, echo.Port));
        Assert.NotNull(protectedSocket);
        Assert.Equal(1, Volatile.Read(ref protectCalls));
        Assert.True(protectedSocket.Connected);
        Assert.Equal(AddressFamily.InterNetwork, protectedSocket.AddressFamily);
        Assert.Equal(ProtocolType.Tcp, protectedSocket.ProtocolType);

        await stream.WriteAsync(payload);
        await stream.FlushAsync();
        byte[] received = new byte[payload.Length];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int offset = 0;
        while (offset < received.Length)
        {
            int read = await stream.ReadAsync(received.AsMemory(offset), timeout.Token);
            Assert.True(read > 0, "The loopback echo server closed the connection early.");
            offset += read;
        }
        Assert.Equal(payload, received);
        Assert.Equal(1, Volatile.Read(ref protectCalls));
        Assert.True(echo.Accepted >= 1);
    }

    [Fact]
    public async Task ProtectedDirectTcpConnector_WhenProtectorThrows_DoesNotConnect()
    {
        int protectCalls = 0;
        var protector = new DelegateSocketProtector(_ =>
        {
            Interlocked.Increment(ref protectCalls);
            throw new InvalidOperationException("protect failure for test");
        });
        var connector = new ProtectedDirectTcpConnector(protector);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await connector.ConnectAsync(new IPEndPoint(IPAddress.Loopback, 9)));
        Assert.Equal(1, Volatile.Read(ref protectCalls));
    }

    private sealed class OrderRecordingTcpConnector : IDirectTcpConnector, IAsyncDisposable
    {
        private readonly FakeTunDevice _device;
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCalls;

        public OrderRecordingTcpConnector(FakeTunDevice device) => _device = device;

        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public bool DeviceWasDisposedWhenConnectorDisposed { get; private set; }
        public Task Disposed => _disposed.Task;

        public ValueTask<Stream> ConnectAsync(IPEndPoint destination, CancellationToken cancellationToken = default)
            => ValueTask.FromException<Stream>(new IOException("This connector is only used to observe disposal ordering."));

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCalls);
            DeviceWasDisposedWhenConnectorDisposed = _device.Disposed;
            _disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}

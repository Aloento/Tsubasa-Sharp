using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Cli;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class DirectRuntimePostQuantumTests
{
    private const string SamplePassword = "direct-runtime-pq-test-password-0123456789";

    [Theory]
    [InlineData(PostQuantumPolicy.Opportunistic, PostQuantumPolicy.Opportunistic)]
    [InlineData(PostQuantumPolicy.Required, PostQuantumPolicy.Required)]
    [InlineData(PostQuantumPolicy.Disabled, PostQuantumPolicy.Opportunistic)]
    [InlineData(PostQuantumPolicy.Opportunistic, PostQuantumPolicy.Disabled)]
    [InlineData(PostQuantumPolicy.Disabled, PostQuantumPolicy.Disabled)]
    public async Task DirectUdpRuntime_RelaysApplicationDataForCompatiblePolicies(PostQuantumPolicy clientPolicy, PostQuantumPolicy serverPolicy)
    {
        await RunDirectAsync(clientPolicy, serverPolicy, useObfs: false, expectEcho: true);
    }

    [Fact]
    public async Task DirectUdpRuntime_DefaultPostQuantumHandshakeWorksThroughObfs()
    {
        await RunDirectAsync(PostQuantumPolicy.Opportunistic, PostQuantumPolicy.Opportunistic, useObfs: true, expectEcho: true);
    }

    [Fact]
    public async Task DirectUdpRuntime_ContinuousAdaptiveFecRelaysApplicationData()
    {
        await RunDirectAsync(PostQuantumPolicy.Opportunistic, PostQuantumPolicy.Opportunistic, useObfs: false, expectEcho: true, adaptive: true);
    }

    [Theory]
    [InlineData(PostQuantumPolicy.Required, PostQuantumPolicy.Disabled)]
    [InlineData(PostQuantumPolicy.Disabled, PostQuantumPolicy.Required)]
    public async Task DirectUdpRuntime_RequiredPolicyNeverDeliversToADisabledPeer(PostQuantumPolicy clientPolicy, PostQuantumPolicy serverPolicy)
    {
        await RunDirectAsync(clientPolicy, serverPolicy, useObfs: false, expectEcho: false);
    }

    private static async Task RunDirectAsync(PostQuantumPolicy clientPolicy, PostQuantumPolicy serverPolicy, bool useObfs, bool expectEcho, bool adaptive = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        CancellationToken ct = timeout.Token;
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        int serverPort = GetFreeUdpPort();
        int clientPort = GetFreeUdpPort();
        await using var echo = new UdpEchoServer();
        using var serverCodec = useObfs ? new ObfsCodec(psk, ObfsPrefixStyle.Random) : null;
        using var clientCodec = useObfs ? new ObfsCodec(psk, ObfsPrefixStyle.Random) : null;
        using var serverCts = new CancellationTokenSource();
        using var clientCts = new CancellationTokenSource();
        IPEndPoint serverListen = new(IPAddress.Loopback, serverPort);
        IPEndPoint serverEndpoint = new(IPAddress.Loopback, serverPort);
        IPEndPoint clientListen = new(IPAddress.Loopback, clientPort);
        Task<int> serverTask = Task.Run(() => ServerRuntime.RunAsync(
            serverListen, new IPEndPoint(IPAddress.Loopback, echo.Port), psk, serverCts.Token,
            obfs: serverCodec, postQuantum: serverPolicy, adaptive: adaptive));
        Task<int> clientTask = Task.Run(() => ClientRuntime.RunAsync(
            clientListen, serverEndpoint, psk, clientCts.Token,
            obfs: clientCodec, postQuantum: clientPolicy, adaptive: adaptive));

        try
        {
            using var app = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            app.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            byte[] payload = Encoding.UTF8.GetBytes($"direct-pq-runtime:{clientPolicy}:{serverPolicy}:{useObfs}:" + new string('x', 80));
            var buffer = new byte[65535];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            if (expectEcho)
            {
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (clientTask.IsCompleted) throw new Xunit.Sdk.XunitException($"client runtime stopped before relaying data: {Describe(clientTask)}");
                    if (serverTask.IsCompleted) throw new Xunit.Sdk.XunitException($"server runtime stopped before relaying data: {Describe(serverTask)}");
                    app.SendTo(payload, SocketFlags.None, clientListen);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(300);
                    try
                    {
                        SocketReceiveFromResult received = await app.ReceiveFromAsync(buffer, SocketFlags.None, any, attempt.Token);
                        Assert.Equal(payload, buffer.AsSpan(0, received.ReceivedBytes).ToArray());
                        break;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (DateTime.UtcNow >= deadline)
                            throw new TimeoutException($"no echoed datagram for client={clientPolicy}, server={serverPolicy}, obfs={useObfs} within 25 s");
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // Windows can report an ICMP port-unreachable for a datagram sent
                        // before the peer bound its listener; retry with a fresh datagram.
                    }
                }
                Assert.True(echo.Received >= 1);
            }
            else
            {
                app.SendTo(payload, SocketFlags.None, clientListen);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                Assert.Equal(0, echo.Received);
                Assert.False(clientTask.IsCompleted, $"client runtime stopped: {Describe(clientTask)}");
                Assert.False(serverTask.IsCompleted, $"server runtime stopped: {Describe(serverTask)}");
            }
        }
        finally
        {
            clientCts.Cancel();
            serverCts.Cancel();
            await ObserveStoppedAsync(clientTask, "client");
            await ObserveStoppedAsync(serverTask, "server");
        }
    }

    private static string Describe(Task task) => task.IsFaulted ? $"faulted: {task.Exception?.GetBaseException().Message}" : $"status {task.Status}";

    private static async Task ObserveStoppedAsync(Task<int> task, string name)
    {
        int code = await task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, code);
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private sealed class UdpEchoServer : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private int _received;

        public UdpEchoServer()
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
            _loop = Task.Run(LoopAsync);
        }

        public int Port { get; }
        public int Received => Volatile.Read(ref _received);

        private async Task LoopAsync()
        {
            var buffer = new byte[65535];
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult received = await _socket.ReceiveFromAsync(
                        buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token);
                    if (received.ReceivedBytes == 0) continue;
                    Interlocked.Increment(ref _received);
                    await _socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, received.RemoteEndPoint, _cts.Token);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _socket.Dispose();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            _cts.Dispose();
        }
    }
}

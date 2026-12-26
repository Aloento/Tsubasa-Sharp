using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class PostQuantumCleanupTests
{
    private static readonly byte[] Psk = TestData.Fill(0x5A, 32);
    private static readonly byte[] MalformedKem = new byte[] { (byte)TunnelFrameType.Kem, 1, 14, 0, 0, 0, 0, 0, 89 };

    [Fact]
    public async Task ServerRuntime_RejectedPostQuantumExchange_RemovesAndDisposesSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var runCts = new CancellationTokenSource();
        using var upstream = NewUdpSocket();
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        int closed = 0;
        var closedTcs = new TaskCompletionSource<ServerPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> serverTask = ServerRuntime.RunAsync(
            serverEndpoint, upstreamEndpoint, Psk, runCts.Token,
            postQuantumExchangeTimeout: TimeSpan.FromSeconds(10),
            onSessionClosed: peer =>
            {
                Interlocked.Increment(ref closed);
                closedTcs.TrySetResult(peer);
            });
        try
        {
            using Socket socket = NewUdpSocket();
            socket.Connect(serverEndpoint);
            using Session client = await HandshakeAsync(
                socket, Psk, ProtocolV2.CapPq, timeout.Token);
            byte[] rejected = client.SendInitial(MalformedKem);
            await socket.SendAsync(rejected, SocketFlags.None, timeout.Token);

            ServerPeer peer = await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.True(peer.IsDisposed);
            Assert.Equal(1, Volatile.Read(ref closed));

            // A failed driver must not receive more datagrams after its session was removed.
            for (int i = 0; i < 5; i++)
                await socket.SendAsync(rejected, SocketFlags.None, timeout.Token);
            await Task.Delay(100, timeout.Token);
            Assert.Equal(1, Volatile.Read(ref closed));
            Assert.False(serverTask.IsCompleted, $"server stopped after rejected exchange: {Describe(serverTask)}");
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await serverTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task ServerRuntime_UnansweredPostQuantumExchange_TimesOutAndDisposesSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var runCts = new CancellationTokenSource();
        using var upstream = NewUdpSocket();
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        int closed = 0;
        var closedTcs = new TaskCompletionSource<ServerPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> serverTask = ServerRuntime.RunAsync(
            serverEndpoint, upstreamEndpoint, Psk, runCts.Token,
            postQuantumExchangeTimeout: TimeSpan.FromMilliseconds(500),
            onSessionClosed: peer =>
            {
                Interlocked.Increment(ref closed);
                closedTcs.TrySetResult(peer);
            });
        try
        {
            using Socket socket = NewUdpSocket();
            socket.Connect(serverEndpoint);
            using Session client = await HandshakeAsync(
                socket, Psk, ProtocolV2.CapPq, timeout.Token);
            ServerPeer peer = await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.True(peer.IsDisposed);
            Assert.Equal(1, Volatile.Read(ref closed));
            Assert.False(serverTask.IsCompleted, $"server stopped after exchange timeout: {Describe(serverTask)}");
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await serverTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task RelayRuntime_RejectedPostQuantumExchange_RemovesAndDisposesPeer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var runCts = new CancellationTokenSource();
        var relayEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        int closed = 0;
        var closedTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> relayTask = StreamRelayRuntime.RunRelayAsync(
            relayEndpoint, Psk, runCts.Token,
            transport: CarrierSelectionMode.Udp,
            postQuantumExchangeTimeout: TimeSpan.FromSeconds(10),
            onSessionClosed: sessionId =>
            {
                Interlocked.Increment(ref closed);
                closedTcs.TrySetResult(sessionId);
            });
        try
        {
            using Socket socket = NewUdpSocket();
            socket.Connect(relayEndpoint);
            using Session client = await HandshakeAsync(
                socket, Psk, ProtocolV2.CapTsm | ProtocolV2.CapPq | ProtocolV2.Cap312, timeout.Token);
            byte[] rejected = client.SendInitial(MalformedKem);
            await socket.SendAsync(rejected, SocketFlags.None, timeout.Token);

            uint closedId = await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.Equal(client.SessionId, closedId);
            Assert.Equal(1, Volatile.Read(ref closed));

            for (int i = 0; i < 5; i++)
                await socket.SendAsync(rejected, SocketFlags.None, timeout.Token);
            await Task.Delay(100, timeout.Token);
            Assert.Equal(1, Volatile.Read(ref closed));
            Assert.False(relayTask.IsCompleted, $"relay stopped after rejected exchange: {Describe(relayTask)}");
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task RelayRuntime_UnansweredPostQuantumExchange_TimesOutAndDisposesPeer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var runCts = new CancellationTokenSource();
        var relayEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        int closed = 0;
        var closedTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> relayTask = StreamRelayRuntime.RunRelayAsync(
            relayEndpoint, Psk, runCts.Token,
            transport: CarrierSelectionMode.Udp,
            postQuantumExchangeTimeout: TimeSpan.FromMilliseconds(500),
            onSessionClosed: sessionId =>
            {
                Interlocked.Increment(ref closed);
                closedTcs.TrySetResult(sessionId);
            });
        try
        {
            using Socket socket = NewUdpSocket();
            socket.Connect(relayEndpoint);
            using Session client = await HandshakeAsync(
                socket, Psk, ProtocolV2.CapTsm | ProtocolV2.CapPq | ProtocolV2.Cap312, timeout.Token);
            uint closedId = await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.Equal(client.SessionId, closedId);
            Assert.Equal(1, Volatile.Read(ref closed));
            Assert.False(relayTask.IsCompleted, $"relay stopped after exchange timeout: {Describe(relayTask)}");
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    private static Socket NewUdpSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static async Task<Session> HandshakeAsync(
        Socket socket, byte[] psk, ulong capabilities, CancellationToken ct)
    {
        var initiator = new HandshakeInitiator(psk, capabilities: capabilities);
        byte[] init = initiator.CreateInit();
        await socket.SendAsync(init, SocketFlags.None, ct);
        var buffer = new byte[4096];
        int received = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct);
        HandshakeInitiatorResult result = initiator.Finish(buffer.AsSpan(0, received));
        Assert.True(result.Succeeded, "v2 handshake did not complete");
        Session session = result.Session ?? throw new InvalidOperationException("handshake returned no session");
        Assert.True(session.Has(ProtocolV2.CapPq));
        Assert.True(session.CanUpgradePostQuantum);
        return session;
    }

    private static string Describe(Task task) =>
        task.IsFaulted ? $"faulted: {task.Exception?.GetBaseException().Message}" : $"status {task.Status}";

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}

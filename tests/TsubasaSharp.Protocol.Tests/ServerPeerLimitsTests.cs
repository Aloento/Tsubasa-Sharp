using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class ServerPeerLimitsTests
{
    private static readonly byte[] Psk = TestData.Fill(0x6B, 32);
    private static readonly byte[] MalformedKem = new byte[] { (byte)TunnelFrameType.Kem, 1, 14, 0, 0, 0, 0, 0, 89 };

    [Fact]
    public void PeerTaskTracker_PrunesCompletedTasksWhenNextPeerIsAdded()
    {
        var tracker = new PeerTaskTracker();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Add(first.Task);
        Assert.Equal(1, tracker.Count);
        first.SetResult();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.Add(second.Task);

        Assert.Equal(1, tracker.Count);
        Assert.Same(second.Task, Assert.Single(tracker.Snapshot()));
    }

    [Fact]
    public async Task ServerRuntime_PrunesCompletedSessionTaskOnNextAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var runCts = new CancellationTokenSource();
        using Socket upstream = NewUdpSocket();
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        var tracker = new PeerTaskTracker();
        var firstClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closed = 0;
        Task<int> serverTask = ServerRuntime.RunAsync(
            serverEndpoint, upstreamEndpoint, Psk, runCts.Token,
            postQuantumExchangeTimeout: TimeSpan.FromMilliseconds(400),
            onSessionClosed: _ =>
            {
                Interlocked.Increment(ref closed);
                firstClosed.TrySetResult();
            },
            maxSessions: 4,
            taskTracker: tracker);
        try
        {
            using Socket socket1 = NewUdpSocket();
            socket1.Connect(serverEndpoint);
            using Session client1 = await HandshakeAsync(socket1, Psk, ProtocolV2.CapPq, timeout.Token);
            await WaitUntilAsync(() => tracker.Count == 1, "the first peer task to be tracked", timeout.Token);
            await firstClosed.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Task firstTask = Assert.Single(tracker.Snapshot());
            await firstTask.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);

            using Socket socket2 = NewUdpSocket();
            socket2.Connect(serverEndpoint);
            using Session client2 = await HandshakeAsync(socket2, Psk, ProtocolV2.CapPq, timeout.Token);
            await WaitUntilAsync(
                () =>
                {
                    Task[] snapshot = tracker.Snapshot();
                    return snapshot.Length == 1 && !ReferenceEquals(snapshot[0], firstTask);
                },
                "the completed peer task to be pruned on the next admission",
                timeout.Token);
            Assert.Equal(1, tracker.Count);
            Assert.False(serverTask.IsCompleted, $"server stopped after admitting a replacement session: {Describe(serverTask)}");
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await serverTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task ServerRuntime_RefusesSessionBeyondMaxSessionsAndKeepsServingExistingPeer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var runCts = new CancellationTokenSource();
        using Socket upstream = NewUdpSocket();
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        var tracker = new PeerTaskTracker();
        int closed = 0;
        Task<int> serverTask = ServerRuntime.RunAsync(
            serverEndpoint, upstreamEndpoint, Psk, runCts.Token,
            onSessionClosed: _ => Interlocked.Increment(ref closed),
            maxSessions: 1,
            taskTracker: tracker);
        try
        {
            using Socket socket1 = NewUdpSocket();
            socket1.Connect(serverEndpoint);
            using Session client1 = await HandshakeAsync(socket1, Psk, 0, timeout.Token);
            await WaitUntilAsync(() => tracker.Count == 1, "the first peer task to be tracked", timeout.Token);

            byte[] firstPayload = "first-session"u8.ToArray();
            await socket1.SendAsync(client1.Send(TunnelFrameCodec.BuildData(firstPayload, 0), 0), SocketFlags.None, timeout.Token);
            Assert.Equal(firstPayload, await ReceiveUpstreamAsync(upstream, 5000, timeout.Token));

            using Socket socket2 = NewUdpSocket();
            socket2.Connect(serverEndpoint);
            // The refused dialer must not receive a successful handshake response: it has no
            // session slot, so confirming one would black-hole its traffic until the dial timeout.
            var rejectedInitiator = new HandshakeInitiator(Psk, capabilities: 0);
            await socket2.SendAsync(rejectedInitiator.CreateInit(), SocketFlags.None, timeout.Token);
            await AssertNoHandshakeResponseAsync(socket2, timeout.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ReceiveUpstreamAsync(upstream, 250, timeout.Token));

            Assert.Equal(0, Volatile.Read(ref closed));
            Assert.Equal(1, tracker.Count);
            Assert.False(serverTask.IsCompleted, $"server stopped after refusing an over-capacity session: {Describe(serverTask)}");

            byte[] thirdPayload = "existing-session-still-works"u8.ToArray();
            await socket1.SendAsync(client1.Send(TunnelFrameCodec.BuildData(thirdPayload, 0), 0), SocketFlags.None, timeout.Token);
            Assert.Equal(thirdPayload, await ReceiveUpstreamAsync(upstream, 5000, timeout.Token));
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await serverTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(1, Volatile.Read(ref closed));
    }

    [Fact]
    public async Task ServerRuntime_ReleasesSlotsWhenPeersCompleteOutsideExchangeFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var runCts = new CancellationTokenSource();
        using Socket upstream = NewUdpSocket();
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        var admitted = new ConcurrentQueue<ServerPeer>();
        var closedSessions = new ConcurrentQueue<uint>();
        Task<int> serverTask = ServerRuntime.RunAsync(
            serverEndpoint, upstreamEndpoint, Psk, runCts.Token,
            onSessionClosed: peer => closedSessions.Enqueue(peer.Session.SessionId),
            maxSessions: 2,
            onPeerAdmitted: admitted.Enqueue);
        const int churn = 5;
        try
        {
            // Peer stop is a normal RunAsync completion outside the post-quantum failure path.
            // Repeating it more than maxSessions times must keep freeing the admission slots.
            for (int i = 0; i < churn; i++)
            {
                using Socket socket = NewUdpSocket();
                socket.Connect(serverEndpoint);
                using Session client = await HandshakeAsync(socket, Psk, 0, timeout.Token);
                await WaitUntilAsync(() => !admitted.IsEmpty, $"peer {i} to be admitted", timeout.Token);
                Assert.True(admitted.TryDequeue(out ServerPeer? peer));
                uint sessionId = peer.Session.SessionId;
                await peer.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
                await WaitUntilAsync(() => closedSessions.Count == i + 1, $"peer {i} completion to free its session slot", timeout.Token);
                Assert.Contains(sessionId, closedSessions);
            }
            Assert.Equal(churn, closedSessions.Count);
            Assert.False(serverTask.IsCompleted, $"server stopped during completion churn: {Describe(serverTask)}");
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await serverTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(churn, closedSessions.Count);
    }

    [Fact]
    public async Task RelayRuntime_PrunesCompletedPeerTaskOnNextAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var runCts = new CancellationTokenSource();
        var relayEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        var tracker = new PeerTaskTracker();
        var firstClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closed = 0;
        Task<int> relayTask = StreamRelayRuntime.RunRelayAsync(
            relayEndpoint, Psk, runCts.Token,
            transport: CarrierSelectionMode.Udp,
            postQuantumExchangeTimeout: TimeSpan.FromMilliseconds(400),
            onSessionClosed: _ =>
            {
                Interlocked.Increment(ref closed);
                firstClosed.TrySetResult();
            },
            maxPeers: 4,
            taskTracker: tracker);
        try
        {
            using Socket socket1 = NewUdpSocket();
            socket1.Connect(relayEndpoint);
            using Session client1 = await HandshakeAsync(socket1, Psk, ProtocolV2.CapTsm | ProtocolV2.CapPq | ProtocolV2.Cap312, timeout.Token);
            await WaitUntilAsync(() => tracker.Count == 1, "the first peer task to be tracked", timeout.Token);
            await firstClosed.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Task firstTask = Assert.Single(tracker.Snapshot());
            await firstTask.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);

            using Socket socket2 = NewUdpSocket();
            socket2.Connect(relayEndpoint);
            using Session client2 = await HandshakeAsync(socket2, Psk, ProtocolV2.CapTsm | ProtocolV2.CapPq | ProtocolV2.Cap312, timeout.Token);
            await WaitUntilAsync(
                () =>
                {
                    Task[] snapshot = tracker.Snapshot();
                    return snapshot.Length == 1 && !ReferenceEquals(snapshot[0], firstTask);
                },
                "the completed peer task to be pruned on the next admission",
                timeout.Token);
            Assert.Equal(1, tracker.Count);
            Assert.False(relayTask.IsCompleted, $"relay stopped after admitting a replacement peer: {Describe(relayTask)}");
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task RelayRuntime_RefusesPeerBeyondMaxPeersAndKeepsServingExistingPeer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var runCts = new CancellationTokenSource();
        var relayEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        var tracker = new PeerTaskTracker();
        var closedTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        int closed = 0;
        Task<int> relayTask = StreamRelayRuntime.RunRelayAsync(
            relayEndpoint, Psk, runCts.Token,
            transport: CarrierSelectionMode.Udp,
            postQuantumExchangeTimeout: TimeSpan.FromSeconds(10),
            onSessionClosed: sessionId =>
            {
                Interlocked.Increment(ref closed);
                closedTcs.TrySetResult(sessionId);
            },
            maxPeers: 1,
            taskTracker: tracker);
        try
        {
            using Socket socket1 = NewUdpSocket();
            socket1.Connect(relayEndpoint);
            using Session client1 = await HandshakeAsync(socket1, Psk, ProtocolV2.CapTsm | ProtocolV2.CapPq | ProtocolV2.Cap312, timeout.Token);
            await WaitUntilAsync(() => tracker.Count == 1, "the first peer task to be tracked", timeout.Token);

            // A failed post-quantum exchange makes an admitted peer close and removes it. Because no
            // peer exists for this over-capacity session, the malformed frame must not produce a close.
            using Socket socket2 = NewUdpSocket();
            socket2.Connect(relayEndpoint);
            // Refuse admission before sending the success response. No peer exists for this
            // over-capacity session, so a later malformed frame cannot produce a close either.
            var rejectedInitiator = new HandshakeInitiator(Psk, capabilities: ProtocolV2.CapTsm | ProtocolV2.CapPq | ProtocolV2.Cap312);
            await socket2.SendAsync(rejectedInitiator.CreateInit(), SocketFlags.None, timeout.Token);
            await AssertNoHandshakeResponseAsync(socket2, timeout.Token);
            Assert.Equal(0, Volatile.Read(ref closed));
            Assert.Equal(1, tracker.Count);
            Assert.False(relayTask.IsCompleted, $"relay stopped after refusing an over-capacity peer: {Describe(relayTask)}");

            // The listener still routes datagrams for the admitted peer and removes it on failure.
            byte[] firstRejected = client1.SendInitial(MalformedKem);
            await socket1.SendAsync(firstRejected, SocketFlags.None, timeout.Token);
            uint closedId = await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Assert.Equal(client1.SessionId, closedId);
            Assert.Equal(1, Volatile.Read(ref closed));
        }
        finally
        {
            runCts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(1, Volatile.Read(ref closed));
    }

    private static Socket NewUdpSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static async Task<Session> HandshakeAsync(Socket socket, byte[] psk, ulong capabilities, CancellationToken ct)
    {
        var initiator = new HandshakeInitiator(psk, capabilities: capabilities);
        await socket.SendAsync(initiator.CreateInit(), SocketFlags.None, ct);
        var buffer = new byte[4096];
        int received = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct);
        HandshakeInitiatorResult result = initiator.Finish(buffer.AsSpan(0, received));
        Assert.True(result.Succeeded, "v2 handshake did not complete");
        return result.Session ?? throw new InvalidOperationException("handshake returned no session");
    }

    private static async Task AssertNoHandshakeResponseAsync(Socket socket, CancellationToken ct)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromMilliseconds(350));
        var buffer = new byte[4096];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await socket.ReceiveAsync(buffer, SocketFlags.None, window.Token));
        Assert.False(ct.IsCancellationRequested);
    }

    private static async Task<byte[]> ReceiveUpstreamAsync(Socket upstream, int timeoutMs, CancellationToken ct)
    {
        using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        receiveCts.CancelAfter(timeoutMs);
        var buffer = new byte[65535];
        SocketReceiveFromResult result = await upstream.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), receiveCts.Token);
        return buffer.AsSpan(0, result.ReceivedBytes).ToArray();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new Xunit.Sdk.XunitException("Timed out waiting for " + what);
            await Task.Delay(20, ct);
        }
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

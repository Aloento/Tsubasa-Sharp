using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliMultipathIntegrationTests
{
    private static readonly byte[] Psk = TestData.Fill(0x33, 32);

    [Fact]
    public async Task MultipathClient_EchoesFragmentedDatagramAcrossTwoSockets()
    {
        await RunLoopbackAsync(paths: 2, carry: 2, payloadLength: 1500);
    }

    [Fact]
    public async Task LegacyClient_RemainsOnSingleSocketPathZero()
    {
        await RunLoopbackAsync(paths: 1, carry: null, payloadLength: 300);
    }

    [Fact]
    public async Task MultipathClient_LearnsRemoteEndpointOnEveryReceivingPath()
    {
        await RunLoopbackAsync(paths: 2, carry: 2, payloadLength: 1500, assertLearnedEndpoints: true);
    }

    private static async Task RunLoopbackAsync(int paths, int? carry, int payloadLength, bool assertLearnedEndpoints = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        var clientEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());

        using var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        upstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task echo = EchoLoopAsync(upstream, runCts.Token);
        Task<int> server = ServerRuntime.RunAsync(serverEndpoint, upstreamEndpoint, Psk, runCts.Token);
        var multipathCreated = new TaskCompletionSource<MultipathSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> client = ClientRuntime.RunAsync(clientEndpoint, serverEndpoint, Psk, runCts.Token, paths: paths, carry: carry,
            onMultipathCreated: session => multipathCreated.TrySetResult(session));

        try
        {
            using var app = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            app.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            app.Connect(clientEndpoint);
            byte[] payload = new byte[payloadLength];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 37 + 11);
            byte[] received = new byte[8192];
            bool matched = false;
            while (!matched && !timeout.IsCancellationRequested)
            {
                await app.SendAsync(payload, SocketFlags.None, timeout.Token);
                using var receiveWindow = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                receiveWindow.CancelAfter(200);
                try
                {
                    int length = await app.ReceiveAsync(received, SocketFlags.None, receiveWindow.Token);
                    matched = length == payload.Length && received.AsSpan(0, length).SequenceEqual(payload);
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                }
            }
            Assert.True(matched, $"echo did not return for paths={paths} carry={carry?.ToString() ?? "legacy"}");
            if (assertLearnedEndpoints)
            {
                MultipathSession multipath = await multipathCreated.Task.WaitAsync(timeout.Token);
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < deadline
                       && multipath.Snapshots().Count(static status => status.RemoteEndpoint is not null) < paths)
                {
                    await Task.Delay(20, timeout.Token);
                }
                PathStatus[] learned = multipath.Snapshots().Where(static status => status.PacketsReceived > 0).ToArray();
                Assert.True(learned.Length >= paths, $"expected {paths} receiving paths to learn {serverEndpoint}, got {learned.Length}");
                Assert.All(learned, status =>
                {
                    Assert.Equal(serverEndpoint, status.RemoteEndpoint);
                    Assert.Equal(0, status.AddressGeneration);
                });
                Assert.Contains(learned, static status => status.Id == 0);
            }
        }
        finally
        {
            runCts.Cancel();
            try { await Task.WhenAll(server, client, echo); }
            catch (OperationCanceledException) { }
        }
        Assert.Equal(0, await server);
        Assert.Equal(0, await client);
    }

    private static async Task EchoLoopAsync(Socket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[65535];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult result = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), ct);
                await socket.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, result.RemoteEndPoint, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (SocketException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}

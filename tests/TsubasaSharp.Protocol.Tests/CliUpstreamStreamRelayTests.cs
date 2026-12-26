using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;
using TsubasaSharp.Tun.Runtime;
using TsubasaSharp.UpstreamStreams;

namespace TsubasaSharp.Protocol.Tests;

/// <summary>
/// End-to-end checks that the shipping relay accepts the upstream Tsubasa stream protocol alongside TSMS/1
/// and that a client which selects upstream streams actually exchanges bytes through a relayed TCP target.
/// </summary>
public sealed class CliUpstreamStreamRelayTests
{
    private const string SamplePassword = "upstream-stream-relay-test-password-0123456789";

    [Fact]
    public async Task UpstreamClientNegotiatesCapStreamAndRoundTripsThroughRelay()
    {
        await RoundTripThroughRelayAsync(useUpstreamStreams: true);
    }

    [Fact]
    public async Task DefaultClientStillNegotiatesTsmAndRoundTripsThroughTheSameRelay()
    {
        await RoundTripThroughRelayAsync(useUpstreamStreams: false);
    }

    [Fact]
    public async Task Socks5ProxySelectedByProfileRoundTripsOverUpstreamRelay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken ct = timeout.Token;
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-upstream-stream-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        const string environmentName = "TSUBASA_UPSTREAM_STREAM_TEST_PASSWORD";
        try
        {
            string profilePath = Path.Combine(directory, "profile.json");
            new ProfileStore(profilePath).Save(new ClientProfile
            {
                Name = "upstream-socks5",
                ServerHost = "127.0.0.1",
                ServerPort = 42000,
                PasswordEnvironmentVariable = environmentName,
                FecGeneration = 16,
                FecRepairs = 0,
                Harq = false,
                Reorder = false,
                ObfsPrefix = ObfsPrefix.Off,
                UpstreamStreams = true,
            });
            string? Environment(string name) => name == environmentName ? SamplePassword : null;
            RunOptions options = CommandLine.Parse(new[] { "socks5", "--profile", profilePath }, Environment);
            Assert.True(options.UpstreamStreams);
            Assert.True(new ProfileStore(profilePath).Load().UpstreamStreams);

            // Profiles written before the option existed omit the property and keep selecting TSMS/1.
            JsonObject document = JsonNode.Parse(File.ReadAllText(profilePath))!.AsObject();
            JsonObject legacyJson = document["profile"]!.AsObject();
            Assert.True(legacyJson.Remove("upstreamStreams"));
            File.WriteAllText(profilePath, document.ToJsonString());
            Assert.False(CommandLine.Parse(new[] { "socks5", "--profile", profilePath }, Environment).UpstreamStreams);

            int relayPort = GetFreeTcpPort();
            int proxyPort = GetFreeTcpPort();
            byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
            using var relayCts = new CancellationTokenSource();
            using var proxyCts = new CancellationTokenSource();
            Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token, transport: CarrierSelectionMode.Udp));
            Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
                new IPEndPoint(IPAddress.Loopback, proxyPort), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                proxyCts.Token, carrier: CarrierSelectionMode.Udp, useUpstreamStreams: true));
            await using var echo = new EchoServer();
            try
            {
                using TcpClient client = await ConnectSocks5WithRetryAsync(proxyPort, echo.Port, proxyTask, relayTask, ct);
                NetworkStream stream = client.GetStream();
                byte[] payload = new byte[65_536];
                new Random(17).NextBytes(payload);
                await stream.WriteAsync(payload, ct);
                byte[] echoed = new byte[payload.Length];
                await stream.ReadExactlyAsync(echoed, ct);
                Assert.Equal(payload, echoed);
            }
            finally
            {
                proxyCts.Cancel();
                relayCts.Cancel();
                await ObserveStoppedAsync(proxyTask);
                await ObserveStoppedAsync(relayTask);
            }
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task RoundTripThroughRelayAsync(bool useUpstreamStreams)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken ct = timeout.Token;
        int relayPort = GetFreeTcpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token, transport: CarrierSelectionMode.Udp));
        await using var echo = new EchoServer();
        RelayStreamClient? client = null;
        try
        {
            client = await ConnectWithRetryAsync(relayTask, relayPort, psk, useUpstreamStreams, ct);
            Assert.Equal(useUpstreamStreams, client.UsesUpstreamStreams);
            if (useUpstreamStreams)
            {
                Assert.NotEqual(0UL, client.NegotiatedCapabilities & ProtocolV2.CapStream);
                Assert.Equal(0UL, client.NegotiatedCapabilities & ProtocolV2.CapTsm);
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenTcpAsync("127.0.0.1", echo.Port, ct).AsTask());
            }
            else
            {
                Assert.NotEqual(0UL, client.NegotiatedCapabilities & ProtocolV2.CapTsm);
                Assert.Equal(0UL, client.NegotiatedCapabilities & ProtocolV2.CapStream);
            }

            byte[] payload = new byte[262_144];
            new Random(42).NextBytes(payload);
            await using (Stream stream = await client.OpenStreamAsync("127.0.0.1", echo.Port, ct))
            {
                await stream.WriteAsync(payload, ct);
                if (useUpstreamStreams)
                {
                    var upstream = Assert.IsType<StreamChannelStream>(stream);
                    await upstream.CompleteWritesAsync(ct);
                }
                else
                {
                    await ((TsubasaSharp.Streams.MuxStream)stream).CompleteWritesAsync(ct);
                }
                using var collected = new MemoryStream();
                byte[] buffer = new byte[8192];
                while (true)
                {
                    int read = await stream.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    collected.Write(buffer, 0, read);
                }
                Assert.Equal(payload.Length, collected.Length);
                Assert.Equal(payload, collected.ToArray());
            }

            // A second, independent stream on the same connection proves records are not leaking between streams.
            await using (Stream second = await client.OpenStreamAsync("127.0.0.1", echo.Port, ct))
            {
                byte[] small = "upstream stream isolation check"u8.ToArray();
                await second.WriteAsync(small, ct);
                byte[] answered = new byte[small.Length];
                await second.ReadExactlyAsync(answered, ct);
                Assert.Equal(small, answered);
            }

            // The runtime's TCP connector path opens upstream streams through the same session adapter.
            if (useUpstreamStreams)
            {
                await using var connector = new RelayProxyTcpConnector(new RelayStreamClientSession(client));
                await using Stream viaConnector = await connector.OpenTcpAsync("127.0.0.1", echo.Port, ct);
                byte[] connectorPayload = "tun runtime upstream connector"u8.ToArray();
                await viaConnector.WriteAsync(connectorPayload, ct);
                byte[] connectorAnswer = new byte[connectorPayload.Length];
                await viaConnector.ReadExactlyAsync(connectorAnswer, ct);
                Assert.Equal(connectorPayload, connectorAnswer);
            }
        }
        finally
        {
            if (client is not null) await client.DisposeAsync();
            relayCts.Cancel();
            await ObserveStoppedAsync(relayTask);
        }
    }


    private static async Task<TcpClient> ConnectSocks5WithRetryAsync(int proxyPort, int targetPort, Task<int> proxyTask, Task<int> relayTask, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(32);
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (proxyTask.IsCompleted) throw new Xunit.Sdk.XunitException($"socks5 stopped before accepting connections: {await proxyTask}");
            if (relayTask.IsCompleted) throw new Xunit.Sdk.XunitException($"relay stopped before accepting connections: {await relayTask}");
            try
            {
                return await ConnectSocks5Async(proxyPort, targetPort, ct);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                lastError = ex;
                await Task.Delay(50, ct);
            }
        }
        throw new TimeoutException($"could not use the socks5 listener within 32 seconds: {lastError?.Message}");
    }

    private static async Task<TcpClient> ConnectSocks5Async(int proxyPort, int targetPort, CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, proxyPort, ct);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, ct);
            byte[] greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, ct);
            if (!greeting.AsSpan().SequenceEqual(new byte[] { 5, 0 })) throw new IOException("unexpected socks5 greeting");
            byte[] request = { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(targetPort >> 8), (byte)(targetPort & 0xFF) };
            await stream.WriteAsync(request, ct);
            byte[] reply = new byte[10];
            await stream.ReadExactlyAsync(reply, ct);
            if (reply[0] != 5 || reply[1] != 0) throw new IOException($"socks5 connect failed with reply 0x{reply[1]:x2}");
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<RelayStreamClient> ConnectWithRetryAsync(Task<int> relayTask, int relayPort, byte[] psk, bool useUpstreamStreams, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (relayTask.IsCompleted)
                throw new Xunit.Sdk.XunitException($"relay stopped before the client connected: {await relayTask}");
            try
            {
                return await RelayStreamClient.ConnectAsync(
                    new IPEndPoint(IPAddress.Loopback, relayPort),
                    psk,
                    options: new RelayStreamClientOptions
                    {
                        UseUpstreamStreams = useUpstreamStreams,
                        Carrier = CarrierSelectionMode.Udp,
                        HandshakeTimeout = TimeSpan.FromSeconds(3),
                    },
                    ct: ct);
            }
            catch (Exception ex) when (ex is TimeoutException or SocketException or IOException or InvalidOperationException)
            {
                last = ex;
                await Task.Delay(100, ct);
            }
        }
        throw new TimeoutException($"could not connect to the relay within 30 seconds: {last?.Message}");
    }

    private static async Task ObserveStoppedAsync(Task<int> task)
    {
        int code;
        try
        {
            code = await task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException("relay did not stop within 20 seconds after cancellation");
        }
        Assert.Equal(0, code);
    }

    private static int GetFreeTcpPort()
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

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        byte[] buffer = new byte[16 * 1024];
                        try
                        {
                            while (true)
                            {
                                int read = await stream.ReadAsync(buffer, _cts.Token);
                                if (read == 0) break;
                                await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token);
                            }
                            client.Client.Shutdown(SocketShutdown.Send);
                        }
                        catch (Exception)
                        {
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch (Exception) { }
            _cts.Dispose();
        }
    }
}

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;
using TsubasaSharp.Share;

namespace TsubasaSharp.Protocol.Tests;

public sealed class ServerConfigTransportOptionTests
{
    private const string SamplePassword = "server-config-options-password-0123456789";

    [Theory]
    [InlineData("off", PostQuantumPolicy.Disabled)]
    [InlineData("auto", PostQuantumPolicy.Opportunistic)]
    [InlineData("require", PostQuantumPolicy.Required)]
    public void PostQuantum_RoundTripsThroughStrictConfig(string text, PostQuantumPolicy expected)
    {
        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "server.json");
        ServerConfigFile.Create(CreateProfile(), new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Udp, postQuantum: expected)
            .Save(path, overwrite: false);

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            if (text == "auto")
                Assert.False(document.RootElement.TryGetProperty("postQuantum", out _));
            else
                Assert.Equal(text, document.RootElement.GetProperty("postQuantum").GetString());
        }
        ServerConfigFile loaded = ServerConfigFile.Load(path);
        Assert.Equal(expected, loaded.PostQuantum);
        Assert.Null(loaded.LookSite);
        Assert.Null(loaded.LookShapePath);
    }

    [Fact]
    public void DefaultConfig_OmitsNewOptionalFields_AndLoadsLegacyDefaults()
    {
        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "server.json");
        ServerConfigFile.Create(CreateProfile(), new IPEndPoint(IPAddress.Loopback, 43000)).Save(path, overwrite: false);

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            Assert.False(document.RootElement.TryGetProperty("postQuantum", out _));
            Assert.False(document.RootElement.TryGetProperty("lookSite", out _));
            Assert.False(document.RootElement.TryGetProperty("lookShapePath", out _));
        }
        ServerConfigFile loaded = ServerConfigFile.Load(path);
        Assert.Equal(PostQuantumPolicy.Opportunistic, loaded.PostQuantum);
        Assert.Null(loaded.LookSite);
        Assert.Null(loaded.LookShapePath);
    }

    [Fact]
    public void QuicLook_RoundTripsThroughStrictConfig()
    {
        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "server.json");
        string shapePath = Path.Combine(directory.Path, "shape.json");
        var lookSite = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 4443);
        ServerConfigFile.Create(CreateProfile(), new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Auto,
            postQuantum: PostQuantumPolicy.Required, lookSite: lookSite, lookShapePath: shapePath).Save(path, overwrite: false);

        using (JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            Assert.Equal("auto", document.RootElement.GetProperty("transport").GetString());
            Assert.Equal("require", document.RootElement.GetProperty("postQuantum").GetString());
            Assert.Equal("127.0.0.1:4443", document.RootElement.GetProperty("lookSite").GetString());
            Assert.Equal(shapePath, document.RootElement.GetProperty("lookShapePath").GetString());
        }
        ServerConfigFile loaded = ServerConfigFile.Load(path);
        Assert.Equal(CarrierSelectionMode.Auto, loaded.Transport);
        Assert.Equal(PostQuantumPolicy.Required, loaded.PostQuantum);
        Assert.Equal(lookSite, loaded.LookSite);
        Assert.Equal(shapePath, loaded.LookShapePath);
    }

    [Fact]
    public void InvalidPostQuantumAndLookOptions_AreRejectedAsInvalidConfig()
    {
        (string Name, Action<JsonObject> Mutate, string Expected)[] cases =
        [
            ("postQuantum token", json => json["postQuantum"] = "always", "postQuantum must be off, auto or require."),
            ("postQuantum type", json => json["postQuantum"] = 1, "postQuantum must be a string."),
            ("lookSite shape", json => json["lookSite"] = "not-a-host-port", "lookSite must be HOST:PORT."),
            ("lookSite port", json => json["lookSite"] = "127.0.0.1:0", "lookSite port must be in 1..65535."),
            ("lookSite any host", json => json["lookSite"] = "*:443", "lookSite host must be"),
            ("lookSite obfs", json => { json["lookSite"] = "127.0.0.1:4443"; json["obfsPrefix"] = "tls"; }, "cannot be combined with obfsPrefix"),
            ("lookSite fake-tcp", json => { json["lookSite"] = "127.0.0.1:4443"; json["transport"] = "fake-tcp"; }, "only available on the UDP carrier"),
            ("lookShapePath without lookSite", json => json["lookShapePath"] = "shape.json", "lookShapePath requires lookSite"),
            ("lookShapePath blank", json => { json["lookSite"] = "127.0.0.1:4443"; json["lookShapePath"] = " "; }, "non-empty file path"),
            ("lookShapePath type", json => { json["lookSite"] = "127.0.0.1:4443"; json["lookShapePath"] = 7; }, "lookShapePath must be a string."),
        ];
        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "server.json");
        ServerConfigFile.Create(CreateProfile(), new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Udp).Save(path, overwrite: false);
        string baseConfig = File.ReadAllText(path);
        foreach ((string name, Action<JsonObject> mutate, string expected) in cases)
        {
            JsonObject json = JsonNode.Parse(baseConfig)!.AsObject();
            mutate(json);
            File.WriteAllText(path, json.ToJsonString());

            CliOperationException ex = Assert.Throws<CliOperationException>(() => ServerConfigFile.Load(path));

            Assert.Equal("E_SERVER_CONFIG_INVALID", ex.Code);
            Assert.Contains(expected, ex.Message);
            Assert.DoesNotContain(SamplePassword, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Create_RejectsLookConflictsWithoutEchoingPassword()
    {
        ShareProfile profile = CreateProfile();
        var lookSite = new IPEndPoint(IPAddress.Loopback, 4443);
        CliOperationException obfs = Assert.Throws<CliOperationException>(() => ServerConfigFile.Create(CreateProfile(ObfsPrefix.Tls), new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Udp, lookSite: lookSite));
        Assert.Equal("E_SERVER_CONFIG_INVALID", obfs.Code);
        Assert.DoesNotContain(SamplePassword, obfs.Message, StringComparison.Ordinal);

        CliOperationException fake = Assert.Throws<CliOperationException>(() => ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.FakeTcp, lookSite: lookSite));
        Assert.Equal("E_SERVER_CONFIG_INVALID", fake.Code);

        CliOperationException shape = Assert.Throws<CliOperationException>(() => ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.Udp, lookShapePath: "shape.json"));
        Assert.Contains("requires lookSite", shape.Message);
    }

    [Fact]
    public async Task ServeCommand_AppliesPostQuantumFromConfig()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken ct = timeout.Token;
        using var directory = new TempDirectory();
        int relayPort = GetFreeUdpPort();
        var relayEndPoint = new IPEndPoint(IPAddress.Loopback, relayPort);
        string configPath = Path.Combine(directory.Path, "server.json");
        string statePath = Path.Combine(directory.Path, "state.json");
        ServerConfigFile.Create(CreateProfile(), relayEndPoint, CarrierSelectionMode.Udp, postQuantum: PostQuantumPolicy.Required).Save(configPath, overwrite: false);

        using var serveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> serveTask = Task.Run(() => ServeCommand.RunRelayAsync(new ServeOptions(configPath, statePath), serveCts.Token, () => running.TrySetResult()), ct);
        try
        {
            await running.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
            try
            {
                await Assert.ThrowsAnyAsync<Exception>(async () =>
                {
                    await using RelayStreamClient rejected = await RelayStreamClient.ConnectAsync(relayEndPoint, psk, obfs: null,
                        new RelayStreamClientOptions
                        {
                            Carrier = CarrierSelectionMode.Udp, PostQuantum = PostQuantumPolicy.Disabled,
                            HandshakeTimeout = TimeSpan.FromSeconds(3), HandshakeMaxTimeout = TimeSpan.FromSeconds(1),
                        }, ct);
                });
                await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relayEndPoint, psk, obfs: null,
                    new RelayStreamClientOptions
                    {
                        Carrier = CarrierSelectionMode.Udp, PostQuantum = PostQuantumPolicy.Required,
                        HandshakeTimeout = TimeSpan.FromSeconds(10),
                    }, ct);
                Assert.False(client.UsesUpstreamStreams);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(psk);
            }
        }
        finally
        {
            serveCts.Cancel();
            int code = await serveTask.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
            Assert.Equal(0, code);
        }
    }

    [Fact]
    public async Task ServeCommand_AppliesQuicLookAndShapeFromConfig()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken ct = timeout.Token;
        using var directory = new TempDirectory();
        string shapePath = Path.Combine(directory.Path, "shape.json");
        File.WriteAllText(shapePath, ShapeJson());
        using var site = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        site.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var lookSite = (IPEndPoint)site.LocalEndPoint!;
        int relayPort = GetFreeUdpPort();
        var relayEndPoint = new IPEndPoint(IPAddress.Loopback, relayPort);
        string configPath = Path.Combine(directory.Path, "server.json");
        string statePath = Path.Combine(directory.Path, "state.json");
        ServerConfigFile.Create(CreateProfile(), relayEndPoint, CarrierSelectionMode.Auto, lookSite: lookSite, lookShapePath: shapePath).Save(configPath, overwrite: false);

        using var serveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> serveTask = Task.Run(() => ServeCommand.RunRelayAsync(new ServeOptions(configPath, statePath), serveCts.Token, () => running.TrySetResult()), ct);
        try
        {
            await running.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
            try
            {
                await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relayEndPoint, psk, obfs: null,
                    new RelayStreamClientOptions
                    {
                        Carrier = CarrierSelectionMode.Udp, LookName = "www.example.test", HandshakeTimeout = TimeSpan.FromSeconds(10),
                    }, ct);
                Assert.False(client.UsesUpstreamStreams);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(psk);
            }
        }
        finally
        {
            serveCts.Cancel();
            int code = await serveTask.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
            Assert.Equal(0, code);
        }
    }

    private static ShareProfile CreateProfile(ObfsPrefix obfs = ObfsPrefix.Off) => new()
    {
        Name = "config-options-server",
        ServerHost = "127.0.0.1",
        ServerPort = 43000,
        FecGeneration = 16,
        FecRepairs = 0,
        Harq = false,
        Reorder = false,
        ObfsPrefix = obfs,
        Password = SamplePassword,
    };

    private static string ShapeJson() =>
        """
        {
          "schemaVersion": 1,
          "siteHost": "www.example.test",
          "sitePort": 443,
          "sni": "www.example.test",
          "observedAt": "2026-12-24T00:00:00Z",
          "source": "test-calibration",
          "samples": [
            {
              "datagrams": [
                { "bytes": 1250, "packets": [ { "class": "initial", "size": 1250, "acknowledges": true, "crypto": [ { "offset": 0, "length": 0 } ] } ] },
                { "bytes": 1250, "packets": [ { "class": "handshake", "size": 1250 } ] },
                { "bytes": 1250, "packets": [ { "class": "handshake", "size": 1250 } ] }
              ]
            }
          ]
        }
        """;

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tsubasa-server-config-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Share;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliRelayCarrierTests
{
    private const string SamplePassword = "carrier-test-password-0123456789abcdef";

    [Theory]
    [InlineData("auto", CarrierSelectionMode.Auto)]
    [InlineData("udp", CarrierSelectionMode.Udp)]
    [InlineData("fake-tcp", CarrierSelectionMode.FakeTcp)]
    public void Parse_RelayAndSocks5_SelectCarrier(string text, CarrierSelectionMode expected)
    {
        RunOptions relay = CommandLine.Parse(new[] { "relay", "--listen", "127.0.0.1:42000", "--password", SamplePassword, "--carrier", text }, _ => null);
        Assert.Equal(expected, relay.Carrier);

        RunOptions socks5 = CommandLine.Parse(new[] { "socks5", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:42000", "--password", SamplePassword, "--carrier=" + text }, _ => null);
        Assert.Equal(expected, socks5.Carrier);
    }

    [Fact]
    public void Parse_CarrierDefaultsToAutoAndDoesNotApplyToDirectTunnelCommands()
    {
        RunOptions relay = CommandLine.Parse(new[] { "relay", "--listen", "127.0.0.1:42000", "--password", SamplePassword }, _ => null);
        Assert.Equal(CarrierSelectionMode.Auto, relay.Carrier);

        RunOptions socks5 = CommandLine.Parse(new[] { "socks5", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:42000", "--password", SamplePassword }, _ => null);
        Assert.Equal(CarrierSelectionMode.Auto, socks5.Carrier);

        CommandLineException client = Assert.Throws<CommandLineException>(() => CommandLine.Parse(
            new[] { "client", "--listen", "127.0.0.1:42000", "--server", "127.0.0.1:42001", "--password", SamplePassword, "--carrier", "udp" }, _ => null));
        Assert.Contains("UDP-only", client.Message);

        CommandLineException server = Assert.Throws<CommandLineException>(() => CommandLine.Parse(
            new[] { "server", "--listen", "127.0.0.1:42000", "--upstream", "127.0.0.1:42001", "--password", SamplePassword, "--carrier", "udp" }, _ => null));
        Assert.Contains("UDP-only", server.Message);
    }

    [Theory]
    [InlineData("sctp")]
    [InlineData("")]
    public void Parse_InvalidCarrier_IsRejectedWithoutEchoingUnrelatedSecrets(string value)
    {
        CommandLineException ex = Assert.Throws<CommandLineException>(() => CommandLine.Parse(
            new[] { "relay", "--listen", "127.0.0.1:42000", "--password", SamplePassword, "--carrier", value }, _ => null));

        Assert.Contains("--carrier: expected udp, fake-tcp or auto", ex.Message);
        Assert.DoesNotContain(SamplePassword, ex.Message);
    }

    [Fact]
    public void Parse_ProfileCarrierIsUsedBySocks5AndCanBeOverridden()
    {
        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "profile.json");
        const string environmentName = "TSUBASA_CARRIER_TEST_PASSWORD";
        var profile = new ClientProfile
        {
            Name = "carrier-profile",
            ServerHost = "127.0.0.1",
            ServerPort = 42000,
            PasswordEnvironmentVariable = environmentName,
            FecGeneration = 16,
            FecRepairs = 0,
            Harq = false,
            Reorder = false,
            ObfsPrefix = ObfsPrefix.Off,
            Carrier = CarrierSelectionMode.FakeTcp,
        };
        new ProfileStore(path).Save(profile);
        string? Environment(string name) => name == environmentName ? SamplePassword : null;

        RunOptions fromProfile = CommandLine.Parse(new[] { "socks5", "--profile", path }, Environment);
        Assert.Equal(CarrierSelectionMode.FakeTcp, fromProfile.Carrier);

        RunOptions overridden = CommandLine.Parse(new[] { "socks5", "--profile", path, "--carrier", "udp" }, Environment);
        Assert.Equal(CarrierSelectionMode.Udp, overridden.Carrier);
    }

    [Fact]
    public void ServerConfig_TransportRoundTripsAndLegacyConfigDefaultsToAuto()
    {
        using var directory = new TempDirectory();
        ShareProfile profile = CreateServerProfile();
        foreach (CarrierSelectionMode transport in new[] { CarrierSelectionMode.Auto, CarrierSelectionMode.Udp, CarrierSelectionMode.FakeTcp })
        {
            string path = Path.Combine(directory.Path, $"server-{transport}.json");
            ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), transport).Save(path, overwrite: false);

            ServerConfigFile loaded = ServerConfigFile.Load(path);
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.Equal(ServerConfigFile.TransportToText(transport), document.RootElement.GetProperty("transport").GetString());
            Assert.Equal(transport, loaded.Transport);
            Assert.Equal(transport, loaded.Profile.Carrier);
        }

        string legacyPath = Path.Combine(directory.Path, "server-legacy.json");
        ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.FakeTcp).Save(legacyPath, overwrite: false);
        JsonObject legacyJson = JsonNode.Parse(File.ReadAllText(legacyPath))!.AsObject();
        legacyJson.Remove("transport");
        File.WriteAllText(legacyPath, legacyJson.ToJsonString());

        ServerConfigFile legacy = ServerConfigFile.Load(legacyPath);
        Assert.Equal(CarrierSelectionMode.Auto, legacy.Transport);
        Assert.Equal(CarrierSelectionMode.Auto, legacy.Profile.Carrier);
    }

    [Theory]
    [InlineData("tcp")]
    [InlineData("Fake-Tcp")]
    [InlineData("")]
    public void ServerConfig_InvalidTransport_IsRejectedAsInvalidConfig(string value)
    {
        using var directory = new TempDirectory();
        string path = Path.Combine(directory.Path, "server.json");
        ServerConfigFile.Create(CreateServerProfile(), new IPEndPoint(IPAddress.Loopback, 43000), CarrierSelectionMode.FakeTcp).Save(path, overwrite: false);
        JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["transport"] = value;
        File.WriteAllText(path, json.ToJsonString());

        CliOperationException ex = Assert.Throws<CliOperationException>(() => ServerConfigFile.Load(path));

        Assert.Equal("E_SERVER_CONFIG_INVALID", ex.Code);
        Assert.Equal("transport must be udp, fake-tcp or auto.", ex.Message);
    }

    [Fact]
    public async Task SetupServer_Transport_IsWrittenToConfigShareUriAndOutput()
    {
        using var directory = new TempDirectory();
        int port = GetFreeTcpPort();
        string configPath = Path.Combine(directory.Path, "server.json");
        string uriPath = Path.Combine(directory.Path, "share.txt");

        CliResult result = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"127.0.0.1:{port}",
            "--name", "carrier-setup", "--config", configPath, "--uri-file", uriPath, "--transport", "fake-tcp", "--json",
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        using JsonDocument output = JsonDocument.Parse(result.Stdout);
        Assert.Equal("fake-tcp", output.RootElement.GetProperty("transport").GetString());
        Assert.DoesNotContain(SamplePassword, result.Stdout, StringComparison.Ordinal);
        ServerConfigFile config = ServerConfigFile.Load(configPath);
        Assert.Equal(CarrierSelectionMode.FakeTcp, config.Transport);
        Assert.Equal(CarrierSelectionMode.FakeTcp, config.Profile.Carrier);
        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        Assert.Equal(CarrierSelectionMode.FakeTcp, imported.Profile!.Carrier);

        string badConfig = Path.Combine(directory.Path, "bad.json");
        CliResult bad = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", badConfig, "--transport", "tcp",
        });
        Assert.Equal(2, bad.ExitCode);
        Assert.Contains("--transport: expected udp, fake-tcp or auto", bad.Stderr);
        Assert.False(File.Exists(badConfig));
    }

    [Theory]
    [InlineData(CarrierSelectionMode.Udp, CarrierSelectionMode.Udp)]
    [InlineData(CarrierSelectionMode.Udp, CarrierSelectionMode.Auto)]
    [InlineData(CarrierSelectionMode.Auto, CarrierSelectionMode.Udp)]
    [InlineData(CarrierSelectionMode.Auto, CarrierSelectionMode.Auto)]
    public async Task RelayAndSocks5_RoundTripStreamOverUdpAndAuto(CarrierSelectionMode serverTransport, CarrierSelectionMode clientCarrier)
    {
        await RoundTripThroughRelayAsync(serverTransport, clientCarrier);
    }

    [Fact]
    public async Task ExplicitFakeTcp_WhenUnsupported_FailsClearlyAndDoesNotStart()
    {
        FakeTcpCapability capability = FakeTcpCapabilities.Probe();
        if (capability.Supported) return;

        int relayPort = GetFreeTcpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        CliOperationException relayError = await Assert.ThrowsAsync<CliOperationException>(() =>
            StreamRelayRuntime.RunRelayAsync(new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.FakeTcp));
        Assert.Equal("E_TRANSPORT_UNSUPPORTED", relayError.Code);
        Assert.Contains("fake-TCP", relayError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(capability.Detail, relayError.Message, StringComparison.Ordinal);

        async Task ConnectExplicitFakeTcpAsync()
        {
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                options: new RelayStreamClientOptions { Carrier = CarrierSelectionMode.FakeTcp }, ct: cts.Token);
        }
        PlatformNotSupportedException clientError = await Assert.ThrowsAsync<PlatformNotSupportedException>(ConnectExplicitFakeTcpAsync);
        Assert.Contains("fake-TCP carrier is unavailable", clientError.Message);
        Assert.Contains(capability.Detail, clientError.Message, StringComparison.Ordinal);

        CliResult relay = await RunCliAsync(new[] { "relay", "--listen", $"127.0.0.1:{relayPort}", "--password", SamplePassword, "--carrier", "fake-tcp" });
        Assert.Equal(1, relay.ExitCode);
        Assert.Equal(string.Empty, relay.Stdout);
        Assert.Contains("E_TRANSPORT_UNSUPPORTED", relay.Stderr);
        Assert.DoesNotContain(SamplePassword, relay.Stderr);

        CliResult socks5 = await RunCliAsync(new[] { "socks5", "--listen", "127.0.0.1:0", "--server", $"127.0.0.1:{relayPort}", "--password", SamplePassword, "--carrier", "fake-tcp" });
        Assert.Equal(1, socks5.ExitCode);
        Assert.Equal(string.Empty, socks5.Stdout);
        Assert.Contains("E_TRANSPORT_UNSUPPORTED", socks5.Stderr);
        Assert.DoesNotContain(SamplePassword, socks5.Stderr);
    }

    [Fact]
    public async Task ExplicitFakeTcp_WhenSupported_RoundTripsThroughRelayAndSocks5()
    {
        if (!FakeTcpCapabilities.Probe().Supported) return;

        await RoundTripThroughRelayAsync(CarrierSelectionMode.FakeTcp, CarrierSelectionMode.FakeTcp);
    }

    [Fact]
    public async Task AutoClient_WhenUdpUnavailable_FallsBackToFakeTcp()
    {
        if (!FakeTcpCapabilities.Probe().Supported) return;

        await RoundTripThroughRelayAsync(CarrierSelectionMode.FakeTcp, CarrierSelectionMode.Auto);
    }

    private static ShareProfile CreateServerProfile() => new()
    {
        Name = "carrier-server",
        ServerHost = "127.0.0.1",
        ServerPort = 43000,
        FecGeneration = 16,
        FecRepairs = 0,
        Harq = false,
        Reorder = false,
        ObfsPrefix = ObfsPrefix.Off,
        Password = SharePassword.Generate(32),
    };

    private static async Task RoundTripThroughRelayAsync(CarrierSelectionMode serverTransport, CarrierSelectionMode clientCarrier)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        CancellationToken ct = timeout.Token;
        int relayPort = GetFreeTcpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token, transport: serverTransport));
        await using var echo = new EchoServer();
        int proxyPort = GetFreeTcpPort();
        using var proxyCts = new CancellationTokenSource();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, proxyPort), new IPEndPoint(IPAddress.Loopback, relayPort), psk, proxyCts.Token, carrier: clientCarrier));
        try
        {
            using TcpClient client = await ConnectSocks5WithRetryAsync(proxyPort, echo.Port, proxyTask, relayTask, ct);
            NetworkStream stream = client.GetStream();
            byte[] payload = new byte[8192];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 31) + 7);
            await stream.WriteAsync(payload, ct);
            byte[] echoed = new byte[payload.Length];
            await stream.ReadExactlyAsync(echoed, ct);
            Assert.Equal(payload, echoed);
        }
        finally
        {
            proxyCts.Cancel();
            relayCts.Cancel();
            await ObserveStoppedAsync(proxyTask, "socks5");
            await ObserveStoppedAsync(relayTask, "relay");
        }
    }

    private static async Task ObserveStoppedAsync(Task<int> task, string name)
    {
        int code;
        try
        {
            code = await task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException($"{name} did not stop within 20 seconds after cancellation");
        }
        Assert.Equal(0, code);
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

    private static int GetFreeTcpPort()
    {
        // Relay ports need both TCP and UDP. On Windows a TCP-only probe can land inside a
        // reserved/excluded UDP port range, which later fails UDP bind with AccessDenied.
        for (int attempt = 0; attempt < 64; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException)
            {
                // Try another ephemeral TCP port.
            }
            finally
            {
                listener.Stop();
            }
        }
        throw new InvalidOperationException("Could not find a loopback port free for both TCP and UDP.");
    }

    private static async Task<CliResult> RunCliAsync(string[] args)
    {
        using Process process = Process.Start(CreateCliStartInfo(args)) ?? throw new InvalidOperationException("failed to spawn CLI");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException($"CLI did not exit within 45 seconds: {string.Join(' ', args)}");
        }
        return new CliResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static ProcessStartInfo CreateCliStartInfo(string[] args)
    {
        string cliPath = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");
        if (!File.Exists(cliPath)) throw new InvalidOperationException($"CLI host not found next to the test assembly: {cliPath}");
        var info = new ProcessStartInfo(cliPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        info.Environment.Remove("TSUBASA_PASSWORD");
        if (!info.Environment.TryGetValue("DOTNET_ROOT", out string? dotnetRoot) || string.IsNullOrEmpty(dotnetRoot))
        {
            string? discovered = FindDotnetRoot();
            if (discovered is not null) info.Environment["DOTNET_ROOT"] = discovered;
        }
        return info;
    }

    private static string? FindDotnetRoot()
    {
        string hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        string? hostDirectory = string.IsNullOrEmpty(hostPath) ? null : Path.GetDirectoryName(hostPath);
        if (hostDirectory is not null && File.Exists(Path.Combine(hostDirectory, hostName))) return hostDirectory;

        string? processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        if (processDirectory is not null && File.Exists(Path.Combine(processDirectory, hostName))) return processDirectory;

        string userDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return File.Exists(Path.Combine(userDirectory, hostName)) ? userDirectory : null;
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = Directory.CreateTempSubdirectory("tsubasa-carrier-tests-").FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public EchoServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    if (_cts.IsCancellationRequested) break;
                    continue;
                }
                _ = Task.Run(() => EchoAsync(client));
            }
        }

        private async Task EchoAsync(TcpClient client)
        {
            CancellationToken token = _cts.Token;
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    byte[] buffer = new byte[8192];
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                        if (read == 0) return;
                        await stream.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
            _cts.Dispose();
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using static TsubasaSharp.Client.Core.Tests.ClientSessionTestKit;

namespace TsubasaSharp.Client.Core.Tests;

/// <summary>
/// Opt-in gate for the real-CLI loopback session tests. Without <c>TSUBASA_CLI_E2E=1</c> the
/// tests are reported as skipped instead of silently passing.
/// </summary>
public sealed class ClientCliE2EFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "TSUBASA_CLI_E2E";

    public ClientCliE2EFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal))
        {
            Skip = "Opt in with TSUBASA_CLI_E2E=1; these tests start the built CLI and a loopback relay.";
        }
    }
}

public sealed class ClientSessionControllerE2ETests
{
    [ClientCliE2EFact]
    public async Task StartReadyStatsStop_WorksAgainstRealCli()
    {
        using var temp = new TempTestDirectory();
        string fixturePassword = "e2e-synthetic-fixture-value";
        string envVariable = "TSUBASA_E2E_PASSWORD_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        Process? relay = null;
        try
        {
            ClientProfile profile = MakeProfile("e2e-profile") with { PasswordEnvironmentVariable = envVariable };
            // Pick the CLI built alongside this test configuration (bin/<Configuration>/net11.0)
            // instead of a possibly stale output of the other configuration. TSUBASA_CLI_PATH
            // still wins when set. The generic locator precedence is covered by locator tests.
            ClientCliExecutable cli = ClientCliLocator.Locate(new ClientCliSearchContext
            {
                EnvironmentCliPath = Environment.GetEnvironmentVariable(ClientCliLocator.EnvironmentVariable),
                BaseDirectory = FindBuiltCliDirectory(),
            });
            Assert.True(File.Exists(cli.ResolvedPath), "The located CLI path does not exist.");

            // The real socks5 command emits ready only after it has completed the relay
            // handshake and started its listener, so run its relay peer on loopback.
            int relayPort = GetFreeUdpPort();
            relay = StartRelay(cli, relayPort, fixturePassword, out Task<string[]> relayReady, out ConcurrentQueue<string> relayLog);
            string[] relayLines;
            try
            {
                relayLines = await relayReady.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException(
                    "The loopback relay did not become ready: " + string.Join(" | ", relayLog));
            }

            Assert.False(relay.HasExited, "The loopback relay exited early: " + string.Join(" | ", relayLines));
            profile = profile with { ServerHost = "127.0.0.1", ServerPort = relayPort };

            string sessionsRoot = SessionsRoot(temp);
            var options = new ClientSessionOptions
            {
                EngineHost = ProcessClientEngineHost.Instance,
                CliPath = cli.ResolvedPath,
                TempDirectoryRoot = sessionsRoot,
                ReadyTimeout = TimeSpan.FromSeconds(20),
                StopTimeout = TimeSpan.FromSeconds(3),
                // The secret lives only in memory; the unique environment variable is not set
                // in this test process, so the CLI can only receive it through the engine child.
                PasswordProvider = _ => fixturePassword,
            };
            await using var controller = new ClientSessionController(options);

            ClientSessionSnapshot connected = await controller.StartAsync(profile);

            Assert.True(
                connected.State == ClientConnectionState.Connected,
                $"The real CLI session did not connect: state={connected.State}, error={connected.ErrorMessage}, logs={string.Join(" | ", controller.Logs.Select(entry => entry.Message))}");
            Assert.Equal(profile, connected.Profile);
            Assert.Equal("127.0.0.1", connected.ProxyHost);
            Assert.NotNull(connected.ProxyPort);
            int port = connected.ProxyPort.Value;
            Assert.InRange(port, 1, 65535);
            Assert.NotNull(connected.ConnectedSince);
            Assert.Null(connected.ErrorMessage);

            using (var socket = new TcpClient())
            {
                await socket.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(socket.Connected);
            }

            await WaitUntilAsync(
                () => controller.Snapshot.LastStatsAt is not null,
                "No stats event arrived from the real CLI.",
                timeoutMs: 10000);
            Assert.Equal(ClientConnectionState.Connected, controller.Snapshot.State);
            Assert.Contains(
                controller.Logs,
                entry => entry.Message.Contains("Engine ready at 127.0.0.1:" + port, StringComparison.Ordinal));

            ClientSessionSnapshot stopped = await controller.StopAsync();

            Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
            Assert.Null(stopped.ProxyHost);
            Assert.Null(stopped.ProxyPort);
            Assert.Equal(0L, stopped.ActiveConnections);
            Assert.Empty(Directory.GetDirectories(sessionsRoot));

            using var probe = new TcpClient();
            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await probe.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            if (relay is not null)
            {
                try
                {
                    if (!relay.HasExited)
                    {
                        relay.Kill(entireProcessTree: true);
                        await relay.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                catch (Exception ex) when (
                    ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
                {
                }

                relay.Dispose();
            }
        }
    }

    private static Process StartRelay(
        ClientCliExecutable cli,
        int relayPort,
        string fixturePassword,
        out Task<string[]> ready,
        out ConcurrentQueue<string> log)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = cli.FileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in cli.LeadingArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add("relay");
        startInfo.ArgumentList.Add("--listen");
        startInfo.ArgumentList.Add("127.0.0.1:" + relayPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.Environment["TSUBASA_PASSWORD"] = fixturePassword;

        Process relay = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the loopback relay.");
        var lines = new ConcurrentQueue<string>();
        var readySource = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        relay.OutputDataReceived += (_, _) => { };
        relay.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is null)
            {
                return;
            }

            lines.Enqueue(eventArgs.Data);
            if (eventArgs.Data.Contains("relay: ready listen=", StringComparison.Ordinal))
            {
                readySource.TrySetResult(lines.ToArray());
            }
        };
        relay.EnableRaisingEvents = true;
        relay.Exited += (_, _) => readySource.TrySetResult(lines.ToArray());
        relay.BeginOutputReadLine();
        relay.BeginErrorReadLine();
        if (relay.HasExited)
        {
            readySource.TrySetResult(lines.ToArray());
        }

        log = lines;
        ready = readySource.Task;
        return relay;
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private static string FindBuiltCliDirectory()
    {
        string testOutput = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string configuration = Path.GetFileName(Path.GetDirectoryName(testOutput)) ?? string.Empty;
        for (string? directory = testOutput; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            string candidate = Path.Combine(directory, "src", "TsubasaSharp.Cli", "bin", configuration, "net11.0");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            $"No src/TsubasaSharp.Cli/bin/{configuration}/net11.0 build output was found above the test output directory.");
    }
}

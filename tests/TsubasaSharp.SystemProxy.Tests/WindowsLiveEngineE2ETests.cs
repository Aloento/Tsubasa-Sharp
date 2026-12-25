using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.SystemProxy.Tests;

/// <summary>
/// Opt-in real end-to-end gate: WinINet follows the system proxy to the real mixed CLI listener,
/// which carries an HTTP request inside an authenticated relay stream to a loopback HTTP target.
/// Needs network permission to change the current user's proxy settings; never runs by default.
/// </summary>
public sealed class WindowsLiveEngineE2ETests
{
    [WindowsLiveFact]
    public async Task Live_WinInetHttpRequest_TravelsThroughCliEngineAndRelay_ThenRestoresProxy()
    {
        if (!OperatingSystem.IsWindows()) return;
        string expectedBody = "TSUBASA-ENGINE-E2E-" + Guid.NewGuid().ToString("N");
        await using LiveLoopbackHttpTarget target = new(expectedBody);
        string root = Path.Combine(Path.GetTempPath(), "tsubasa-sharp-live-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process? relay = null;
        Process? engine = null;
        string ledger = Path.Combine(root, "ledger");
        using SystemProxyManager manager = new(ledger);
        using SystemProxyManager next = new(ledger);
        WindowsSystemProxyBackend backend = new();
        var original = backend.CaptureOriginal().Windows!;
        try
        {
            ClientCliExecutable cli = ClientCliLocator.Locate(new ClientCliSearchContext { BaseDirectory = AppContext.BaseDirectory });
            Assert.True(File.Exists(cli.ResolvedPath), "The built CLI was not found at " + cli.ResolvedPath);
            const string fixtureValue = "live-engine-e2e-sample-material-9c41";
            int relayPort = GetFreeUdpPort();
            relay = StartCli(cli, ["relay", "--listen", "127.0.0.1:" + relayPort.ToString(CultureInfo.InvariantCulture)], fixtureValue, redirectStdout: false);
            var relayLogs = new ConcurrentQueue<string>();
            var relayReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            relay.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                relayLogs.Enqueue(e.Data);
                if (e.Data.Contains("relay: ready listen=", StringComparison.Ordinal)) relayReady.TrySetResult();
            };
            relay.BeginErrorReadLine();
            using (var relayTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                try { await relayReady.Task.WaitAsync(relayTimeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("The real relay did not become ready: " + string.Join(" | ", relayLogs));
                }
            }
            Assert.False(relay.HasExited, "The relay exited early: " + string.Join(" | ", relayLogs));

            ClientProfile profile = ClientProfile.Basic with { Name = "live-e2e", ServerHost = "127.0.0.1", ServerPort = relayPort };
            string profilePath = Path.Combine(root, "profile.json");
            new ProfileStore(profilePath).Save(profile);
            engine = StartCli(cli, ["socks5", "--profile", profilePath, "--listen", "127.0.0.1:0", "--control"], fixtureValue, redirectStdout: true);
            var engineLogs = new ConcurrentQueue<string>();
            var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stats = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readySeen = 0;
            engine.ErrorDataReceived += (_, e) => { if (e.Data is not null) engineLogs.Enqueue(e.Data); };
            engine.OutputDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                try
                {
                    using JsonDocument document = JsonDocument.Parse(e.Data);
                    JsonElement rootElement = document.RootElement;
                    string? kind = rootElement.TryGetProperty("event", out JsonElement eventName) ? eventName.GetString() : null;
                    if (kind == "ready" && rootElement.TryGetProperty("listen", out JsonElement listen) &&
                        IPEndPoint.TryParse(listen.GetString() ?? string.Empty, out IPEndPoint? parsed) && parsed is not null)
                    {
                        Interlocked.Exchange(ref readySeen, 1);
                        ready.TrySetResult(parsed.Port);
                    }
                    else if (kind == "stats" && readySeen == 1 &&
                        rootElement.TryGetProperty("totalConnections", out JsonElement connections) &&
                        connections.GetInt64() >= 1 &&
                        rootElement.TryGetProperty("bytesDown", out JsonElement bytesDown) && bytesDown.GetInt64() > 0)
                    {
                        stats.TrySetResult();
                    }
                }
                catch (JsonException)
                {
                }
            };
            engine.BeginOutputReadLine();
            engine.BeginErrorReadLine();
            int enginePort;
            using (var readyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                try { enginePort = await ready.Task.WaitAsync(readyTimeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("The real engine did not become ready. stderr: " + string.Join(" | ", engineLogs));
                }
            }
            Assert.False(engine.HasExited, "The engine exited early: " + string.Join(" | ", engineLogs));

            // This public wildcard-DNS alias resolves to 127.0.0.1 on the relay, but unlike
            // localhost/127.* it is not covered by the Windows bypass list, so WinINet must proxy it.
            string url = "http://lvh.me:" + target.Port.ToString(CultureInfo.InvariantCulture) + "/probe";
            string script = string.Join('\n', ProbeScript(url));
            string scriptPath = Path.Combine(root, "wininet-engine-probe.ps1");
            await File.WriteAllTextAsync(scriptPath, script, Encoding.ASCII);

            var applied = await manager.EnableAsync(SystemProxyEndpoint.Loopback(enginePort));
            Assert.True(applied.Enabled);
            Assert.Equal(SystemProxyRole.Http | SystemProxyRole.Https, applied.SupportedRoles);

            var probe = await RunProbeAsync(scriptPath, root, 30000);
            Assert.True(probe.ExitCode == 0, "PowerShell exit " + probe.ExitCode + "\nstdout:\n" + probe.Out + "\nstderr:\n" + probe.Err + "\nengine:\n" + string.Join(" | ", engineLogs) + "\nrelay:\n" + string.Join(" | ", relayLogs));
            Dictionary<string, string> fields = ParseFields(probe.Out);
            Assert.Equal("False", fields["BYPASS"]);
            Assert.Equal("http://127.0.0.1:" + enginePort.ToString(CultureInfo.InvariantCulture) + "/", fields["PROXY"]);
            Assert.Equal(expectedBody, fields["BODY"]);
            Assert.Contains("/probe", target.RequestTargets);
            using (var statsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                try { await stats.Task.WaitAsync(statsTimeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("The CLI control stream reported no counted relayed bytes; stderr: " + string.Join(" | ", engineLogs));
                }
            }

            manager.Dispose();
            Assert.Null(manager.Current.LastError);
            Assert.Equal(original, backend.CaptureOriginal().Windows);
            Assert.False(manager.LedgerStore.Exists);
        }
        finally
        {
            try { await next.RecoverIfNeededAsync().ConfigureAwait(false); }
            finally
            {
                manager.Dispose();
                next.Dispose();
                foreach (Process? process in new[] { engine, relay })
                {
                    if (process is null) continue;
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException) { }
                    process.Dispose();
                }
                try { Directory.Delete(root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static Process StartCli(ClientCliExecutable cli, string[] arguments, string fixtureValue, bool redirectStdout)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = cli.FileName,
            UseShellExecute = false,
            RedirectStandardOutput = redirectStdout,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in cli.LeadingArguments) startInfo.ArgumentList.Add(argument);
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        startInfo.Environment["TSUBASA_PASSWORD"] = fixtureValue;
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the built CLI.");
    }

    private static int GetFreeUdpPort()
    {
        using UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private static IEnumerable<string> ProbeScript(string url) =>
    [
        "$ErrorActionPreference = 'Stop'",
        "$ProgressPreference = 'SilentlyContinue'",
        "$uri = [System.Uri]'" + url + "'",
        "$defaultProxy = [System.Net.WebRequest]::DefaultWebProxy",
        "$bypass = $defaultProxy.IsBypassed($uri)",
        "$selected = $defaultProxy.GetProxy($uri)",
        "$request = [System.Net.WebRequest]::Create($uri)",
        "$request.Method = 'GET'",
        "$request.Timeout = 15000",
        "$request.ReadWriteTimeout = 15000",
        "$request.KeepAlive = $false",
        "$response = $request.GetResponse()",
        "try {",
        "    $stream = $response.GetResponseStream()",
        "    $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)",
        "    try { $body = $reader.ReadToEnd() } finally { $reader.Dispose() }",
        "    Write-Output ('BYPASS=' + $bypass)",
        "    Write-Output ('PROXY=' + $selected.AbsoluteUri)",
        "    Write-Output ('BODY=' + $body)",
        "} finally { $response.Close() }",
    ];

    private static async Task<(int ExitCode, string Out, string Err)> RunProbeAsync(string scriptPath, string directory, int timeoutMilliseconds)
    {
        string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        ProcessStartInfo startInfo = new()
        {
            FileName = powershell,
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath }) startInfo.ArgumentList.Add(argument);
        foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" }) startInfo.Environment.Remove(name);
        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using CancellationTokenSource timeout = new(timeoutMilliseconds);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("Windows PowerShell WinINet probe timed out. stdout: " + await standardOutput.ConfigureAwait(false) + " stderr: " + await standardError.ConfigureAwait(false));
        }
        return (process.ExitCode, await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
    }

    private static Dictionary<string, string> ParseFields(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in output.Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            int separator = trimmed.IndexOf('=');
            if (separator > 0) fields[trimmed[..separator]] = trimmed[(separator + 1)..];
        }
        return fields;
    }
}

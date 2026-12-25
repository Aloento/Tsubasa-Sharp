using System.Diagnostics;
using TsubasaSharp.SystemProxy;
using Xunit.Abstractions;

namespace TsubasaSharp.SystemProxy.Tests;

/// <summary>
/// Opt-in gate for the Windows live smoke tests. They change the current user's real Internet
/// Settings and notify WinINet, so they are skipped unless TSUBASA_SYSTEM_PROXY_LIVE=1 is set explicitly.
/// </summary>
public sealed class WindowsLiveFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "TSUBASA_SYSTEM_PROXY_LIVE";

    public WindowsLiveFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The live system proxy tests only run on Windows.";
        }
        else if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1")
        {
            Skip = "Opt in with TSUBASA_SYSTEM_PROXY_LIVE=1; these tests write to the current user's Internet Settings and notify WinINet.";
        }
    }
}

public sealed class WindowsLiveSmokeTests(ITestOutputHelper output)
{
    private const string ProbeUrl = "http://systemproxy-live-probe.invalid/probe";

    [WindowsLiveFact]
    public async Task Live_ApplyCrashRecoveryAndDispose_RestoreCurrentUserProxySettingsExactly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        var endpoint = SystemProxyEndpoint.Loopback(51234);
        var backend = new WindowsSystemProxyBackend();
        var original = backend.CaptureOriginal().Windows!;

        using var manager = new SystemProxyManager(temp.DirectoryPath);
        using var next = new SystemProxyManager(temp.DirectoryPath);
        try
        {
            var applied = await manager.EnableAsync(endpoint);
            Assert.True(applied.Enabled);
            Assert.Equal(endpoint, applied.Endpoint);
            Assert.True(manager.LedgerStore.Exists);
            var live = backend.CaptureOriginal().Windows!;
            Assert.Equal(WindowsRegistryValue.FromDWord(1), live.ProxyEnable);
            Assert.Equal(WindowsRegistryValue.FromString(WindowsSystemProxyBackend.FormatProxyServer(endpoint)), live.ProxyServer);
            Assert.Equal(WindowsRegistryValue.FromString(WindowsSystemProxyBackend.DefaultBypassList), live.ProxyOverride);
            Assert.Null(live.AutoConfigUrl);

            // Simulate a crash: a fresh manager recovers the applied settings from the on-disk ledger.
            var recovery = await next.RecoverIfNeededAsync();
            Assert.Equal(SystemProxyRecoveryOutcome.Restored, recovery.Outcome);
            Assert.Equal(original, backend.CaptureOriginal().Windows);
            Assert.False(manager.LedgerStore.Exists);

            // Normal exit path through Dispose.
            var reapplied = await manager.EnableAsync(endpoint);
            Assert.True(reapplied.Enabled);
            manager.Dispose();
            Assert.Null(manager.Current.LastError);
            Assert.Equal(original, backend.CaptureOriginal().Windows);
            Assert.False(manager.LedgerStore.Exists);
        }
        finally
        {
            try
            {
                // A no-op when the body completed cleanly. If it failed while applied, this restores
                // through the ledger; any recovery failure is allowed to surface instead of being hidden.
                await next.RecoverIfNeededAsync();
            }
            finally
            {
                // Dispose never throws; it is the unconditional backup restore if recovery failed.
                manager.Dispose();
                next.Dispose();
            }
        }
    }

    [WindowsLiveFact]
    public async Task Live_WinInetHttpClient_FollowsSystemProxyThroughLoopbackProxyToLocalTarget()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var expectedBody = "TSUBASA-WININET-LIVE-" + Guid.NewGuid().ToString("N");
        await using var target = new LiveLoopbackHttpTarget(expectedBody);
        await using var proxy = new LiveLoopbackForwardProxy(target.Port);
        using var temp = new TempDirectory();
        var backend = new WindowsSystemProxyBackend();
        var original = backend.CaptureOriginal().Windows!;
        using var manager = new SystemProxyManager(temp.DirectoryPath);
        using var next = new SystemProxyManager(temp.DirectoryPath);
        try
        {
            var endpoint = SystemProxyEndpoint.Loopback(proxy.Port);
            var applied = await manager.EnableAsync(endpoint);
            Assert.True(applied.Enabled);
            Assert.Equal(SystemProxyRole.Http | SystemProxyRole.Https, applied.SupportedRoles);
            var live = backend.CaptureOriginal().Windows!;
            Assert.Equal(WindowsRegistryValue.FromDWord(1), live.ProxyEnable);
            Assert.Equal(WindowsRegistryValue.FromString(WindowsSystemProxyBackend.FormatProxyServer(endpoint)), live.ProxyServer);
            Assert.False(live.ProxyServer!.StringValue!.Contains("socks=", StringComparison.OrdinalIgnoreCase));
            Assert.Null(live.AutoConfigUrl);

            // PowerShell 5.1 runs on .NET Framework, whose default WebRequest proxy comes from WinINet.
            // The probe does not set -Proxy or a proxy environment variable; only the registry settings
            // applied through the manager can route the request to the loopback proxy.
            var result = await RunWindowsPowerShellProbeAsync(temp.DirectoryPath, 30000);
            output.WriteLine(result.StandardOutput);
            Assert.True(
                result.ExitCode == 0,
                "PowerShell exit code " + result.ExitCode + "\nstdout:\n" + result.StandardOutput + "\nstderr:\n" + result.StandardError);
            var fields = ParseProbeOutput(result.StandardOutput);
            Assert.True(fields.TryGetValue("BYPASS", out var bypass), "Probe output did not contain BYPASS:\n" + result.StandardOutput);
            Assert.Equal("False", bypass);
            Assert.True(fields.TryGetValue("PROXY", out var selectedText), "Probe output did not contain PROXY:\n" + result.StandardOutput);
            var selected = new Uri(selectedText, UriKind.Absolute);
            Assert.Equal(Uri.UriSchemeHttp, selected.Scheme);
            Assert.Equal("127.0.0.1", selected.Host);
            Assert.Equal(proxy.Port, selected.Port);
            Assert.True(fields.TryGetValue("HTTPS_PROXY", out var httpsText), "Probe output did not contain HTTPS_PROXY:\n" + result.StandardOutput);
            var httpsSelected = new Uri(httpsText, UriKind.Absolute);
            Assert.Equal("127.0.0.1", httpsSelected.Host);
            Assert.Equal(proxy.Port, httpsSelected.Port);
            Assert.True(fields.TryGetValue("HTTPS_BYPASS", out var httpsBypass), "Probe output did not contain HTTPS_BYPASS:\n" + result.StandardOutput);
            Assert.Equal("False", httpsBypass);
            Assert.True(fields.TryGetValue("BODY", out var body), "Probe output did not contain BODY:\n" + result.StandardOutput);
            Assert.Equal(expectedBody, body);

            // The proxy saw the absolute-form request WinINet sends to an HTTP proxy, not a direct hit.
            Assert.Contains(
                proxy.RequestLines,
                line => line.StartsWith("GET " + ProbeUrl + " HTTP/1.", StringComparison.Ordinal));
            // The body came from the local target after the proxy forwarded an origin-form GET.
            Assert.Contains("/probe", target.RequestTargets);

            manager.Dispose();
            Assert.Null(manager.Current.LastError);
            Assert.Equal(original, backend.CaptureOriginal().Windows);
            Assert.False(manager.LedgerStore.Exists);
        }
        finally
        {
            try
            {
                await next.RecoverIfNeededAsync();
            }
            finally
            {
                manager.Dispose();
                next.Dispose();
            }
        }
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunWindowsPowerShellProbeAsync(
        string directory,
        int timeoutMilliseconds)
    {
        var scriptPath = Path.Combine(directory, "wininet-probe.ps1");
        File.WriteAllText(scriptPath, string.Join('\n', WindowsPowerShellProbeScript), Encoding.ASCII);
        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = powershell,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
        {
            startInfo.Environment.Remove(name);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start Windows PowerShell for the live WinINet probe.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(timeoutMilliseconds);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw new TimeoutException(
                "The Windows PowerShell WinINet probe timed out.\nstdout:\n" + await standardOutput.ConfigureAwait(false) +
                "\nstderr:\n" + await standardError.ConfigureAwait(false));
        }

        return (process.ExitCode, await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
    }

    private static Dictionary<string, string> ParseProbeOutput(string standardOutput)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in standardOutput.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            var separator = trimmed.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            fields[trimmed[..separator]] = trimmed[(separator + 1)..];
        }

        return fields;
    }

    private static readonly string[] WindowsPowerShellProbeScript =
    [
        "$ErrorActionPreference = 'Stop'",
        "$ProgressPreference = 'SilentlyContinue'",
        "$uri = [System.Uri]'" + ProbeUrl + "'",
        "$defaultProxy = [System.Net.WebRequest]::DefaultWebProxy",
        "$bypass = $defaultProxy.IsBypassed($uri)",
        "$selected = $defaultProxy.GetProxy($uri)",
        "$httpsUri = [System.Uri]'https://systemproxy-live-probe.invalid/secure'",
        "$httpsBypass = $defaultProxy.IsBypassed($httpsUri)",
        "$httpsSelected = $defaultProxy.GetProxy($httpsUri)",
        "$request = [System.Net.WebRequest]::Create($uri)",
        "$request.Method = 'GET'",
        "$request.Timeout = 15000",
        "$request.ReadWriteTimeout = 15000",
        "$request.KeepAlive = $false",
        "$response = $request.GetResponse()",
        "try {",
        "    $stream = $response.GetResponseStream()",
        "    $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)",
        "    try {",
        "        $body = $reader.ReadToEnd()",
        "    } finally {",
        "        $reader.Dispose()",
        "    }",
        "    Write-Output ('BYPASS=' + $bypass)",
        "    Write-Output ('PROXY=' + $selected.AbsoluteUri)",
        "    Write-Output ('HTTPS_PROXY=' + $httpsSelected.AbsoluteUri)",
        "    Write-Output ('HTTPS_BYPASS=' + $httpsBypass)",
        "    Write-Output ('BODY=' + $body)",
        "} finally {",
        "    $response.Close()",
        "}",
    ];
}

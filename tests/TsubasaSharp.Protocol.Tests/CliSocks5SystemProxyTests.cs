using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliSocks5SystemProxyTests
{
    private static RunOptions ParseSystemProxy(params string[] extra)
    {
        var args = new List<string>
        {
            "socks5", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:9", "--password", "cli-system-proxy-test-password",
        };
        args.AddRange(extra);
        return CommandLine.Parse(args.ToArray());
    }

    [Fact]
    public void Socks5_SystemProxy_IsOffByDefault_AndOptInWithDataDirectory()
    {
        RunOptions plain = ParseSystemProxy();

        Assert.False(plain.SystemProxy);
        Assert.Null(plain.SystemProxyDataDirectory);

        RunOptions enabled = ParseSystemProxy("--system-proxy");

        Assert.True(enabled.SystemProxy);
        Assert.Null(enabled.SystemProxyDataDirectory);
        Assert.False(enabled.Control);

        string dataDirectory = Path.Combine(Path.GetTempPath(), "tsubasa-proxy-ledger-" + Guid.NewGuid().ToString("N"));
        RunOptions withDirectory = ParseSystemProxy("--system-proxy", "--system-proxy-data-dir", dataDirectory);

        Assert.True(withDirectory.SystemProxy);
        Assert.Equal(Path.GetFullPath(dataDirectory), withDirectory.SystemProxyDataDirectory);

        RunOptions inline = ParseSystemProxy("--system-proxy", "--system-proxy-data-dir=" + dataDirectory);

        Assert.Equal(Path.GetFullPath(dataDirectory), inline.SystemProxyDataDirectory);

        RunOptions control = ParseSystemProxy("--control", "--system-proxy");
        Assert.True(control.Control);
        Assert.True(control.SystemProxy);
    }

    [Fact]
    public void Socks5_SystemProxy_InvalidCombinations_AreUsageErrors()
    {
        string dataDirectory = Path.Combine(Path.GetTempPath(), "tsubasa-proxy-ledger-" + Guid.NewGuid().ToString("N"));

        CommandLineException missingFlag = Assert.Throws<CommandLineException>(() =>
            ParseSystemProxy("--system-proxy-data-dir", dataDirectory));
        Assert.Contains("--system-proxy-data-dir requires --system-proxy", missingFlag.Message);

        CommandLineException emptyDirectory = Assert.Throws<CommandLineException>(() =>
            ParseSystemProxy("--system-proxy", "--system-proxy-data-dir="));
        Assert.Contains("non-empty directory path", emptyDirectory.Message);

        CommandLineException value = Assert.Throws<CommandLineException>(() => ParseSystemProxy("--system-proxy=1"));
        Assert.Contains("--system-proxy takes no value", value.Message);

        CommandLineException client = Assert.Throws<CommandLineException>(() => CommandLine.Parse(
            new[] { "client", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:9", "--password", "pw", "--system-proxy" }));
        Assert.Contains("only supported by socks5", client.Message);

        CommandLineException relay = Assert.Throws<CommandLineException>(() => CommandLine.Parse(
            new[] { "relay", "--listen", "127.0.0.1:0", "--password", "pw", "--system-proxy-data-dir", dataDirectory }));
        Assert.Contains("only supported by socks5", relay.Message);

        CommandLineException server = Assert.Throws<CommandLineException>(() => CommandLine.Parse(
            new[] { "server", "--listen", "127.0.0.1:0", "--upstream", "127.0.0.1:9", "--password", "pw", "--system-proxy" }));
        Assert.Contains("only supported by socks5", server.Message);
    }

    [Fact]
    public void HelpText_DocumentsSystemProxyCommandAndSocks5Flags()
    {
        var socks5 = new StringWriter();
        CommandLine.WriteSocks5(socks5);
        string socks5Help = socks5.ToString();
        Assert.Contains("--system-proxy [--system-proxy-data-dir DIR]", socks5Help);
        Assert.Contains("--system-proxy         Apply this machine's manual system proxy", socks5Help);
        Assert.Contains("--system-proxy-data-dir DIR", socks5Help);
        Assert.Contains("restored when the session exits", socks5Help);
        Assert.Contains("after the system proxy is applied", socks5Help);

        var general = new StringWriter();
        CommandLine.WriteGeneral(general);
        string generalHelp = general.ToString();
        Assert.Contains("tsubasa-sharp system-proxy <status|enable|disable|recover>", generalHelp);
        Assert.Contains("system-proxy enable requires --endpoint HOST:PORT", generalHelp);
        Assert.Contains("socks5 --system-proxy applies its bound listener", generalHelp);
    }

    [Fact]
    public void SystemProxyEndpointFor_UsesLoopbackForWildcardBinds()
    {
        Assert.Equal(new TsubasaSharp.SystemProxy.SystemProxyEndpoint("127.0.0.1", 8080),
            StreamRelayRuntime.SystemProxyEndpointFor(new IPEndPoint(IPAddress.Any, 8080)));
        Assert.Equal(new TsubasaSharp.SystemProxy.SystemProxyEndpoint("::1", 8080),
            StreamRelayRuntime.SystemProxyEndpointFor(new IPEndPoint(IPAddress.IPv6Any, 8080)));
        Assert.Equal(new TsubasaSharp.SystemProxy.SystemProxyEndpoint("127.0.0.1", 8080),
            StreamRelayRuntime.SystemProxyEndpointFor(new IPEndPoint(IPAddress.Loopback, 8080)));
        Assert.Equal(new TsubasaSharp.SystemProxy.SystemProxyEndpoint("192.0.2.10", 8080),
            StreamRelayRuntime.SystemProxyEndpointFor(new IPEndPoint(IPAddress.Parse("192.0.2.10"), 8080)));
    }

    [Fact]
    public async Task SpawnedCli_SystemProxyStatusHelpAndUsage_AreScriptable_WithoutApplyingAProxy()
    {
        using var dir = new SystemProxyTempDir();

        CliProcessResult status = await RunCliAsync(["system-proxy", "status", "--json", "--data-dir", dir.DirectoryPath]);
        Assert.Equal(0, status.ExitCode);
        Assert.Equal(string.Empty, status.Stderr);
        using (JsonDocument document = JsonDocument.Parse(status.Stdout))
        {
            JsonElement root = document.RootElement;
            Assert.Equal("tsubasa-sharp.system-proxy", root.GetProperty("schema").GetString());
            Assert.Equal(1, root.GetProperty("v").GetInt32());
            Assert.Equal("status", root.GetProperty("command").GetString());
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("idle", root.GetProperty("outcome").GetString());
            Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
            Assert.Equal(Path.Combine(dir.DirectoryPath, "system-proxy-ledger.json"), root.GetProperty("ledgerPath").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        }

        Assert.False(File.Exists(Path.Combine(dir.DirectoryPath, "system-proxy-ledger.json")));

        CliProcessResult help = await RunCliAsync(["system-proxy", "--help"]);
        Assert.Equal(0, help.ExitCode);
        Assert.Equal(string.Empty, help.Stderr);
        Assert.Contains("Usage: tsubasa-sharp system-proxy status", help.Stdout);
        Assert.Contains("--endpoint HOST:PORT", help.Stdout);

        CliProcessResult socks5Help = await RunCliAsync(["socks5", "--help"]);
        Assert.Equal(0, socks5Help.ExitCode);
        Assert.Contains("--system-proxy", socks5Help.Stdout);

        CliProcessResult generalHelp = await RunCliAsync(["--help"]);
        Assert.Equal(0, generalHelp.ExitCode);
        Assert.Contains("tsubasa-sharp system-proxy <status|enable|disable|recover>", generalHelp.Stdout);

        CliProcessResult usage = await RunCliAsync(["system-proxy", "enable", "--json"]);
        Assert.Equal(2, usage.ExitCode);
        Assert.Equal(string.Empty, usage.Stdout);
        Assert.Contains("missing required option --endpoint HOST:PORT", usage.Stderr);
        Assert.Contains("Try 'tsubasa-sharp system-proxy --help'.", usage.Stderr);
    }

    private static string CliPath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");

    private static async Task<CliProcessResult> RunCliAsync(string[] args)
    {
        if (!File.Exists(CliPath)) throw new InvalidOperationException("CLI host not found next to the test assembly: " + CliPath);
        var info = new ProcessStartInfo(CliPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        if (!info.Environment.TryGetValue("DOTNET_ROOT", out string? dotnetRoot) || string.IsNullOrEmpty(dotnetRoot))
        {
            string hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            string userDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
            string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            string? hostDirectory = string.IsNullOrEmpty(hostPath) ? null : Path.GetDirectoryName(hostPath);
            if (hostDirectory is not null && File.Exists(Path.Combine(hostDirectory, hostName))) info.Environment["DOTNET_ROOT"] = hostDirectory;
            else if (File.Exists(Path.Combine(userDirectory, hostName))) info.Environment["DOTNET_ROOT"] = userDirectory;
        }

        using Process process = Process.Start(info) ?? throw new InvalidOperationException("failed to spawn the CLI process");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException("CLI did not exit within 45 seconds: " + string.Join(" ", args));
        }

        return new CliProcessResult(process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private sealed record CliProcessResult(int ExitCode, string Stdout, string Stderr);
}

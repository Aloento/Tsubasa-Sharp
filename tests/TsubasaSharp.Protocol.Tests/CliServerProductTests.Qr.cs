using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Qr;
using TsubasaSharp.Share;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    // Terminal styling is presentation, not QR data. GitHub's Windows runner may
    // remove SGR escapes from redirected output, and Windows may rewrite newlines.
    private static string NormalizeTerminalQr(string value) =>
        Regex.Replace(value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'), "\u001b\\[[0-9;]*m", string.Empty);

    [Fact]
    public void SetupEndpoint_SelectsFirstUsableCandidate_SkipsUnusable_AndFallsBack()
    {
        Assert.Equal("*:443", SetupEndpoint.DefaultListenText(443));
        var down = new SetupHostCandidate("down", false, false, false, IPAddress.Parse("192.0.2.10"));
        var loopbackInterface = new SetupHostCandidate("lo", true, true, false, IPAddress.Parse("192.0.2.11"));
        var tunnel = new SetupHostCandidate("tun", true, false, true, IPAddress.Parse("192.0.2.12"));
        var loopbackAddress = new SetupHostCandidate("eth-lo", true, false, false, IPAddress.Parse("127.0.0.5"));
        var linkLocal = new SetupHostCandidate("eth-ll", true, false, false, IPAddress.Parse("169.254.10.20"));
        var ipv6 = new SetupHostCandidate("eth-v6", true, false, false, IPAddress.Parse("2001:db8::20"));
        var any = new SetupHostCandidate("eth-any", true, false, false, IPAddress.Any);
        var valid = new SetupHostCandidate("eth1", true, false, false, IPAddress.Parse("192.0.2.20"));
        var validSecond = new SetupHostCandidate("eth2", true, false, false, IPAddress.Parse("198.51.100.30"));
        var invalid = new[] { down, loopbackInterface, tunnel, loopbackAddress, linkLocal, any };
        var invalidV6 = new[]
        {
            down, tunnel, any,
            new SetupHostCandidate("v6-lo", true, false, false, IPAddress.IPv6Loopback),
            new SetupHostCandidate("v6-ll", true, false, false, IPAddress.Parse("fe80::1")),
            new SetupHostCandidate("v6-site", true, false, false, IPAddress.Parse("fec0::1")),
            new SetupHostCandidate("v6-multicast", true, false, false, IPAddress.Parse("ff02::1")),
            new SetupHostCandidate("v6-mapped", true, false, false, IPAddress.Parse("::ffff:192.0.2.20")),
            new SetupHostCandidate("v6-any", true, false, false, IPAddress.IPv6Any),
        };
        var candidates = new[] { down, loopbackInterface, tunnel, loopbackAddress, linkLocal, ipv6, any, valid, validSecond };

        Assert.Null(SetupEndpoint.ChooseAutoHost(invalid));
        Assert.Null(SetupEndpoint.ChooseAutoHost(invalidV6));
        Assert.Equal("2001:db8::20", SetupEndpoint.ChooseAutoHost(new[] { down, loopbackInterface, tunnel, loopbackAddress, linkLocal, ipv6, any }));
        Assert.Equal("192.0.2.20", SetupEndpoint.ChooseAutoHost(candidates));
        Assert.True(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.Parse("2001:db8::20")));
        Assert.True(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.Parse("fd00::1")));
        Assert.False(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.IPv6Loopback));
        Assert.False(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.Parse("fe80::1")));
        Assert.False(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.Parse("fec0::1")));
        Assert.False(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.Parse("ff02::1")));
        Assert.False(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.Parse("::ffff:192.0.2.20")));
        Assert.False(SetupEndpoint.IsUsableIPv6Unicast(IPAddress.IPv6Any));
        Assert.Equal("127.0.0.1", SetupEndpoint.ResolveAdvertisedHost(null, () => Array.Empty<SetupHostCandidate>()));
        Assert.Equal("127.0.0.1", SetupEndpoint.ResolveAdvertisedHost(null, () => invalid));
        Assert.Equal("192.0.2.20", SetupEndpoint.ResolveAdvertisedHost(null, () => candidates));
        Assert.Equal("explicit.example", SetupEndpoint.ResolveAdvertisedHost("explicit.example", () => candidates));
        Assert.Equal("explicit.example", SetupEndpoint.ResolveAdvertisedHost("explicit.example", () => Array.Empty<SetupHostCandidate>()));
        Assert.True(SetupEndpoint.IsLoopbackHost("127.0.0.1"));
        Assert.True(SetupEndpoint.IsLoopbackHost("127.0.0.9"));
        Assert.True(SetupEndpoint.IsLoopbackHost("localhost"));
        Assert.True(SetupEndpoint.IsLoopbackHost("[::1]"));
        Assert.False(SetupEndpoint.IsLoopbackHost("192.0.2.20"));
        Assert.False(SetupEndpoint.IsLoopbackHost("localhost.example"));
    }

    [Fact]
    public async Task SetupServer_DefaultHostAndWildcardListen_IsServedByRelay()
    {
        using var dir = new TempDir();
        int port = GetFreeWildcardUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        string uriPath = Path.Combine(dir.Path, "share.txt");
        string statePath = Path.Combine(dir.Path, "run", "status.json");

        CliResult setup = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--config", configPath, "--uri-file", uriPath, "--json",
        });
        Assert.Equal(0, setup.ExitCode);
        Assert.Equal(string.Empty, setup.Stderr);
        JsonElement root = ParseJson(setup.Stdout);
        string expectedHost = SetupEndpoint.ResolveAdvertisedHost(null);
        string expectedListen = $"[::]:{port}";
        string expectedAdvertise = expectedHost.Contains(':', StringComparison.Ordinal) ? $"[{expectedHost}]:{port}" : $"{expectedHost}:{port}";
        Assert.Equal(expectedListen, root.GetProperty("listen").GetString());
        Assert.Equal(expectedAdvertise, root.GetProperty("advertise").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("shareUri").ValueKind);
        Assert.False(root.GetProperty("containsSecret").GetBoolean());
        Assert.Contains("secret", root.GetProperty("warning").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No firewall", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        if (SetupEndpoint.IsLoopbackHost(expectedHost))
        {
            Assert.Contains("loopback", root.GetProperty("warning").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("only on this machine", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
            Assert.Contains("--host", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        }

        string configText = await File.ReadAllTextAsync(configPath);
        using (JsonDocument config = JsonDocument.Parse(configText))
        {
            Assert.Equal("::", config.RootElement.GetProperty("listen").GetProperty("host").GetString());
            Assert.Equal(port, config.RootElement.GetProperty("listen").GetProperty("port").GetInt32());
            Assert.Equal(expectedHost, config.RootElement.GetProperty("advertise").GetProperty("host").GetString());
            Assert.Equal(port, config.RootElement.GetProperty("advertise").GetProperty("port").GetInt32());
        }
        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        Assert.Equal(expectedHost, imported.Profile!.ServerHost);
        Assert.Equal(port, imported.Profile.ServerPort);
        Assert.DoesNotContain(imported.Profile.Password, setup.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(imported.Profile.Password, setup.Stderr, StringComparison.Ordinal);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(uriPath);

        await using var serve = new RunningCli(new[] { "serve", "--config", configPath, "--state-file", statePath });
        JsonElement running = await WaitForStateFileAsync(statePath, "running", serve);
        Assert.Equal(expectedListen, running.GetProperty("listen").GetString());
        CliResult status = await RunCliAsync(new[] { "status", "--json", "--state-file", statePath });
        Assert.Equal(0, status.ExitCode);
        Assert.Equal(string.Empty, status.Stderr);
        JsonElement statusRoot = ParseJson(status.Stdout);
        Assert.Equal("running", statusRoot.GetProperty("state").GetString());
        Assert.Equal("alive", FindEvidence(statusRoot, "process").GetProperty("status").GetString());
        Assert.DoesNotContain(imported.Profile.Password, status.Stdout, StringComparison.Ordinal);
        await serve.StopHardAsync();
        Assert.Equal(string.Empty, await serve.Stdout);
        Assert.DoesNotContain(imported.Profile.Password, await serve.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupServer_Text_PrintsSecretWarningThenTerminalQr_AndLoopbackHostWarning()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        CliResult text = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"0.0.0.0:{port}",
            "--config", configPath,
        });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        string stdout = NormalizeTerminalQr(text.Stdout);
        int firstWarning = stdout.IndexOf("warning: ", StringComparison.Ordinal);
        int uriLine = stdout.IndexOf("shareUri: ", StringComparison.Ordinal);
        Assert.True(firstWarning >= 0 && uriLine > firstWarning, stdout);
        string warning = stdout[firstWarning..stdout.IndexOf('\n', firstWarning)];
        Assert.Contains("loopback", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("only on this machine", warning, StringComparison.Ordinal);
        Assert.Contains("--host", warning, StringComparison.Ordinal);
        string uri = stdout[uriLine..stdout.IndexOf('\n', uriLine)]["shareUri: ".Length..].Trim();
        ShareImportResult imported = ShareImport.ImportText(uri);
        Assert.True(imported.Success, imported.Message);
        string terminalQr = NormalizeTerminalQr(QrCodeRenderer.RenderTerminal(uri));
        Assert.Contains(terminalQr, stdout, StringComparison.Ordinal);
        Assert.Contains("containsSecret: true", stdout, StringComparison.Ordinal);
        Assert.Contains("terminalQr: true", stdout, StringComparison.Ordinal);
        int qrWarning = stdout.IndexOf("screenshot", StringComparison.Ordinal);
        Assert.True(qrWarning >= 0 && qrWarning < stdout.IndexOf(terminalQr, StringComparison.Ordinal));
        Assert.EndsWith(terminalQr, stdout.TrimEnd('\n'));
        Assert.DoesNotContain(uri, text.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(imported.Profile!.Password, text.Stderr, StringComparison.Ordinal);
        AssertOwnerOnly(configPath);
    }

    [Fact]
    public async Task SetupServer_UriFileText_SuppressesUriAndTerminalQr()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        string uriPath = Path.Combine(dir.Path, "share.txt");
        CliResult text = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", configPath, "--uri-file", uriPath,
        });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        Assert.DoesNotContain("tsubasa-sharp://", text.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[30;107m", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("shareUri: <not printed; see uriFile>", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("containsSecret: false", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("terminalQr: false", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("configContainsSecret: true", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("uriFile: " + Path.GetFullPath(uriPath), text.Stdout, StringComparison.Ordinal);
        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        Assert.DoesNotContain(imported.Profile!.Password, text.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(imported.Profile.Password, text.Stderr, StringComparison.Ordinal);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(uriPath);
        AssertNoAtomicTempFiles(dir.Path);
    }

    [Fact]
    public async Task SetupServer_QrPngText_PrintsUriAndWarning_ButOnlyPngQr()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        string pngPath = Path.Combine(dir.Path, "share.png");
        CliResult text = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"0.0.0.0:{port}",
            "--config", configPath, "--qr-png", pngPath,
        });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        string stdout = text.Stdout;
        Assert.DoesNotContain("\u001b[30;107m", stdout, StringComparison.Ordinal);
        Assert.Contains("terminalQr: false", stdout, StringComparison.Ordinal);
        Assert.Contains("containsSecret: true", stdout, StringComparison.Ordinal);
        Assert.Contains("qrPngContainsSecret: true", stdout, StringComparison.Ordinal);
        Assert.Contains("QR PNG", stdout, StringComparison.Ordinal);
        int uriLine = stdout.IndexOf("shareUri: ", StringComparison.Ordinal);
        Assert.True(uriLine >= 0, stdout);
        string uri = stdout[uriLine..stdout.IndexOf('\n', uriLine)]["shareUri: ".Length..].Trim();
        ShareImportResult imported = ShareImport.ImportText(uri);
        Assert.True(imported.Success, imported.Message);
        Assert.Contains($"listen: 0.0.0.0:{port}", stdout, StringComparison.Ordinal);
        Assert.Contains($"advertise: 127.0.0.1:{port}", stdout, StringComparison.Ordinal);
        Assert.Equal("127.0.0.1", imported.Profile!.ServerHost);
        Assert.Equal(QrCodeRenderer.RenderPng(uri), await File.ReadAllBytesAsync(pngPath));
        Assert.Equal(imported.Profile.Password, ReadConfigPassword(await File.ReadAllTextAsync(configPath)));
        Assert.DoesNotContain(imported.Profile.Password, text.Stderr, StringComparison.Ordinal);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(pngPath);
        AssertNoAtomicTempFiles(dir.Path);
    }

    [Fact]
    public async Task SetupServer_QrPng_IsOwnerOnlyAtomicValidPng_AndRejectsOverwriteAndConflicts()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        string uriPath = Path.Combine(dir.Path, "share.txt");
        string pngPath = Path.Combine(dir.Path, "share.png");
        string[] baseArgs =
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"127.0.0.1:{port}",
            "--config", configPath, "--uri-file", uriPath, "--qr-png", pngPath, "--json",
        };
        CliResult first = await RunCliAsync(baseArgs);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(string.Empty, first.Stderr);
        JsonElement root = ParseJson(first.Stdout);
        Assert.Equal("tsubasa-sharp.setup.server", root.GetProperty("schema").GetString());
        Assert.False(root.GetProperty("containsSecret").GetBoolean());
        Assert.True(root.GetProperty("configContainsSecret").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("shareUri").ValueKind);
        Assert.Equal(Path.GetFullPath(uriPath), root.GetProperty("uriFile").GetString());
        Assert.False(root.GetProperty("terminalQr").GetBoolean());
        Assert.Equal(Path.GetFullPath(pngPath), root.GetProperty("qrPng").GetString());
        Assert.True(root.GetProperty("qrPngContainsSecret").GetBoolean());
        Assert.Contains("QR PNG", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        string uri = (await File.ReadAllTextAsync(uriPath)).Trim();
        string password = ReadConfigPassword(await File.ReadAllTextAsync(configPath));
        Assert.DoesNotContain(uri, first.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, first.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(password, first.Stdout, StringComparison.Ordinal);
        byte[] pngBytes = await File.ReadAllBytesAsync(pngPath);
        Assert.True(pngBytes.Length > 100);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes[..8]);
        Assert.Equal(QrCodeRenderer.RenderPng(uri), pngBytes);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(uriPath);
        AssertOwnerOnly(pngPath);
        AssertNoAtomicTempFiles(dir.Path);

        string secondConfig = Path.Combine(dir.Path, "server-second.json");
        string secondUri = Path.Combine(dir.Path, "share-second.txt");
        CliResult refused = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", secondConfig,
            "--uri-file", secondUri, "--qr-png", pngPath, "--json",
        });
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal(string.Empty, refused.Stderr);
        Assert.False(File.Exists(secondConfig));
        Assert.False(File.Exists(secondUri));
        Assert.Equal(pngBytes, await File.ReadAllBytesAsync(pngPath));
        JsonElement refusedRoot = ParseJson(refused.Stdout);
        AssertJsonPropertyNames(refusedRoot, "schema", "v", "ok", "started", "code", "message");
        Assert.Equal("E_SETUP_QR_PNG_EXISTS", refusedRoot.GetProperty("code").GetString());
        Assert.DoesNotContain(uri, refused.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(password, refused.Stdout, StringComparison.Ordinal);

        string conflictPath = Path.Combine(dir.Path, "conflict.bin");
        CliResult configPngConflict = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", conflictPath,
            "--qr-png", conflictPath, "--json",
        });
        Assert.Equal(1, configPngConflict.ExitCode);
        Assert.Equal("E_SETUP_PATH_CONFLICT", ParseJson(configPngConflict.Stdout).GetProperty("code").GetString());
        Assert.False(File.Exists(conflictPath));
        CliResult uriPngConflict = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", Path.Combine(dir.Path, "unused.json"),
            "--uri-file", conflictPath, "--qr-png", conflictPath, "--json",
        });
        Assert.Equal(1, uriPngConflict.ExitCode);
        Assert.Equal("E_SETUP_PATH_CONFLICT", ParseJson(uriPngConflict.Stdout).GetProperty("code").GetString());
        Assert.False(File.Exists(conflictPath));
        Assert.False(File.Exists(Path.Combine(dir.Path, "unused.json")));

        CliResult forced = await RunCliAsync(baseArgs.Append("--force").ToArray());
        Assert.Equal(0, forced.ExitCode);
        Assert.Equal(string.Empty, forced.Stderr);
        string newUri = (await File.ReadAllTextAsync(uriPath)).Trim();
        Assert.NotEqual(uri, newUri);
        byte[] newPng = await File.ReadAllBytesAsync(pngPath);
        Assert.NotEqual(pngBytes, newPng);
        Assert.Equal(QrCodeRenderer.RenderPng(newUri), newPng);
        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        Assert.Equal(ReadConfigPassword(await File.ReadAllTextAsync(configPath)), imported.Profile!.Password);
        Assert.NotEqual(password, imported.Profile.Password);
        Assert.DoesNotContain(newUri, forced.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(imported.Profile.Password, forced.Stdout, StringComparison.Ordinal);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(uriPath);
        AssertOwnerOnly(pngPath);
        AssertNoAtomicTempFiles(dir.Path);
    }

    [Fact]
    public void CliQr_RejectsOversizedPayload_WithStableCodeAndNoPayloadEcho()
    {
        string payload = new string('A', QrCodeRenderer.MaxPayloadBytes) + "B";
        CliOperationException pngError = Assert.Throws<CliOperationException>(() =>
            CliQr.RenderPng(payload, "E_SETUP_QR_TOO_LARGE", "share URI"));
        Assert.Equal("E_SETUP_QR_TOO_LARGE", pngError.Code);
        Assert.Contains("2331", pngError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(payload, pngError.Message, StringComparison.Ordinal);
        CliOperationException terminalError = Assert.Throws<CliOperationException>(() =>
            CliQr.RenderTerminal(payload, "E_SHARE_QR_TOO_LARGE", "share URI"));
        Assert.Equal("E_SHARE_QR_TOO_LARGE", terminalError.Code);
        Assert.DoesNotContain(payload, terminalError.Message, StringComparison.Ordinal);
        string multibyte = new string('\u00e9', (QrCodeRenderer.MaxPayloadBytes / 2) + 1);
        CliOperationException utf8Error = Assert.Throws<CliOperationException>(() =>
            CliQr.EnsurePayloadFits(multibyte, "E_SHARE_QR_TOO_LARGE", "share URI"));
        Assert.Equal("E_SHARE_QR_TOO_LARGE", utf8Error.Code);
        Assert.Contains("2332", utf8Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(multibyte, utf8Error.Message, StringComparison.Ordinal);
        CliQr.EnsurePayloadFits(new string('A', QrCodeRenderer.MaxPayloadBytes), "E_SHARE_QR_TOO_LARGE", "share URI");
    }

    [Fact]
    public async Task ShareQr_Text_PrintsWarningAndTerminalQr_WithoutPlainUri()
    {
        ShareProfile profile = CreateShareProfile("qr-text");
        string uri = ShareUriCodec.Encode(profile);
        string secret = profile.Password;
        CliResult result = await RunCliAsync(new[] { "share", "qr", "--uri", uri });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        string stdout = NormalizeTerminalQr(result.Stdout);
        Assert.Contains("schema: tsubasa-sharp.share.qr", stdout, StringComparison.Ordinal);
        Assert.Contains("containsSecret: true", stdout, StringComparison.Ordinal);
        Assert.Contains("terminalQr: true", stdout, StringComparison.Ordinal);
        Assert.Contains("pngWritten: false", stdout, StringComparison.Ordinal);
        string qr = NormalizeTerminalQr(QrCodeRenderer.RenderTerminal(uri));
        Assert.Contains(qr, stdout, StringComparison.Ordinal);
        Assert.Contains("screenshot", stdout, StringComparison.Ordinal);
        int warning = stdout.IndexOf("warning: ", StringComparison.Ordinal);
        int qrIndex = stdout.IndexOf(qr, StringComparison.Ordinal);
        Assert.True(warning >= 0 && warning < qrIndex);
        Assert.EndsWith(qr, stdout.TrimEnd('\n'));
        Assert.DoesNotContain(uri, stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupServer_MultiFileWriteFailure_RemovesFilesCreatedByThatRun()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string blocker = Path.Combine(dir.Path, "blocker");
        await File.WriteAllTextAsync(blocker, "not a directory");

        string orphanPng = Path.Combine(dir.Path, "orphan.png");
        CliResult failedConfig = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1",
            "--config", Path.Combine(blocker, "server.json"), "--qr-png", orphanPng, "--json",
        });
        Assert.Equal(1, failedConfig.ExitCode);
        Assert.Equal(string.Empty, failedConfig.Stderr);
        Assert.Equal("E_SETUP_WRITE_FAILED", ParseJson(failedConfig.Stdout).GetProperty("code").GetString());
        Assert.False(File.Exists(orphanPng));
        AssertNoAtomicTempFiles(dir.Path);

        string configPath = Path.Combine(dir.Path, "server.json");
        string partialPng = Path.Combine(dir.Path, "partial.png");
        CliResult failedUri = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", configPath,
            "--uri-file", Path.Combine(blocker, "share.txt"), "--qr-png", partialPng, "--json",
        });
        Assert.Equal(1, failedUri.ExitCode);
        Assert.Equal(string.Empty, failedUri.Stderr);
        Assert.Equal("E_SETUP_URI_WRITE_FAILED", ParseJson(failedUri.Stdout).GetProperty("code").GetString());
        Assert.False(File.Exists(configPath));
        Assert.False(File.Exists(partialPng));
        Assert.Equal("not a directory", await File.ReadAllTextAsync(blocker));
        Assert.DoesNotContain("tsubasa-sharp://", failedUri.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", failedConfig.Stdout, StringComparison.Ordinal);
        AssertNoAtomicTempFiles(dir.Path);
    }

    [Fact]
    public async Task ShareQr_PngAndJson_WriteOwnerOnlyPng_WithSecretFreeMetadata_AndHandleOverwrite()
    {
        using var dir = new TempDir();
        ShareProfile profile = CreateShareProfile("qr-png");
        string uri = ShareUriCodec.Encode(profile);
        string secret = profile.Password;
        string pngPath = Path.Combine(dir.Path, "code.png");
        string uriPath = Path.Combine(dir.Path, "share.txt");
        await File.WriteAllTextAsync(uriPath, uri);

        CliResult metadataOnly = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--json" });
        Assert.Equal(0, metadataOnly.ExitCode);
        Assert.Equal(string.Empty, metadataOnly.Stderr);
        JsonElement metadataRoot = ParseJson(metadataOnly.Stdout);
        Assert.False(metadataRoot.GetProperty("terminalQr").GetBoolean());
        Assert.False(metadataRoot.GetProperty("pngWritten").GetBoolean());
        Assert.Equal(JsonValueKind.Null, metadataRoot.GetProperty("pngPath").ValueKind);
        Assert.False(metadataRoot.GetProperty("jsonContainsSecret").GetBoolean());
        Assert.DoesNotContain(uri, metadataOnly.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, metadataOnly.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[30;107m", metadataOnly.Stdout, StringComparison.Ordinal);

        CliResult jsonWins = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--terminal", "--json" });
        Assert.Equal(0, jsonWins.ExitCode);
        Assert.Equal(string.Empty, jsonWins.Stderr);
        JsonElement jsonWinsRoot = ParseJson(jsonWins.Stdout);
        Assert.False(jsonWinsRoot.GetProperty("terminalQr").GetBoolean());
        Assert.False(jsonWinsRoot.GetProperty("jsonContainsSecret").GetBoolean());
        Assert.DoesNotContain(uri, jsonWins.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, jsonWins.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[30;107m", jsonWins.Stdout, StringComparison.Ordinal);

        CliResult json = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--png", pngPath, "--json" });
        Assert.Equal(0, json.ExitCode);
        Assert.Equal(string.Empty, json.Stderr);
        JsonElement root = ParseJson(json.Stdout);
        AssertJsonPropertyNames(root, "schema", "v", "ok", "containsSecret", "jsonContainsSecret",
            "terminalQr", "pngWritten", "pngPath", "pngContainsSecret", "warning");
        Assert.Equal("tsubasa-sharp.share.qr", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.GetProperty("containsSecret").GetBoolean());
        Assert.False(root.GetProperty("jsonContainsSecret").GetBoolean());
        Assert.False(root.GetProperty("terminalQr").GetBoolean());
        Assert.True(root.GetProperty("pngWritten").GetBoolean());
        Assert.Equal(Path.GetFullPath(pngPath), root.GetProperty("pngPath").GetString());
        Assert.True(root.GetProperty("pngContainsSecret").GetBoolean());
        Assert.Contains("password", root.GetProperty("warning").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(uri, json.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, json.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[30;107m", json.Stdout, StringComparison.Ordinal);
        byte[] pngBytes = await File.ReadAllBytesAsync(pngPath);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes[..8]);
        Assert.Equal(QrCodeRenderer.RenderPng(uri), pngBytes);
        AssertOwnerOnly(pngPath);
        AssertNoAtomicTempFiles(dir.Path);

        CliResult refused = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--png", pngPath, "--json" });
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal(string.Empty, refused.Stderr);
        Assert.Equal(pngBytes, await File.ReadAllBytesAsync(pngPath));
        JsonElement refusedRoot = ParseJson(refused.Stdout);
        AssertJsonPropertyNames(refusedRoot, "schema", "v", "ok", "code", "importError", "uriError", "message");
        Assert.Equal("tsubasa-sharp.share.error", refusedRoot.GetProperty("schema").GetString());
        Assert.Equal("E_SHARE_QR_PNG_EXISTS", refusedRoot.GetProperty("code").GetString());
        Assert.DoesNotContain(uri, refused.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, refused.Stdout, StringComparison.Ordinal);
        AssertNoAtomicTempFiles(dir.Path);

        string conflictPng = Path.Combine(dir.Path, "share.txt");
        CliResult conflict = await RunCliAsync(new[] { "share", "qr", "--file", uriPath, "--png", conflictPng, "--json" });
        Assert.Equal(1, conflict.ExitCode);
        Assert.Equal(string.Empty, conflict.Stderr);
        Assert.Equal("E_SHARE_QR_PATH_CONFLICT", ParseJson(conflict.Stdout).GetProperty("code").GetString());
        Assert.Equal(uri, await File.ReadAllTextAsync(uriPath));
        Assert.DoesNotContain(secret, conflict.Stdout, StringComparison.Ordinal);

        await File.WriteAllBytesAsync(pngPath, new byte[] { 1, 2, 3, 4 });
        CliResult forced = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--png", pngPath, "--force", "--json" });
        Assert.Equal(0, forced.ExitCode);
        Assert.Equal(string.Empty, forced.Stderr);
        Assert.Equal(QrCodeRenderer.RenderPng(uri), await File.ReadAllBytesAsync(pngPath));
        AssertOwnerOnly(pngPath);
        AssertNoAtomicTempFiles(dir.Path);

        string terminalPng = Path.Combine(dir.Path, "both.png");
        CliResult both = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--png", terminalPng, "--terminal" });
        Assert.Equal(0, both.ExitCode);
        Assert.Equal(string.Empty, both.Stderr);
        string qr = NormalizeTerminalQr(QrCodeRenderer.RenderTerminal(uri));
        string bothStdout = NormalizeTerminalQr(both.Stdout);
        Assert.Contains(qr, bothStdout, StringComparison.Ordinal);
        Assert.Contains("terminalQr: true", bothStdout, StringComparison.Ordinal);
        Assert.Contains("pngWritten: true", both.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, both.Stdout, StringComparison.Ordinal);
        Assert.Equal(QrCodeRenderer.RenderPng(uri), await File.ReadAllBytesAsync(terminalPng));
        AssertOwnerOnly(terminalPng);

        string pngOnly = Path.Combine(dir.Path, "only.png");
        CliResult textPng = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--png", pngOnly });
        Assert.Equal(0, textPng.ExitCode);
        Assert.Equal(string.Empty, textPng.Stderr);
        Assert.DoesNotContain("\u001b[30;107m", textPng.Stdout, StringComparison.Ordinal);
        Assert.Contains("terminalQr: false", textPng.Stdout, StringComparison.Ordinal);
        Assert.Contains("pngWritten: true", textPng.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, textPng.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, textPng.Stdout, StringComparison.Ordinal);
        AssertOwnerOnly(pngOnly);
        AssertNoAtomicTempFiles(dir.Path);
    }

    [Fact]
    public async Task ShareQr_OversizedValidUri_FailsSafelyWithoutWritingPng()
    {
        using var dir = new TempDir();
        const string marker = "Oversize-Secret-93af";
        string longPassword = marker + new string('!', ShareProfile.MaxPasswordBytes - marker.Length);
        ShareProfile profile = CreateShareProfile("qr-oversize", longPassword);
        string uri = ShareUriCodec.Encode(profile);
        Assert.True(Encoding.UTF8.GetByteCount(uri) > QrCodeRenderer.MaxPayloadBytes);
        Assert.True(uri.Length <= ShareUriCodec.MaxUriLength);
        Assert.True(ShareImport.ImportText(uri).Success);
        string pngPath = Path.Combine(dir.Path, "oversized.png");
        CliResult result = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--png", pngPath, "--json" });
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result.Stdout);
        Assert.Equal("tsubasa-sharp.share.error", root.GetProperty("schema").GetString());
        Assert.Equal("E_SHARE_QR_TOO_LARGE", root.GetProperty("code").GetString());
        Assert.Contains("2331", root.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(marker, result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(marker, result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, result.Stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(pngPath));
        AssertNoAtomicTempFiles(dir.Path);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }

    [Fact]
    public async Task ShareQr_BadInputAndUsage_AreSafe_AndDoNotEchoSecrets()
    {
        using var dir = new TempDir();
        ShareProfile profile = CreateShareProfile("qr-bad");
        string uri = ShareUriCodec.Encode(profile);
        string secret = profile.Password;
        string malformed = "not-a-share-uri:" + secret;
        CliResult badText = await RunCliAsync(new[] { "share", "qr", "--uri", malformed });
        Assert.Equal(1, badText.ExitCode);
        Assert.Equal(string.Empty, badText.Stdout);
        Assert.Contains("E_SHARE_URI_InvalidScheme", badText.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, badText.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(malformed, badText.Stderr, StringComparison.Ordinal);
        CliResult badJson = await RunCliAsync(new[] { "share", "qr", "--uri", malformed, "--json" });
        Assert.Equal(1, badJson.ExitCode);
        Assert.Equal(string.Empty, badJson.Stderr);
        JsonElement badRoot = ParseJson(badJson.Stdout);
        Assert.Equal("tsubasa-sharp.share.error", badRoot.GetProperty("schema").GetString());
        Assert.Equal("E_SHARE_URI_InvalidScheme", badRoot.GetProperty("code").GetString());
        Assert.DoesNotContain(secret, badJson.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(malformed, badJson.Stdout, StringComparison.Ordinal);

        string usageSecret = "qr-usage-secret-c4e1";
        string[][] usageCases =
        {
            new[] { "share", "qr" },
            new[] { "share", "qr", "--uri", uri, "--file", Path.Combine(dir.Path, "share.txt") },
            new[] { "share", "qr", "--uri", uri, "--bogus=" + usageSecret },
            new[] { "share", "qr", "--uri", uri, "--png" },
        };
        foreach (string[] args in usageCases)
        {
            CliResult usage = await RunCliAsync(args);
            Assert.Equal(2, usage.ExitCode);
            Assert.Equal(string.Empty, usage.Stdout);
            Assert.Contains("--help", usage.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, usage.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(usageSecret, usage.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(usageSecret, usage.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("\u001b[30;107m", usage.Stdout, StringComparison.Ordinal);
        }

        string directoryPng = Path.Combine(dir.Path, "png-directory");
        Directory.CreateDirectory(directoryPng);
        CliResult directory = await RunCliAsync(new[] { "share", "qr", "--uri", uri, "--png", directoryPng, "--json" });
        Assert.Equal(1, directory.ExitCode);
        Assert.Equal(string.Empty, directory.Stderr);
        Assert.Equal("E_SHARE_QR_PNG_IS_DIRECTORY", ParseJson(directory.Stdout).GetProperty("code").GetString());
        Assert.True(Directory.Exists(directoryPng));
        Assert.DoesNotContain(secret, directory.Stdout, StringComparison.Ordinal);
        AssertNoAtomicTempFiles(dir.Path);

        CliResult help = await RunCliAsync(new[] { "share", "qr", "--help" });
        Assert.Equal(0, help.ExitCode);
        Assert.Equal(string.Empty, help.Stderr);
        Assert.Contains("tsubasa-sharp.share.qr", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("SECRET OUTPUT", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("--terminal", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("--force", help.Stdout, StringComparison.Ordinal);
    }

    private static ShareProfile CreateShareProfile(string name, string? password = null) => new()
    {
        Name = name,
        ServerHost = "127.0.0.1",
        ServerPort = 443,
        FecGeneration = 16,
        FecRepairs = 0,
        Harq = false,
        Reorder = false,
        ObfsPrefix = ObfsPrefix.Off,
        Password = password ?? SharePassword.Generate(32),
    };

    private static int GetFreeWildcardUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows()) socket.ExclusiveAddressUse = true;
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static void AssertNoAtomicTempFiles(string directory)
    {
        string[] temporaries = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Empty(temporaries);
    }
}

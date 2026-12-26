using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Share;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);

    private static string CliPath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");

    [Fact]
    public async Task SetupServer_Json_GeneratesStrictConfigAndDecodableShareUri_WithSafeStderr()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        string uriPath = Path.Combine(dir.Path, "share.txt");
        string listen = $"127.0.0.1:{port}";

        CliResult result = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", listen,
            "--name", "ops-test", "--config", configPath, "--uri-file", uriPath, "--json",
        });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result.Stdout);
        AssertJsonPropertyNames(root,
            "schema", "v", "ok", "started", "serviceManaged", "lookSiteChecked", "containsSecret",
            "configContainsSecret", "configPath", "shareUri", "uriFile", "name", "advertise", "listen", "transport",
            "fecGeneration", "fecRepairs", "harq", "reorder", "obfsPrefix", "terminalQr", "qrPng",
            "qrPngContainsSecret", "warning", "nextSteps");
        Assert.Equal("tsubasa-sharp.setup.server", root.GetProperty("schema").GetString());
        Assert.Equal("auto", root.GetProperty("transport").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.False(root.GetProperty("started").GetBoolean());
        Assert.False(root.GetProperty("serviceManaged").GetBoolean());
        Assert.False(root.GetProperty("lookSiteChecked").GetBoolean());
        Assert.False(root.GetProperty("containsSecret").GetBoolean());
        Assert.True(root.GetProperty("configContainsSecret").GetBoolean());
        Assert.Equal(Path.GetFullPath(configPath), root.GetProperty("configPath").GetString());
        Assert.Equal(Path.GetFullPath(uriPath), root.GetProperty("uriFile").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("shareUri").ValueKind);
        Assert.False(root.GetProperty("terminalQr").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("qrPng").ValueKind);
        Assert.False(root.GetProperty("qrPngContainsSecret").GetBoolean());
        Assert.Equal("ops-test", root.GetProperty("name").GetString());
        Assert.Equal(listen, root.GetProperty("advertise").GetString());
        Assert.Equal(listen, root.GetProperty("listen").GetString());
        Assert.Equal(16, root.GetProperty("fecGeneration").GetInt32());
        Assert.Equal(0, root.GetProperty("fecRepairs").GetInt32());
        Assert.False(root.GetProperty("harq").GetBoolean());
        Assert.False(root.GetProperty("reorder").GetBoolean());
        Assert.Equal("tls", root.GetProperty("obfsPrefix").GetString());
        Assert.Contains("secret", root.GetProperty("warning").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("loopback", root.GetProperty("warning").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--host", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.True(root.GetProperty("nextSteps").GetArrayLength() >= 2);

        string uri = (await File.ReadAllTextAsync(uriPath)).Trim();
        Assert.StartsWith("tsubasa-sharp://v1/share?", uri, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, result.Stderr, StringComparison.Ordinal);
        ShareImportResult imported = ShareImport.ImportText(uri);
        Assert.True(imported.Success, imported.Message);
        ShareProfile profile = imported.Profile!;
        Assert.True(Encoding.UTF8.GetByteCount(profile.Password) >= 32);
        Assert.Equal("ops-test", profile.Name);
        Assert.Equal("127.0.0.1", profile.ServerHost);
        Assert.Equal(port, profile.ServerPort);
        Assert.Equal(16, profile.FecGeneration);
        Assert.Equal(0, profile.FecRepairs);
        Assert.False(profile.Harq);
        Assert.False(profile.Reorder);
        Assert.Equal(ObfsPrefix.Tls, profile.ObfsPrefix);
        Assert.Equal(ShareProfile.DefaultPasswordEnvironmentVariable, profile.PasswordEnvironmentVariable);
        Assert.DoesNotContain(profile.Password, result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stderr, StringComparison.Ordinal);

        string configText = File.ReadAllText(configPath);
        using (JsonDocument config = JsonDocument.Parse(configText))
        {
            JsonElement configRoot = config.RootElement;
            AssertJsonPropertyNames(configRoot, "schema", "version", "mode", "transport", "listen", "advertise", "name", "password",
                "fecGeneration", "fecRepairs", "harq", "reorder", "obfsPrefix", "postQuantum", "vpn");
            Assert.Equal("tsubasa-sharp.server.config", configRoot.GetProperty("schema").GetString());
            Assert.Equal(1, configRoot.GetProperty("version").GetInt32());
            Assert.Equal("relay", configRoot.GetProperty("mode").GetString());
            Assert.Equal("auto", configRoot.GetProperty("transport").GetString());
            Assert.Equal(profile.Password, configRoot.GetProperty("password").GetString());
            Assert.Equal("127.0.0.1", configRoot.GetProperty("listen").GetProperty("host").GetString());
            Assert.Equal(port, configRoot.GetProperty("listen").GetProperty("port").GetInt32());
            Assert.Equal("127.0.0.1", configRoot.GetProperty("advertise").GetProperty("host").GetString());
            Assert.Equal(port, configRoot.GetProperty("advertise").GetProperty("port").GetInt32());
            Assert.Equal("ops-test", configRoot.GetProperty("name").GetString());
            Assert.Equal(16, configRoot.GetProperty("fecGeneration").GetInt32());
            Assert.Equal(0, configRoot.GetProperty("fecRepairs").GetInt32());
            Assert.False(configRoot.GetProperty("harq").GetBoolean());
            Assert.False(configRoot.GetProperty("reorder").GetBoolean());
            Assert.Equal("tls", configRoot.GetProperty("obfsPrefix").GetString());
            Assert.Equal("require", configRoot.GetProperty("postQuantum").GetString());
            JsonElement vpn = configRoot.GetProperty("vpn");
            Assert.Equal("userspace", vpn.GetProperty("forwarder").GetString());
            Assert.True(vpn.GetProperty("enableIpv6").GetBoolean());
            Assert.True(vpn.GetProperty("enableIcmpEcho").GetBoolean());
            Assert.Equal(new[] { "10.111.222.0/24", "fd74:7375:6261::/64" }, vpn.GetProperty("clientNetworks").EnumerateArray().Select(static e => e.GetString()).ToArray());
            Assert.Equal(new[] { "0.0.0.0/0", "::/0" }, vpn.GetProperty("allowedNetworks").EnumerateArray().Select(static e => e.GetString()).ToArray());
            Assert.Equal(new[] { "10.111.222.2", "fd74:7375:6261::2" }, vpn.GetProperty("localAddresses").EnumerateArray().Select(static e => e.GetString()).ToArray());
        }

        Assert.DoesNotContain("tsubasa-sharp://", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stderr, StringComparison.Ordinal);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(uriPath);
    }

    [Fact]
    public async Task SetupServer_UriFile_KeepsUriOutOfOutput_AndForceOverwritesSafely()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        string uriPath = Path.Combine(dir.Path, "share.txt");

        CliResult first = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--config", configPath, "--uri-file", uriPath, "--json",
        });
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(string.Empty, first.Stderr);
        Assert.DoesNotContain("tsubasa-sharp://", first.Stdout, StringComparison.Ordinal);
        JsonElement root = ParseJson(first.Stdout);
        Assert.False(root.GetProperty("containsSecret").GetBoolean());
        Assert.True(root.GetProperty("configContainsSecret").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("shareUri").ValueKind);
        Assert.Equal(Path.GetFullPath(uriPath), root.GetProperty("uriFile").GetString());
        Assert.False(root.GetProperty("started").GetBoolean());

        string oldUri = File.ReadAllText(uriPath).Trim();
        string oldConfig = File.ReadAllText(configPath);
        string oldPassword = ReadConfigPassword(oldConfig);
        Assert.DoesNotContain(oldUri, first.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(oldUri, first.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(oldPassword, first.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(oldPassword, first.Stderr, StringComparison.Ordinal);
        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        Assert.Equal(oldPassword, imported.Profile!.Password);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(uriPath);

        CliResult refused = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--config", configPath, "--uri-file", uriPath, "--json",
        });
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal(string.Empty, refused.Stderr);
        Assert.DoesNotContain("tsubasa-sharp://", refused.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(oldPassword, refused.Stdout, StringComparison.Ordinal);
        JsonElement refusedRoot = ParseJson(refused.Stdout);
        AssertJsonPropertyNames(refusedRoot, "schema", "v", "ok", "started", "code", "message");
        Assert.Equal("tsubasa-sharp.setup.server.error", refusedRoot.GetProperty("schema").GetString());
        Assert.False(refusedRoot.GetProperty("ok").GetBoolean());
        Assert.False(refusedRoot.GetProperty("started").GetBoolean());
        Assert.Equal("E_SETUP_CONFIG_EXISTS", refusedRoot.GetProperty("code").GetString());
        Assert.Equal(oldConfig, File.ReadAllText(configPath));
        Assert.Equal(oldUri, File.ReadAllText(uriPath).Trim());

        string secondConfig = Path.Combine(dir.Path, "server-second.json");
        CliResult uriExists = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--config", secondConfig, "--uri-file", uriPath,
        });
        Assert.Equal(1, uriExists.ExitCode);
        Assert.Equal(string.Empty, uriExists.Stdout);
        Assert.Contains("E_SETUP_URI_FILE_EXISTS", uriExists.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(oldUri, uriExists.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(oldUri, uriExists.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(secondConfig));

        CliResult forced = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--config", configPath, "--uri-file", uriPath, "--force", "--json",
        });
        Assert.Equal(0, forced.ExitCode);
        Assert.Equal(string.Empty, forced.Stderr);
        Assert.DoesNotContain("tsubasa-sharp://", forced.Stdout, StringComparison.Ordinal);
        string newUri = File.ReadAllText(uriPath).Trim();
        Assert.NotEqual(oldUri, newUri);
        ShareImportResult forcedImport = ShareImport.ImportFile(uriPath);
        Assert.True(forcedImport.Success, forcedImport.Message);
        Assert.Equal(ReadConfigPassword(File.ReadAllText(configPath)), forcedImport.Profile!.Password);
        Assert.NotEqual(oldPassword, forcedImport.Profile.Password);
        AssertOwnerOnly(configPath);
        AssertOwnerOnly(uriPath);
    }

    [Fact]
    public async Task SetupServer_Text_WarnsBeforeShareUri_AndRejectsUsageWithoutEchoingInput()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        CliResult text = await RunCliAsync(new[] { "setup", "server", "--port", port.ToString(), "--config", configPath });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        Assert.DoesNotContain("tsubasa-sharp://", text.Stderr, StringComparison.Ordinal);
        string[] lines = text.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int warningIndex = Array.FindIndex(lines, line => line.StartsWith("warning: ", StringComparison.Ordinal));
        int uriIndex = Array.FindIndex(lines, line => line.StartsWith("shareUri: ", StringComparison.Ordinal));
        Assert.True(warningIndex >= 0 && uriIndex > warningIndex, text.Stdout);
        Assert.Contains(lines, line => line == "started: false");
        Assert.Contains(lines, line => line == "lookSiteChecked: false");
        Assert.Contains(lines, line => line == "containsSecret: true");
        string uri = lines[uriIndex]["shareUri: ".Length..].Trim();
        Assert.True(ShareImport.ImportText(uri).Success);

        var badCases = new[]
        {
            new[] { "setup", "server", "--port", "0", "--config", Path.Combine(dir.Path, "bad-port.json") },
            new[] { "setup", "server", "--port", "1234", "--listen", "not-an-ip:1234", "--config", Path.Combine(dir.Path, "bad-listen.json") },
            new[] { "setup", "server", "--port", "1234", "--host", "bad host", "--config", Path.Combine(dir.Path, "bad-host.json") },
            new[] { "setup", "server", "--port", "1234", "--name", " bad-name-secret-77f9 ", "--config", Path.Combine(dir.Path, "bad-name.json") },
            new[] { "setup", "server", "--port", "1234", "--unknown-option=bad-option-secret-3a2c", "--config", Path.Combine(dir.Path, "bad-option.json") },
        };
        foreach (string[] args in badCases)
        {
            CliResult usage = await RunCliAsync(args);
            Assert.Equal(2, usage.ExitCode);
            Assert.Equal(string.Empty, usage.Stdout);
            Assert.Contains("--help", usage.Stderr);
            Assert.DoesNotContain("secret-77f9", usage.Stderr);
            Assert.DoesNotContain("secret-3a2c", usage.Stderr);
            Assert.DoesNotContain("secret-77f9", usage.Stdout);
            Assert.DoesNotContain("secret-3a2c", usage.Stdout);
        }
        Assert.False(File.Exists(Path.Combine(dir.Path, "bad-port.json")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "bad-listen.json")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "bad-host.json")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "bad-name.json")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "bad-option.json")));

        string samePath = Path.Combine(dir.Path, "same.json");
        CliResult conflict = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--config", samePath, "--uri-file", samePath, "--json",
        });
        Assert.Equal(1, conflict.ExitCode);
        Assert.Equal(string.Empty, conflict.Stderr);
        Assert.DoesNotContain("tsubasa-sharp://", conflict.Stdout, StringComparison.Ordinal);
        JsonElement conflictRoot = ParseJson(conflict.Stdout);
        Assert.Equal("E_SETUP_PATH_CONFLICT", conflictRoot.GetProperty("code").GetString());
        Assert.False(File.Exists(samePath));
    }

    [Fact]
    public async Task ShareInspectAndExport_RedactSecrets_AndReturnStableSafeErrors()
    {
        using var dir = new TempDir();
        var profile = new ShareProfile
        {
            Name = "inspect-test",
            ServerHost = "127.0.0.1",
            ServerPort = 443,
            FecGeneration = 16,
            FecRepairs = 0,
            Harq = false,
            Reorder = false,
            ObfsPrefix = ObfsPrefix.Off,
            Carrier = CarrierSelectionMode.FakeTcp,
            Password = SharePassword.Generate(32),
        };
        string uri = ShareUriCodec.Encode(profile);
        string secret = profile.Password;
        string uriPath = Path.Combine(dir.Path, "share.txt");
        await File.WriteAllTextAsync(uriPath, uri + "\n");

        CliResult text = await RunCliAsync(new[] { "share", "inspect", "--uri", uri });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        Assert.Contains("Tsubasa-Sharp share profile (secret-free)", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("Name: inspect-test", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("Server: 127.0.0.1:443", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("Carrier: fake-tcp", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("Password: <redacted>", text.Stdout, StringComparison.Ordinal);
        Assert.Contains("Notice: ", text.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, text.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, text.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", text.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", text.Stderr, StringComparison.Ordinal);

        CliResult json = await RunCliAsync(new[] { "share", "inspect", "--file", uriPath, "--json" });
        Assert.Equal(0, json.ExitCode);
        Assert.Equal(string.Empty, json.Stderr);
        Assert.DoesNotContain(secret, json.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, json.Stdout, StringComparison.Ordinal);
        JsonElement root = ParseJson(json.Stdout);
        Assert.Equal("tsubasa-sharp.share.export", root.GetProperty("schema").GetString());
        Assert.Equal(ShareExport.SchemaVersion, root.GetProperty("schemaVersion").GetInt32());
        Assert.False(root.GetProperty("containsSecret").GetBoolean());
        Assert.False(root.GetProperty("encrypted").GetBoolean());
        Assert.Equal("inspect-test", root.GetProperty("profile").GetProperty("name").GetString());
        Assert.Equal("127.0.0.1", root.GetProperty("profile").GetProperty("host").GetString());
        Assert.Equal(443, root.GetProperty("profile").GetProperty("port").GetInt32());
        Assert.Equal("fake-tcp", root.GetProperty("profile").GetProperty("carrier").GetString());
        Assert.True(ShareExport.TryVerifyJson(json.Stdout, out ShareExportError verifyError), verifyError.ToString());

        CliResult export = await RunCliAsync(new[] { "share", "export", "--uri", uri, "--json" });
        Assert.Equal(0, export.ExitCode);
        Assert.Equal(string.Empty, export.Stderr);
        Assert.Equal(json.Stdout, export.Stdout);

        string malformed = "not-a-share-uri:" + secret;
        CliResult badText = await RunCliAsync(new[] { "share", "inspect", "--uri", malformed });
        Assert.Equal(1, badText.ExitCode);
        Assert.Equal(string.Empty, badText.Stdout);
        Assert.Contains("E_SHARE_URI_InvalidScheme", badText.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, badText.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(malformed, badText.Stderr, StringComparison.Ordinal);

        CliResult badJson = await RunCliAsync(new[] { "share", "inspect", "--uri", malformed, "--json" });
        Assert.Equal(1, badJson.ExitCode);
        Assert.Equal(string.Empty, badJson.Stderr);
        Assert.DoesNotContain(secret, badJson.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(malformed, badJson.Stdout, StringComparison.Ordinal);
        JsonElement badRoot = ParseJson(badJson.Stdout);
        AssertJsonPropertyNames(badRoot, "schema", "v", "ok", "code", "importError", "uriError", "message");
        Assert.Equal("tsubasa-sharp.share.error", badRoot.GetProperty("schema").GetString());
        Assert.Equal(1, badRoot.GetProperty("v").GetInt32());
        Assert.False(badRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("E_SHARE_URI_InvalidScheme", badRoot.GetProperty("code").GetString());
        Assert.Equal("InvalidUri", badRoot.GetProperty("importError").GetString());
        Assert.Equal("InvalidScheme", badRoot.GetProperty("uriError").GetString());
        Assert.NotEmpty(badRoot.GetProperty("message").GetString()!);

        CliResult missingFile = await RunCliAsync(new[] { "share", "inspect", "--file", Path.Combine(dir.Path, "missing.txt"), "--json" });
        Assert.Equal(1, missingFile.ExitCode);
        Assert.Equal(string.Empty, missingFile.Stderr);
        JsonElement missingRoot = ParseJson(missingFile.Stdout);
        Assert.Equal("E_SHARE_IMPORT_IoFailure", missingRoot.GetProperty("code").GetString());
        Assert.Equal("IoFailure", missingRoot.GetProperty("importError").GetString());

        string usageSecret = "usage-uri-secret-91cc";
        CliResult both = await RunCliAsync(new[] { "share", "inspect", "--uri", uri, "--file", uriPath });
        Assert.Equal(2, both.ExitCode);
        Assert.Equal(string.Empty, both.Stdout);
        Assert.Contains("--help", both.Stderr);
        Assert.DoesNotContain(secret, both.Stderr, StringComparison.Ordinal);
        CliResult unknown = await RunCliAsync(new[] { "share", "inspect", "--uri", uri, "--bogus=" + usageSecret });
        Assert.Equal(2, unknown.ExitCode);
        Assert.DoesNotContain(usageSecret, unknown.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(usageSecret, unknown.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Serve_StrictConfigErrors_ExitOneWithoutWritingStateOrLeakingSecrets()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, port);
        string valid = File.ReadAllText(configPath);
        string password = profile.Password;
        Assert.Equal(password, ReadConfigPassword(valid));

        string extraMarker = "extra-config-secret-51ab";
        string duplicateMarker = "duplicate-config-secret-b7e3";
        string shortMarker = "short-config-secret-0c92";
        string trimmed = valid.TrimEnd();
        string unknown = trimmed[..^1] + ",\"extra\":\"" + extraMarker + "\"}";
        string duplicate = "{\"password\":\"" + duplicateMarker + "\"," + trimmed[1..];
        string missing = trimmed.Replace(",\"obfsPrefix\":\"tls\"", string.Empty, StringComparison.Ordinal);
        Assert.NotEqual(trimmed, missing);
        string shortPassword = trimmed.Replace(password, "short-" + shortMarker, StringComparison.Ordinal);
        Assert.NotEqual(trimmed, shortPassword);
        string malformed = "{\"password\":\"" + shortMarker;

        (string Name, string Json, string Expected)[] cases =
        [
            ("unknown", unknown, "unknown property"),
            ("duplicate", duplicate, "duplicate property"),
            ("missing", missing, "missing required property 'obfsPrefix'"),
            ("short", shortPassword, "PasswordTooShort"),
            ("malformed", malformed, "not valid JSON"),
        ];
        foreach ((string name, string json, string expected) in cases)
        {
            string badConfig = Path.Combine(dir.Path, "bad-" + name + ".json");
            string badState = Path.Combine(dir.Path, "bad-" + name + "-state.json");
            await File.WriteAllTextAsync(badConfig, json);
            CliResult result = await RunCliAsync(new[] { "serve", "--config", badConfig, "--state-file", badState });
            Assert.Equal(1, result.ExitCode);
            Assert.Equal(string.Empty, result.Stdout);
            Assert.Contains("E_SERVER_CONFIG_INVALID", result.Stderr, StringComparison.Ordinal);
            Assert.Contains(expected, result.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(password, result.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(password, result.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(extraMarker, result.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(duplicateMarker, result.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(shortMarker, result.Stderr, StringComparison.Ordinal);
            Assert.False(File.Exists(badState));
        }

        string missingConfig = Path.Combine(dir.Path, "does-not-exist.json");
        string missingState = Path.Combine(dir.Path, "missing-state.json");
        CliResult missingResult = await RunCliAsync(new[] { "serve", "--config", missingConfig, "--state-file", missingState });
        Assert.Equal(1, missingResult.ExitCode);
        Assert.Equal(string.Empty, missingResult.Stdout);
        Assert.Contains("E_SERVER_CONFIG_NOT_FOUND", missingResult.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(missingState));
    }

    [Theory]
    [InlineData("\"fecRepairs\":0", "\"fecRepairs\":1")]
    [InlineData("\"reorder\":false", "\"reorder\":true")]
    [InlineData("\"fecGeneration\":16", "\"fecGeneration\":8")]
    public async Task Serve_NonRelayTunnelSettings_AreRejectedNotSilentlyIgnored(string oldValue, string newValue)
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, port);
        string text = File.ReadAllText(configPath);
        Assert.Contains(oldValue, text, StringComparison.Ordinal);
        await File.WriteAllTextAsync(configPath, text.Replace(oldValue, newValue, StringComparison.Ordinal));
        string badState = Path.Combine(dir.Path, "unsupported-state.json");

        CliResult result = await RunCliAsync(new[] { "serve", "--config", configPath, "--state-file", badState });

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("E_SERVE_PROFILE_UNSUPPORTED", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("does not apply FEC, HARQ or reorder", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(badState));
    }

    [Fact]
    public async Task Serve_RunningStateIsStatusRunning_AndKilledProcessIsNeverReportedHealthyOrRunning()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, port);
        string statePath = Path.Combine(dir.Path, "run", "status.json");

        await using var serve = new RunningCli(new[] { "serve", "--config", configPath, "--state-file", statePath });
        JsonElement state = await WaitForStateFileAsync(statePath, "running", serve);
        AssertJsonPropertyNames(state, "schema", "version", "state", "updatedAt", "pid", "processStartTimeUtc", "listen", "health");
        Assert.Equal("tsubasa-sharp.service-state", state.GetProperty("schema").GetString());
        Assert.Equal(1, state.GetProperty("version").GetInt32());
        Assert.Equal(serve.Id, state.GetProperty("pid").GetInt32());
        Assert.EndsWith("Z", state.GetProperty("updatedAt").GetString());
        Assert.EndsWith("Z", state.GetProperty("processStartTimeUtc").GetString());
        Assert.Equal($"127.0.0.1:{port}", state.GetProperty("listen").GetString());
        Assert.Equal("unknown", state.GetProperty("health").GetString());

        CliResult status = await RunCliAsync(new[] { "status", "--json", "--state-file", statePath });
        Assert.Equal(0, status.ExitCode);
        Assert.Equal(string.Empty, status.Stderr);
        JsonElement statusRoot = ParseJson(status.Stdout);
        Assert.Equal("running", statusRoot.GetProperty("state").GetString());
        Assert.Equal("unknown", statusRoot.GetProperty("health").GetString());
        Assert.Equal("none", statusRoot.GetProperty("healthSource").GetString());
        Assert.False(statusRoot.GetProperty("stale").GetBoolean());
        Assert.Equal("state_file_reports_running", statusRoot.GetProperty("reason").GetString());
        JsonElement stateEvidence = FindEvidence(statusRoot, "state-file");
        Assert.Equal("valid", stateEvidence.GetProperty("status").GetString());
        Assert.Equal("running", stateEvidence.GetProperty("reportedState").GetString());
        JsonElement processEvidence = FindEvidence(statusRoot, "process");
        Assert.Equal("alive", processEvidence.GetProperty("status").GetString());
        Assert.Equal(serve.Id, processEvidence.GetProperty("pid").GetInt32());
        Assert.Equal("not-checked", FindEvidence(statusRoot, "listener").GetProperty("status").GetString());
        Assert.Equal("unsupported", FindEvidence(statusRoot, "service-manager").GetProperty("status").GetString());
        Assert.DoesNotContain(profile.Password, status.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", status.Stdout, StringComparison.Ordinal);

        await serve.StopHardAsync();
        string stdout = await serve.Stdout;
        string stderr = await serve.Stderr;
        Assert.Equal(string.Empty, stdout);
        Assert.DoesNotContain(profile.Password, stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("secret=", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", stderr, StringComparison.Ordinal);

        CliResult afterKill = await RunCliAsync(new[] { "status", "--json", "--state-file", statePath });
        Assert.Equal(0, afterKill.ExitCode);
        Assert.Equal(string.Empty, afterKill.Stderr);
        JsonElement afterRoot = ParseJson(afterKill.Stdout);
        Assert.Equal("unknown", afterRoot.GetProperty("state").GetString());
        Assert.Equal("unknown", afterRoot.GetProperty("health").GetString());
        Assert.Equal("none", afterRoot.GetProperty("healthSource").GetString());
        Assert.False(afterRoot.GetProperty("stale").GetBoolean());
        Assert.Equal("process_not_running", afterRoot.GetProperty("reason").GetString());
        Assert.Equal("not-found", FindEvidence(afterRoot, "process").GetProperty("status").GetString());
        Assert.Equal("not-checked", FindEvidence(afterRoot, "listener").GetProperty("status").GetString());
    }

    [Fact]
    public async Task SetupServe_GeneratedConfig_CarriesLoopbackSocks5EchoEndToEnd()
    {
        using var dir = new TempDir();
        int serverPort = GetFreeUdpPort();
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, serverPort);
        string statePath = Path.Combine(dir.Path, "e2e-state.json");
        await using var serve = new RunningCli(new[] { "serve", "--config", configPath, "--state-file", statePath });
        await WaitForStateFileAsync(statePath, "running", serve);

        await using var echo = new EchoServer();
        byte[] psk = PasswordKeyDerivation.DerivePsk(profile.Password);
        using ObfsCodec? obfs = profile.ObfsPrefix switch
        {
            ObfsPrefix.Tls => new ObfsCodec(psk, ObfsPrefixStyle.TlsRecord),
            ObfsPrefix.Random => new ObfsCodec(psk, ObfsPrefixStyle.Random),
            _ => null,
        };
        int proxyPort = GetFreeTcpPort();
        using var proxyCts = new CancellationTokenSource();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, proxyPort), new IPEndPoint(IPAddress.Loopback, serverPort), psk, proxyCts.Token, obfs: obfs, carrier: profile.Carrier));
        int proxyExit = -1;
        Exception? proxyError = null;
        try
        {
            TcpClient? client = null;
            DateTime deadline = DateTime.UtcNow + StartupTimeout;
            while (client is null)
            {
                if (proxyTask.IsCompleted)
                    throw new Xunit.Sdk.XunitException($"RunSocks5Async exited before accepting connections: {await proxyTask}");
                try
                {
                    client = await ConnectSocks5Async(proxyPort, echo.Port);
                }
                catch (SocketException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50);
                }
            }
            using (client)
            {
                NetworkStream stream = client.GetStream();
                byte[] payload = new byte[4096];
                for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 29) + 7);
                using var ioCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await stream.WriteAsync(payload, ioCts.Token);
                byte[] echoed = new byte[payload.Length];
                await stream.ReadExactlyAsync(echoed, ioCts.Token);
                Assert.Equal(payload, echoed);
            }

            CliResult afterTraffic = await RunCliAsync(new[] { "status", "--json", "--state-file", statePath });
            Assert.Equal(0, afterTraffic.ExitCode);
            Assert.Equal(string.Empty, afterTraffic.Stderr);
            JsonElement afterRoot = ParseJson(afterTraffic.Stdout);
            Assert.Equal("running", afterRoot.GetProperty("state").GetString());
            Assert.Equal("unknown", afterRoot.GetProperty("health").GetString());
            Assert.DoesNotContain(profile.Password, afterTraffic.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            proxyCts.Cancel();
            try { proxyExit = await proxyTask.WaitAsync(StartupTimeout); }
            catch (Exception ex) { proxyError = ex; }
        }
        Assert.Null(proxyError);
        Assert.Equal(0, proxyExit);

        await serve.StopHardAsync();
        Assert.Equal(string.Empty, await serve.Stdout);
        string stderr = await serve.Stderr;
        Assert.DoesNotContain(profile.Password, stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Serve_Cancellation_WritesStoppedState_AndStatusReportsStopped()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, port);
        string statePath = Path.Combine(dir.Path, "status.json");
        using var cts = new CancellationTokenSource();
        Task<int>? serveTask = null;
        try
        {
            serveTask = ServeCommand.RunAsync(new[] { "--config", configPath, "--state-file", statePath }, cts.Token);
            JsonElement running = await WaitForStateFileAsync(statePath, "running", serveTask: serveTask);
            Assert.Equal(Environment.ProcessId, running.GetProperty("pid").GetInt32());

            CliResult before = await RunCliAsync(new[] { "status", "--json", "--state-file", statePath });
            Assert.Equal(0, before.ExitCode);
            Assert.Equal("running", ParseJson(before.Stdout).GetProperty("state").GetString());

            cts.Cancel();
            int exitCode = await serveTask.WaitAsync(StartupTimeout);
            Assert.Equal(0, exitCode);
            serveTask = null;

            string stoppedText = await File.ReadAllTextAsync(statePath);
            using (JsonDocument stoppedDoc = JsonDocument.Parse(stoppedText))
            {
                JsonElement stopped = stoppedDoc.RootElement;
                AssertJsonPropertyNames(stopped, "schema", "version", "state", "updatedAt", "listen", "health");
                Assert.Equal("stopped", stopped.GetProperty("state").GetString());
                Assert.False(stopped.TryGetProperty("pid", out _));
                Assert.False(stopped.TryGetProperty("processStartTimeUtc", out _));
                Assert.Equal("unknown", stopped.GetProperty("health").GetString());
                Assert.EndsWith("Z", stopped.GetProperty("updatedAt").GetString());
            }
            AssertOwnerOnly(statePath);

            CliResult after = await RunCliAsync(new[] { "status", "--json", "--state-file", statePath });
            Assert.Equal(0, after.ExitCode);
            Assert.Equal(string.Empty, after.Stderr);
            Assert.DoesNotContain(profile.Password, after.Stdout, StringComparison.Ordinal);
            JsonElement afterRoot = ParseJson(after.Stdout);
            Assert.Equal("stopped", afterRoot.GetProperty("state").GetString());
            Assert.Equal("unknown", afterRoot.GetProperty("health").GetString());
            Assert.Equal("none", afterRoot.GetProperty("healthSource").GetString());
            Assert.False(afterRoot.GetProperty("stale").GetBoolean());
            Assert.Equal("state_file_stopped", afterRoot.GetProperty("reason").GetString());
            JsonElement stateEvidence = FindEvidence(afterRoot, "state-file");
            Assert.Equal("valid", stateEvidence.GetProperty("status").GetString());
            Assert.Equal("stopped", stateEvidence.GetProperty("reportedState").GetString());
            Assert.Equal("not-checked", FindEvidence(afterRoot, "process").GetProperty("status").GetString());
            Assert.Equal("not-checked", FindEvidence(afterRoot, "listener").GetProperty("status").GetString());
        }
        finally
        {
            cts.Cancel();
            if (serveTask is not null)
            {
                try { await serveTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception) { }
            }
        }
    }

    [Fact]
    public async Task Serve_WindowsService_OutsideScmFailsClearlyWithoutStateOrSecrets()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, port);
        string statePath = Path.Combine(dir.Path, "status.json");

        CliResult result = await RunCliAsync(new[]
        {
            "serve", "--config", configPath, "--state-file", statePath, "--windows-service",
        });
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("E_WINDOWS_SERVICE_NOT_SCM", result.Stderr, StringComparison.Ordinal);
            Assert.Contains("Service Control Manager", result.Stderr, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("E_WINDOWS_SERVICE_UNSUPPORTED", result.Stderr, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(profile.Password, result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(statePath));
    }

    [Fact]
    public void Serve_Parse_WindowsServiceFlagIsOptInAndStrict()
    {
        string config = Path.GetFullPath("server.json");
        string state = Path.GetFullPath("status.json");
        ServeOptions plain = ServeCommand.Parse(new[] { "--config", config, "--state-file", state });
        Assert.False(plain.WindowsService);
        ServeOptions service = ServeCommand.Parse(new[] { "--config", config, "--state-file", state, "--windows-service" });
        Assert.True(service.WindowsService);
        Assert.Equal(config, service.ConfigPath);
        Assert.Equal(state, service.StateFile);
        Assert.Throws<CommandLineException>(() => ServeCommand.Parse(new[] { "--config", config, "--windows-service=true" }));
        Assert.Throws<CommandLineException>(() => ServeCommand.Parse(new[] { "--config", config, "--windows-service", "--windows-service" }));
    }

    [Fact]
    public async Task WindowsServiceFiles_GrantServiceAndAdminAccess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        (string configPath, _) = await SetupServerAsync(dir.Path, port);
        string statePath = Path.Combine(dir.Path, "status.json");
        ServiceStateFile.WriteStopped(statePath, "127.0.0.1:" + port);

        AssertWindowsServiceAcl(configPath, allowBuiltinUsersRead: false);
        AssertWindowsServiceAcl(statePath, allowBuiltinUsersRead: true);
    }

    [Fact]
    public async Task Serve_StateWriteFailure_StopsRelayAndReportsErrorWithoutState()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, port);
        string stateDirectory = Path.Combine(dir.Path, "state-is-directory");
        Directory.CreateDirectory(stateDirectory);

        CliResult result = await RunCliAsync(new[] { "serve", "--config", configPath, "--state-file", stateDirectory });
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("E_STATE_WRITE_FAILED", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("secret=", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", result.Stderr, StringComparison.Ordinal);
        Assert.True(Directory.Exists(stateDirectory));

        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows()) probe.ExclusiveAddressUse = true;
        probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
    }

    [Fact]
    public async Task Serve_OccupiedUdpPort_FailsWithoutWritingRunningState()
    {
        using var dir = new TempDir();
        using var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows()) occupied.ExclusiveAddressUse = true;
        occupied.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)occupied.LocalEndPoint!).Port;
        (string configPath, ShareProfile profile) = await SetupServerAsync(dir.Path, port);
        string statePath = Path.Combine(dir.Path, "status.json");

        CliResult result = await RunCliAsync(new[] { "serve", "--config", configPath, "--state-file", statePath });
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("E_SERVE_LISTEN_FAILED", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(profile.Password, result.Stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(statePath));
    }

    [Fact]
    public async Task SetupServer_DefaultPreset_IsRecommendedAndRoundTripsShareAndConfig()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "server.json");
        string uriPath = Path.Combine(dir.Path, "share.txt");

        CliResult result = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"127.0.0.1:{port}",
            "--config", configPath, "--uri-file", uriPath, "--json",
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result.Stdout);
        Assert.Equal("recommended-v1", root.GetProperty("name").GetString());
        Assert.Equal("auto", root.GetProperty("transport").GetString());
        Assert.Equal("tls", root.GetProperty("obfsPrefix").GetString());
        Assert.Equal(16, root.GetProperty("fecGeneration").GetInt32());
        Assert.Equal(0, root.GetProperty("fecRepairs").GetInt32());
        Assert.False(root.GetProperty("harq").GetBoolean());
        Assert.False(root.GetProperty("reorder").GetBoolean());
        Assert.False(root.GetProperty("lookSiteChecked").GetBoolean());
        Assert.Contains("recommended preset", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.Contains("postQuantum=require", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.Contains(root.GetProperty("nextSteps").EnumerateArray(), step =>
            step.GetString()!.Contains("Relay stream mode does not apply profile FEC, HARQ, or reorder", StringComparison.Ordinal));

        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        ShareProfile share = imported.Profile!;
        Assert.Equal(ClientPresets.Create(ClientPreset.Recommended, "127.0.0.1", port), share.ToClientProfile());
        Assert.Equal(ObfsPrefix.Tls, share.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, share.Carrier);
        Assert.Null(share.LookName);

        ServerConfigFile config = ServerConfigFile.Load(configPath);
        Assert.Equal(PostQuantumPolicy.Required, config.PostQuantum);
        Assert.Equal(ObfsPrefix.Tls, config.Profile.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, config.Transport);
        Assert.Equal(share.Password, config.Profile.Password);
        Assert.Null(config.LookSite);
        Assert.Equal(share.ToClientProfile(), config.Profile.ToClientProfile());
        using JsonDocument raw = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal("tls", raw.RootElement.GetProperty("obfsPrefix").GetString());
        Assert.Equal("require", raw.RootElement.GetProperty("postQuantum").GetString());
        Assert.False(raw.RootElement.TryGetProperty("lookSite", out _));
    }

    [Fact]
    public async Task SetupServer_UpstreamCompatiblePreset_RestoresBaselineAndOmitsOpportunisticPq()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "basic.json");
        string uriPath = Path.Combine(dir.Path, "basic-share.txt");

        CliResult result = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"127.0.0.1:{port}",
            "--preset", "basic", "--config", configPath, "--uri-file", uriPath, "--json",
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result.Stdout);
        Assert.Equal("basic-v1", root.GetProperty("name").GetString());
        Assert.Equal("off", root.GetProperty("obfsPrefix").GetString());
        Assert.Equal("auto", root.GetProperty("transport").GetString());
        Assert.Contains("upstream-compatible preset", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.Contains("postQuantum=auto", root.GetProperty("warning").GetString(), StringComparison.Ordinal);

        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        ShareProfile share = imported.Profile!;
        Assert.Equal(ClientPresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", port), share.ToClientProfile());
        Assert.Equal(ObfsPrefix.Off, share.ObfsPrefix);
        Assert.Null(share.LookName);
        Assert.Equal(CarrierSelectionMode.Auto, share.Carrier);

        ServerConfigFile config = ServerConfigFile.Load(configPath);
        Assert.Equal(PostQuantumPolicy.Opportunistic, config.PostQuantum);
        Assert.Equal(ObfsPrefix.Off, config.Profile.ObfsPrefix);
        Assert.Null(config.LookSite);
        Assert.Equal(share.ToClientProfile(), config.Profile.ToClientProfile());
        using JsonDocument raw = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal("off", raw.RootElement.GetProperty("obfsPrefix").GetString());
        Assert.False(raw.RootElement.TryGetProperty("postQuantum", out _));
    }

    [Fact]
    public async Task SetupServer_RecommendedLookSite_DisablesObfsAndRecordsRequirement()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "look.json");
        string uriPath = Path.Combine(dir.Path, "look-share.txt");

        CliResult result = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"127.0.0.1:{port}",
            "--look-site", "localhost:443", "--config", configPath, "--uri-file", uriPath, "--json",
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result.Stdout);
        Assert.Equal("recommended-v1", root.GetProperty("name").GetString());
        Assert.Equal("auto", root.GetProperty("transport").GetString());
        Assert.Equal("off", root.GetProperty("obfsPrefix").GetString());
        Assert.False(root.GetProperty("lookSiteChecked").GetBoolean());
        Assert.Contains("QUIC look", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.Contains("did not probe", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.Contains(root.GetProperty("nextSteps").EnumerateArray(), step =>
            step.GetString()!.Contains("did not add a fallback", StringComparison.OrdinalIgnoreCase));

        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        ShareProfile share = imported.Profile!;
        Assert.Equal(ObfsPrefix.Off, share.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, share.Carrier);
        Assert.Equal("localhost", share.LookName);
        Assert.Equal(ClientPresets.Create(ClientPreset.Recommended, "127.0.0.1", port, lookName: "localhost"), share.ToClientProfile());

        ServerConfigFile config = ServerConfigFile.Load(configPath);
        Assert.Equal(PostQuantumPolicy.Required, config.PostQuantum);
        Assert.Equal(CarrierSelectionMode.Auto, config.Transport);
        Assert.Equal(ObfsPrefix.Off, config.Profile.ObfsPrefix);
        Assert.NotNull(config.LookSite);
        Assert.Equal(443, config.LookSite!.Port);
        Assert.True(IPAddress.IsLoopback(config.LookSite.Address));
        using JsonDocument raw = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Equal("off", raw.RootElement.GetProperty("obfsPrefix").GetString());
        Assert.Equal("require", raw.RootElement.GetProperty("postQuantum").GetString());
        Assert.EndsWith(":443", raw.RootElement.GetProperty("lookSite").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupServer_ExplicitPostQuantumOverride_IsHonoredAndVisible()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();

        foreach ((string pq, PostQuantumPolicy expected, string? serialized) in new[]
        {
            ("auto", PostQuantumPolicy.Opportunistic, (string?)null),
            ("off", PostQuantumPolicy.Disabled, "off"),
        })
        {
            string configPath = Path.Combine(dir.Path, "server-" + pq + ".json");
            string uriPath = Path.Combine(dir.Path, "share-" + pq + ".txt");
            CliResult result = await RunCliAsync(new[]
            {
                "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", configPath,
                "--uri-file", uriPath, "--pq", pq, "--json",
            });
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(string.Empty, result.Stderr);
            JsonElement root = ParseJson(result.Stdout);
            Assert.Contains("recommended preset", root.GetProperty("warning").GetString(), StringComparison.Ordinal);
            Assert.Contains("postQuantum=" + pq, root.GetProperty("warning").GetString(), StringComparison.Ordinal);

            ServerConfigFile config = ServerConfigFile.Load(configPath);
            Assert.Equal(expected, config.PostQuantum);
            Assert.Equal(ObfsPrefix.Tls, config.Profile.ObfsPrefix);
            using JsonDocument raw = JsonDocument.Parse(File.ReadAllText(configPath));
            if (serialized is null)
                Assert.False(raw.RootElement.TryGetProperty("postQuantum", out _));
            else
                Assert.Equal(serialized, raw.RootElement.GetProperty("postQuantum").GetString());
            ShareImportResult imported = ShareImport.ImportFile(uriPath);
            Assert.True(imported.Success, imported.Message);
            Assert.Equal(ObfsPrefix.Tls, imported.Profile!.ObfsPrefix);
        }
    }

    [Fact]
    public async Task SetupServer_RejectsInvalidPresetLookAndPostQuantumCombinations()
    {
        using var dir = new TempDir();
        string[][] badCases =
        {
            new[] { "setup", "server", "--port", "443", "--look-site", "192.0.2.7:443" },
            new[] { "setup", "server", "--port", "443", "--look-site", "localhost:443", "--preset", "upstream-compatible" },
            new[] { "setup", "server", "--port", "443", "--look-site", "localhost:443", "--transport", "fake-tcp" },
            new[] { "setup", "server", "--port", "443", "--look-site", "localhost:443", "--pq", "off" },
            new[] { "setup", "server", "--port", "443", "--look-site", "localhost:0" },
            new[] { "setup", "server", "--port", "443", "--look-site", "[::1]:443" },
            new[] { "setup", "server", "--port", "443", "--preset", "legacy" },
            new[] { "setup", "server", "--port", "443", "--pq", "always" },
        };
        for (int i = 0; i < badCases.Length; i++)
        {
            string configPath = Path.Combine(dir.Path, "bad-" + i + ".json");
            string[] args = badCases[i].Concat(new[] { "--config", configPath }).ToArray();
            CliResult result = await RunCliAsync(args);
            Assert.True(result.ExitCode == 2, $"case {i}: exit {result.ExitCode}: {result.Stderr}");
            Assert.Equal(string.Empty, result.Stdout);
            Assert.Contains("--help", result.Stderr, StringComparison.Ordinal);
            Assert.False(File.Exists(configPath), $"case {i} unexpectedly wrote config");
        }
    }

    [Fact]
    public async Task SetupServer_Text_ReportsRecommendedFields()
    {
        using var dir = new TempDir();
        int port = GetFreeUdpPort();
        string configPath = Path.Combine(dir.Path, "text.json");
        CliResult result = await RunCliAsync(new[] { "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--config", configPath, "--uri-file", Path.Combine(dir.Path, "share.txt") });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.Contains("name: recommended-v1", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("harq: false", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("reorder: false", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("obfsPrefix: tls", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("postQuantum=require", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("tsubasa-sharp://", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_CoversSetupServeShare_AndPreservesLegacyCommands()
    {
        CliResult general = await RunCliAsync(new[] { "--help" });
        Assert.Equal(0, general.ExitCode);
        Assert.Equal(string.Empty, general.Stderr);
        Assert.Contains("tsubasa-sharp setup server --port PORT", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp serve --config PATH", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp share inspect", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp share export", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp share qr", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp client ", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp server ", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp relay ", general.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp socks5 ", general.Stdout, StringComparison.Ordinal);

        CliResult setupHelp = await RunCliAsync(new[] { "setup", "server", "--help" });
        Assert.Equal(0, setupHelp.ExitCode);
        Assert.Equal(string.Empty, setupHelp.Stderr);
        Assert.Contains("tsubasa-sharp.setup.server", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--uri-file", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--qr-png", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("shareUri is always null", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--force", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--preset recommended|upstream-compatible|basic", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--look-site HOST:PORT", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--pq off|auto|require", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("HTTP/3", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("profile create --preset", setupHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("profile create uses the same recommended/upstream-compatible presets", general.Stdout, StringComparison.Ordinal);

        CliResult serveHelp = await RunCliAsync(new[] { "serve", "--help" });
        Assert.Equal(0, serveHelp.ExitCode);
        Assert.Contains("tsubasa-sharp.server.config", serveHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp.service-state", serveHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("5 seconds", serveHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--windows-service", serveHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("Service Control Manager", serveHelp.Stdout, StringComparison.Ordinal);

        CliResult shareHelp = await RunCliAsync(new[] { "share", "--help" });
        Assert.Equal(0, shareHelp.ExitCode);
        Assert.Contains("tsubasa-sharp.share.export", shareHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp.share.error", shareHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp.share.qr", shareHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("SECRET OUTPUT", shareHelp.Stdout, StringComparison.Ordinal);
        Assert.Contains("--uri", shareHelp.Stdout, StringComparison.Ordinal);
    }

    private static async Task<(string ConfigPath, ShareProfile Profile)> SetupServerAsync(string directory, int port)
    {
        string configPath = Path.Combine(directory, "server.json");
        string uriPath = Path.Combine(directory, "share.txt");
        CliResult result = await RunCliAsync(new[]
        {
            "setup", "server", "--port", port.ToString(), "--host", "127.0.0.1", "--listen", $"127.0.0.1:{port}",
            "--config", configPath, "--uri-file", uriPath, "--json",
        });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.DoesNotContain("tsubasa-sharp://", result.Stdout, StringComparison.Ordinal);
        ShareImportResult imported = ShareImport.ImportFile(uriPath);
        Assert.True(imported.Success, imported.Message);
        return (configPath, imported.Profile!);
    }

    private static string ReadConfigPassword(string configText)
    {
        using JsonDocument document = JsonDocument.Parse(configText);
        return document.RootElement.GetProperty("password").GetString()!;
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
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

    private static async Task<TcpClient> ConnectSocks5Async(int proxyPort, int targetPort)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, proxyPort, CancellationToken.None);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, CancellationToken.None);
            byte[] greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, CancellationToken.None);
            Assert.Equal(new byte[] { 5, 0 }, greeting);
            byte[] request = { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(targetPort >> 8), (byte)(targetPort & 0xFF) };
            await stream.WriteAsync(request, CancellationToken.None);
            byte[] replyHead = new byte[4];
            await stream.ReadExactlyAsync(replyHead, CancellationToken.None);
            Assert.Equal(new byte[] { 5, 0, 0, 1 }, replyHead);
            byte[] replyTail = new byte[6];
            await stream.ReadExactlyAsync(replyTail, CancellationToken.None);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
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

    private static async Task<JsonElement> WaitForStateFileAsync(string path, string expectedState,
        RunningCli? child = null, Task<int>? serveTask = null)
    {
        DateTime deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (child is not null && child.HasExited)
            {
                string childError = await child.Stderr;
                throw new Xunit.Sdk.XunitException($"serve exited before state became {expectedState}; exit={child.ExitCode}; stderr={childError}");
            }
            if (serveTask is not null && serveTask.IsCompleted)
            {
                try
                {
                    int exitCode = await serveTask;
                    throw new Xunit.Sdk.XunitException($"ServeCommand exited with {exitCode} before state became {expectedState}");
                }
                catch (Xunit.Sdk.XunitException)
                {
                    throw;
                }
            }
            try
            {
                if (File.Exists(path))
                {
                    using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                    JsonElement root = document.RootElement.Clone();
                    if (root.GetProperty("state").GetString() == expectedState) return root;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
            }
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException($"timed out waiting for state file '{path}' to report {expectedState}");
    }

    private static ProcessStartInfo CreateStartInfo(string[] args)
    {
        if (!File.Exists(CliPath)) throw new InvalidOperationException($"CLI host not found next to the test assembly: {CliPath}");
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

    private static async Task<CliResult> RunCliAsync(string[] args)
    {
        using Process process = Process.Start(CreateStartInfo(args)) ?? throw new InvalidOperationException("failed to spawn CLI");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(CliTimeout);
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException($"CLI did not exit within {CliTimeout}: {string.Join(" ", args)}");
        }
        return new CliResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static JsonElement ParseJson(string text)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new Xunit.Sdk.XunitException($"expected one JSON document: {ex.Message}\n{text}");
        }
    }

    private static JsonElement FindEvidence(JsonElement root, string source)
    {
        foreach (JsonElement item in root.GetProperty("evidence").EnumerateArray())
            if (item.GetProperty("source").GetString() == source) return item;
        throw new Xunit.Sdk.XunitException($"status evidence source '{source}' not found");
    }

    private static void AssertJsonPropertyNames(JsonElement element, params string[] expected)
    {
        string[] actual = element.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        string[] wanted = expected.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(wanted, actual);
    }

    private static void AssertOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    private static void AssertWindowsServiceAcl(string path, bool allowBuiltinUsersRead)
    {
        if (!OperatingSystem.IsWindows()) return;
        System.Security.AccessControl.FileSecurity security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var localSystem = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var administrators = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
        bool systemFull = false, administratorsFull = false, usersRead = false;
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in
                 security.GetAccessRules(includeExplicit: true, includeInherited: true,
                     targetType: typeof(System.Security.Principal.SecurityIdentifier)))
        {
            if (rule.AccessControlType != System.Security.AccessControl.AccessControlType.Allow) continue;
            bool full = (rule.FileSystemRights & System.Security.AccessControl.FileSystemRights.FullControl) ==
                        System.Security.AccessControl.FileSystemRights.FullControl;
            if (rule.IdentityReference.Equals(localSystem) && full) systemFull = true;
            if (rule.IdentityReference.Equals(administrators) && full) administratorsFull = true;
            if (rule.IdentityReference.Equals(users) &&
                (rule.FileSystemRights & System.Security.AccessControl.FileSystemRights.ReadData) != 0) usersRead = true;
        }
        Assert.True(systemFull);
        Assert.True(administratorsFull);
        Assert.Equal(allowBuiltinUsersRead, usersRead);
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);

    private sealed class RunningCli : IAsyncDisposable
    {
        private readonly Process _process;

        public RunningCli(string[] args)
        {
            _process = Process.Start(CreateStartInfo(args)) ?? throw new InvalidOperationException("failed to spawn CLI");
            Stdout = _process.StandardOutput.ReadToEndAsync();
            Stderr = _process.StandardError.ReadToEndAsync();
        }

        public int Id => _process.Id;
        public bool HasExited => _process.HasExited;
        public int ExitCode => _process.ExitCode;
        public Task<string> Stdout { get; }
        public Task<string> Stderr { get; }

        public async Task StopHardAsync()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                _process.Dispose();
            }
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = Directory.CreateTempSubdirectory("tsubasa-cli-product-").FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

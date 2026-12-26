using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Obfs;
using TsubasaSharp.SystemProxy;
using TsubasaSharp.TunnelHost;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliOperationsTests
{
    private const string DoctorProfileEnvName = "TSUBASA_DOCTOR_TEST_PW";
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(45);

    private static string CliPath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");

    private static ClientProfile DoctorProfile() => new()
    {
        Name = "doctor-profile",
        ServerHost = "127.0.0.2",
        ServerPort = 443,
        PasswordEnvironmentVariable = DoctorProfileEnvName,
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = false,
        Reorder = false,
        ObfsPrefix = ObfsPrefix.Off,
    };

    [Fact]
    public async Task Version_Json_ReportsMetadata_AndMatchesTopLevelFlagAndText()
    {
        CliResult result = await RunCliAsync(new[] { "version", "--json" });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result);
        AssertJsonPropertyNames(root, "schema", "v", "version", "buildCommit", "runtime", "runtimeVersion", "runtimeIdentifier");
        Assert.Equal("tsubasa-sharp.version", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        string version = root.GetProperty("version").GetString()!;
        string buildCommit = root.GetProperty("buildCommit").GetString()!;
        string runtime = root.GetProperty("runtime").GetString()!;
        string runtimeVersion = root.GetProperty("runtimeVersion").GetString()!;
        string runtimeIdentifier = root.GetProperty("runtimeIdentifier").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.True(buildCommit.Length >= 7, $"buildCommit should identify the source build, got '{buildCommit}'");
        Assert.NotEqual("unknown", buildCommit);
        Assert.True(runtime is "CoreCLR" or "NativeAOT");
        Assert.Contains(".NET", runtimeVersion);
        Assert.False(string.IsNullOrWhiteSpace(runtimeIdentifier));

        CliResult topLevel = await RunCliAsync(new[] { "--version", "--json" });
        Assert.Equal(0, topLevel.ExitCode);
        Assert.Equal(string.Empty, topLevel.Stderr);
        Assert.Equal(result.Stdout, topLevel.Stdout);

        CliResult text = await RunCliAsync(new[] { "version" });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        foreach (string field in new[] { "version", "buildCommit", "runtime", "runtimeVersion", "runtimeIdentifier" })
            Assert.Contains($"{field}: {root.GetProperty(field).GetString()}", text.Stdout);
        Assert.DoesNotContain("schema:", text.Stdout);
    }

    [Fact]
    public async Task Doctor_Json_PreflightSucceeds_ButMarksRuntimeAndUnavailableChecksNotRun()
    {
        CliResult result = await RunCliAsync(new[] { "doctor", "--json", "--check" });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result);
        AssertJsonPropertyNames(root, "schema", "v", "mode", "ok", "complete", "check", "checkedAt", "summary", "checks", "notRun");
        Assert.Equal("tsubasa-sharp.doctor", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("preflight", root.GetProperty("mode").GetString());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.False(root.GetProperty("complete").GetBoolean());
        Assert.True(root.GetProperty("check").GetBoolean());
        Assert.EndsWith("Z", root.GetProperty("checkedAt").GetString());

        JsonElement summary = root.GetProperty("summary");
        AssertJsonPropertyNames(summary, "pass", "fail", "skipped", "runtimeOnly", "unavailable");
        Assert.Equal(0, summary.GetProperty("fail").GetInt32());
        Assert.Equal(3, summary.GetProperty("pass").GetInt32());
        Assert.Equal(2, summary.GetProperty("skipped").GetInt32());
        Assert.Equal(5, summary.GetProperty("runtimeOnly").GetInt32());
        Assert.Equal(3, summary.GetProperty("unavailable").GetInt32());

        JsonElement[] checks = root.GetProperty("checks").EnumerateArray().ToArray();
        Assert.Equal(new[] { "runtime", "executable", "profile", "listen", "crypto" }, checks.Select(c => c.GetProperty("id").GetString()).ToArray());
        foreach (JsonElement check in checks)
        {
            AssertJsonPropertyNames(check, "id", "status", "code", "detail", "data");
            Assert.Equal(JsonValueKind.Object, check.GetProperty("data").ValueKind);
        }
        JsonElement runtime = FindCheck(root, "runtime");
        Assert.Equal("pass", runtime.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_OK", runtime.GetProperty("code").GetString());
        Assert.Equal("CoreCLR", runtime.GetProperty("data").GetProperty("runtimeForm").GetString());
        Assert.Equal("pass", FindCheck(root, "executable").GetProperty("status").GetString());
        Assert.Equal("skipped", FindCheck(root, "profile").GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_NOT_REQUESTED", FindCheck(root, "profile").GetProperty("code").GetString());
        Assert.Equal("skipped", FindCheck(root, "listen").GetProperty("status").GetString());
        Assert.Equal("pass", FindCheck(root, "crypto").GetProperty("status").GetString());

        JsonElement[] notRun = root.GetProperty("notRun").EnumerateArray().ToArray();
        Assert.Equal(8, notRun.Length);
        foreach (JsonElement item in notRun)
        {
            AssertJsonPropertyNames(item, "id", "status", "code", "detail");
            string status = item.GetProperty("status").GetString()!;
            Assert.True(status is "runtime-only" or "unavailable");
            Assert.NotEqual("pass", status);
            Assert.Equal(status == "runtime-only" ? "E_DOCTOR_RUNTIME_ONLY" : "E_DOCTOR_UNAVAILABLE", item.GetProperty("code").GetString());
        }
        Assert.Equal("runtime-only", FindNotRun(root, "service").GetProperty("status").GetString());
        Assert.Equal("runtime-only", FindNotRun(root, "local-handshake").GetProperty("status").GetString());
        Assert.Equal("runtime-only", FindNotRun(root, "look-site").GetProperty("status").GetString());
        Assert.Equal("unavailable", FindNotRun(root, "tun").GetProperty("status").GetString());
        Assert.Equal("unavailable", FindNotRun(root, "route-dns-proxy-residue").GetProperty("status").GetString());

        CliResult text = await RunCliAsync(new[] { "doctor", "--check" });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        Assert.Contains("mode: preflight", text.Stdout);
        Assert.Contains("ok: true", text.Stdout);
        Assert.Contains("complete: false", text.Stdout);
        Assert.Contains("check: true", text.Stdout);
        Assert.Contains("[pass] runtime", text.Stdout);
        Assert.Contains("[skipped] profile", text.Stdout);
        Assert.Contains("[runtime-only] service", text.Stdout);
        Assert.Contains("[unavailable] tun", text.Stdout);
        Assert.Contains("pass: 3", text.Stdout);
        Assert.Contains("runtimeOnly: 5", text.Stdout);
        Assert.Contains("unavailable: 3", text.Stdout);
    }

    [Theory]
    [InlineData("udp")]
    [InlineData("tcp")]
    public async Task Doctor_ValidProfileAndFreeListenPort_PassWithoutExposingPasswordEnvironment(string transport)
    {
        using var dir = new TempDir();
        string profilePath = Path.Combine(dir.Path, "profile.json");
        new ProfileStore(profilePath).Save(DoctorProfile());
        int port = GetFreePort(transport);
        string sampleValue = "doctor-sampleValue-do-not-print-2f7b9c";
        var environment = new Dictionary<string, string?>
        {
            [DoctorProfileEnvName] = sampleValue,
            ["TSUBASA_PASSWORD"] = sampleValue,
        };

        CliResult result = await RunCliAsync(new[]
        {
            "doctor", "--json", "--profile", profilePath,
            "--listen", $"127.0.0.1:{port}", "--transport", transport,
        }, environment);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.DoesNotContain(sampleValue, result.Stdout);
        Assert.DoesNotContain(sampleValue, result.Stderr);
        JsonElement root = ParseJson(result);
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("pass", FindCheck(root, "profile").GetProperty("status").GetString());
        JsonElement listen = FindCheck(root, "listen");
        Assert.Equal("pass", listen.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_OK", listen.GetProperty("code").GetString());
        JsonElement data = listen.GetProperty("data");
        Assert.Equal(transport, data.GetProperty("transport").GetString());
        Assert.Equal($"127.0.0.1:{port}", data.GetProperty("endpoint").GetString());
        Assert.Equal("pass", FindCheck(root, "crypto").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Doctor_MissingMalformedAndSecretBearingProfiles_FailWithOneAndSafeCodes()
    {
        using var dir = new TempDir();
        string sampleValue = "doctor-profile-sampleValue-4b1a8e";
        string missing = Path.Combine(dir.Path, "missing.json");
        CliResult missingResult = await RunCliAsync(new[] { "doctor", "--json", "--profile", missing });
        Assert.Equal(1, missingResult.ExitCode);
        Assert.Equal(string.Empty, missingResult.Stderr);
        JsonElement missingRoot = ParseJson(missingResult);
        Assert.False(missingRoot.GetProperty("ok").GetBoolean());
        JsonElement missingCheck = FindCheck(missingRoot, "profile");
        Assert.Equal("fail", missingCheck.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_PROFILE_NOT_FOUND", missingCheck.GetProperty("code").GetString());
        Assert.Equal(1, missingRoot.GetProperty("summary").GetProperty("fail").GetInt32());

        string malformed = Path.Combine(dir.Path, "malformed.json");
        File.WriteAllText(malformed, "{\"sampleValue\":\"" + sampleValue + "\",");
        CliResult malformedResult = await RunCliAsync(new[] { "doctor", "--json", "--profile", malformed });
        Assert.Equal(1, malformedResult.ExitCode);
        Assert.Equal(string.Empty, malformedResult.Stderr);
        JsonElement malformedRoot = ParseJson(malformedResult);
        Assert.Equal("E_DOCTOR_PROFILE_INVALID_JSON", FindCheck(malformedRoot, "profile").GetProperty("code").GetString());
        Assert.DoesNotContain(sampleValue, malformedResult.Stdout);
        Assert.DoesNotContain(sampleValue, malformedResult.Stderr);

        string wrongFormat = Path.Combine(dir.Path, "wrong-format.json");
        File.WriteAllText(wrongFormat,
            "{\"schema\":\"tsubasa-sharp.client-profile\",\"version\":1,\"profile\":{},\"password\":\"" + sampleValue + "\"}");
        CliResult wrongResult = await RunCliAsync(new[] { "doctor", "--json", "--profile", wrongFormat });
        Assert.Equal(1, wrongResult.ExitCode);
        Assert.Equal(string.Empty, wrongResult.Stderr);
        JsonElement wrongRoot = ParseJson(wrongResult);
        Assert.Equal("E_DOCTOR_PROFILE_INVALID_FORMAT", FindCheck(wrongRoot, "profile").GetProperty("code").GetString());
        Assert.DoesNotContain(sampleValue, wrongResult.Stdout);
        Assert.DoesNotContain(sampleValue, wrongResult.Stderr);

        CliResult text = await RunCliAsync(new[] { "doctor", "--profile", missing });
        Assert.Equal(1, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        Assert.Contains("ok: false", text.Stdout);
        Assert.Contains("[fail] profile (E_DOCTOR_PROFILE_NOT_FOUND)", text.Stdout);
        Assert.Contains("fail: 1", text.Stdout);
    }

    [Fact]
    public async Task Doctor_OccupiedTcpAndUdpPorts_AndInvalidAddress_FailWithOne()
    {
        using (var occupiedUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            if (OperatingSystem.IsWindows()) occupiedUdp.ExclusiveAddressUse = true;
            occupiedUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)occupiedUdp.LocalEndPoint!).Port;
            CliResult result = await RunCliAsync(new[] { "doctor", "--json", "--listen", $"127.0.0.1:{port}", "--transport", "udp" });
            Assert.Equal(1, result.ExitCode);
            Assert.Equal(string.Empty, result.Stderr);
            JsonElement root = ParseJson(result);
            Assert.False(root.GetProperty("ok").GetBoolean());
            JsonElement listen = FindCheck(root, "listen");
            Assert.Equal("fail", listen.GetProperty("status").GetString());
            Assert.Equal("E_DOCTOR_LISTEN_IN_USE", listen.GetProperty("code").GetString());
            Assert.Equal("udp", listen.GetProperty("data").GetProperty("transport").GetString());
        }

        var occupiedTcp = new TcpListener(IPAddress.Loopback, 0);
        occupiedTcp.Start();
        try
        {
            int port = ((IPEndPoint)occupiedTcp.LocalEndpoint).Port;
            CliResult result = await RunCliAsync(new[] { "doctor", "--json", "--listen", $"127.0.0.1:{port}", "--transport", "tcp" });
            Assert.Equal(1, result.ExitCode);
            Assert.Equal(string.Empty, result.Stderr);
            JsonElement root = ParseJson(result);
            JsonElement listen = FindCheck(root, "listen");
            Assert.Equal("fail", listen.GetProperty("status").GetString());
            Assert.Equal("E_DOCTOR_LISTEN_IN_USE", listen.GetProperty("code").GetString());
            Assert.Equal("tcp", listen.GetProperty("data").GetProperty("transport").GetString());
        }
        finally
        {
            occupiedTcp.Stop();
        }

        CliResult invalid = await RunCliAsync(new[] { "doctor", "--json", "--listen", "not-an-ip:4567" });
        Assert.Equal(1, invalid.ExitCode);
        Assert.Equal(string.Empty, invalid.Stderr);
        JsonElement invalidRoot = ParseJson(invalid);
        Assert.False(invalidRoot.GetProperty("ok").GetBoolean());
        JsonElement invalidListen = FindCheck(invalidRoot, "listen");
        Assert.Equal("fail", invalidListen.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_LISTEN_ADDRESS", invalidListen.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Status_MissingStateFile_ReportsStoppedAndUnsupportedServiceManager()
    {
        using var dir = new TempDir();
        string stateFile = Path.Combine(dir.Path, "does-not-exist", "status.json");
        CliResult result = await RunCliAsync(new[] { "status", "--json", "--state-file", stateFile });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result);
        AssertJsonPropertyNames(root, "schema", "v", "state", "health", "healthSource", "stale", "reason", "detail", "checkedAt", "stateFile", "evidence");
        Assert.Equal("tsubasa-sharp.status", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("stopped", root.GetProperty("state").GetString());
        Assert.Equal("unknown", root.GetProperty("health").GetString());
        Assert.Equal("none", root.GetProperty("healthSource").GetString());
        Assert.False(root.GetProperty("stale").GetBoolean());
        Assert.Equal("state_file_missing", root.GetProperty("reason").GetString());
        Assert.EndsWith("Z", root.GetProperty("checkedAt").GetString());
        Assert.Equal(Path.GetFullPath(stateFile), root.GetProperty("stateFile").GetString());
        Assert.Equal("missing", FindEvidence(root, "state-file").GetProperty("status").GetString());
        Assert.Equal("not-checked", FindEvidence(root, "process").GetProperty("status").GetString());
        Assert.Equal("not-checked", FindEvidence(root, "listener").GetProperty("status").GetString());
        Assert.Equal("unsupported", FindEvidence(root, "service-manager").GetProperty("status").GetString());
        Assert.Equal(4, root.GetProperty("evidence").GetArrayLength());

        CliResult text = await RunCliAsync(new[] { "status", "--state-file", stateFile });
        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        Assert.Contains("state: stopped", text.Stdout);
        Assert.Contains("health: unknown", text.Stdout);
        Assert.Contains("reason: state_file_missing", text.Stdout);
        Assert.Contains("source=service-manager status=unsupported", text.Stdout);

        CliResult defaultResult = await RunCliAsync(new[] { "status", "--json" });
        Assert.Equal(0, defaultResult.ExitCode);
        Assert.Equal(string.Empty, defaultResult.Stderr);
        JsonElement defaultRoot = ParseJson(defaultResult);
        Assert.Equal("stopped", defaultRoot.GetProperty("state").GetString());
        Assert.Equal("state_file_missing", defaultRoot.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Status_FreshStoppedFile_IsStoppedAndNeverCopiesHealthClaim()
    {
        using var dir = new TempDir();
        string stateFile = Path.Combine(dir.Path, "status.json");
        WriteStateFile(stateFile, "stopped", DateTimeOffset.UtcNow, health: "healthy");

        CliResult result = await RunCliAsync(new[] { "status", "--json", "--state-file", stateFile });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result);
        Assert.Equal("stopped", root.GetProperty("state").GetString());
        Assert.Equal("unknown", root.GetProperty("health").GetString());
        Assert.Equal("none", root.GetProperty("healthSource").GetString());
        Assert.False(root.GetProperty("stale").GetBoolean());
        Assert.Equal("state_file_stopped", root.GetProperty("reason").GetString());
        JsonElement stateEvidence = FindEvidence(root, "state-file");
        Assert.Equal("valid", stateEvidence.GetProperty("status").GetString());
        Assert.Equal("stopped", stateEvidence.GetProperty("reportedState").GetString());
        Assert.EndsWith("Z", stateEvidence.GetProperty("updatedAt").GetString());
        Assert.True(stateEvidence.GetProperty("ageMs").GetInt64() >= 0);
        Assert.Equal("not-checked", FindEvidence(root, "process").GetProperty("status").GetString());
        Assert.Equal("not-checked", FindEvidence(root, "listener").GetProperty("status").GetString());
        Assert.Equal("unsupported", FindEvidence(root, "service-manager").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Status_FreshRunningFileWithMatchingLivePid_IsRunningWithSourceAttributedFileHealth()
    {
        using var dir = new TempDir();
        string stateFile = Path.Combine(dir.Path, "status.json");
        using Process current = Process.GetCurrentProcess();
        DateTime start = current.StartTime.ToUniversalTime();
        WriteStateFile(stateFile, "running", DateTimeOffset.UtcNow, Environment.ProcessId, new DateTimeOffset(start), health: "healthy", listen: "127.0.0.1:43210");

        CliResult result = await RunCliAsync(new[] { "status", "--json", "--state-file", stateFile });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result);
        Assert.Equal("running", root.GetProperty("state").GetString());
        Assert.Equal("healthy", root.GetProperty("health").GetString());
        Assert.Equal("state-file", root.GetProperty("healthSource").GetString());
        Assert.False(root.GetProperty("stale").GetBoolean());
        Assert.Equal("state_file_reports_running", root.GetProperty("reason").GetString());
        JsonElement stateEvidence = FindEvidence(root, "state-file");
        Assert.Equal("valid", stateEvidence.GetProperty("status").GetString());
        Assert.Equal("running", stateEvidence.GetProperty("reportedState").GetString());
        Assert.Equal("healthy", stateEvidence.GetProperty("health").GetString());
        JsonElement processEvidence = FindEvidence(root, "process");
        Assert.Equal("alive", processEvidence.GetProperty("status").GetString());
        Assert.Equal(Environment.ProcessId, processEvidence.GetProperty("pid").GetInt32());
        Assert.Equal("not-checked", FindEvidence(root, "listener").GetProperty("status").GetString());
        Assert.Equal("unsupported", FindEvidence(root, "service-manager").GetProperty("status").GetString());
        Assert.DoesNotContain(root.GetProperty("evidence").EnumerateArray(), item => item.GetProperty("source").GetString() == "listener" && item.GetProperty("status").GetString() == "pass");
    }

    [Fact]
    public async Task Status_StaleMissingIdentityAndMismatchedStartFile_AreUnknown()
    {
        using var dir = new TempDir();
        using Process current = Process.GetCurrentProcess();
        DateTime start = current.StartTime.ToUniversalTime();

        string staleFile = Path.Combine(dir.Path, "stale.json");
        WriteStateFile(staleFile, "running", DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2), Environment.ProcessId, new DateTimeOffset(start), health: "healthy");
        CliResult staleResult = await RunCliAsync(new[] { "status", "--json", "--state-file", staleFile });
        Assert.Equal(0, staleResult.ExitCode);
        Assert.Equal(string.Empty, staleResult.Stderr);
        JsonElement stale = ParseJson(staleResult);
        Assert.Equal("unknown", stale.GetProperty("state").GetString());
        Assert.Equal("unknown", stale.GetProperty("health").GetString());
        Assert.Equal("none", stale.GetProperty("healthSource").GetString());
        Assert.True(stale.GetProperty("stale").GetBoolean());
        Assert.Equal("state_file_stale", stale.GetProperty("reason").GetString());
        JsonElement staleEvidence = FindEvidence(stale, "state-file");
        Assert.Equal("stale", staleEvidence.GetProperty("status").GetString());
        Assert.Equal("running", staleEvidence.GetProperty("reportedState").GetString());
        Assert.True(staleEvidence.GetProperty("ageMs").GetInt64() >= 120_000);

        string missingPidFile = Path.Combine(dir.Path, "no-pid.json");
        WriteStateFile(missingPidFile, "running", DateTimeOffset.UtcNow, health: "healthy");
        CliResult missingPidResult = await RunCliAsync(new[] { "status", "--json", "--state-file", missingPidFile });
        Assert.Equal(0, missingPidResult.ExitCode);
        Assert.Equal(string.Empty, missingPidResult.Stderr);
        JsonElement missingPid = ParseJson(missingPidResult);
        Assert.Equal("unknown", missingPid.GetProperty("state").GetString());
        Assert.Equal("unknown", missingPid.GetProperty("health").GetString());
        Assert.False(missingPid.GetProperty("stale").GetBoolean());
        Assert.Equal("process_identity_missing", missingPid.GetProperty("reason").GetString());
        Assert.Equal("not-checked", FindEvidence(missingPid, "process").GetProperty("status").GetString());

        string mismatchFile = Path.Combine(dir.Path, "mismatch.json");
        WriteStateFile(mismatchFile, "running", DateTimeOffset.UtcNow, Environment.ProcessId, new DateTimeOffset(start.AddHours(-1)), health: "healthy");
        CliResult mismatchResult = await RunCliAsync(new[] { "status", "--json", "--state-file", mismatchFile });
        Assert.Equal(0, mismatchResult.ExitCode);
        Assert.Equal(string.Empty, mismatchResult.Stderr);
        JsonElement mismatch = ParseJson(mismatchResult);
        Assert.Equal("unknown", mismatch.GetProperty("state").GetString());
        Assert.Equal("unknown", mismatch.GetProperty("health").GetString());
        Assert.False(mismatch.GetProperty("stale").GetBoolean());
        Assert.Equal("process_identity_mismatch", mismatch.GetProperty("reason").GetString());
        JsonElement mismatchProcess = FindEvidence(mismatch, "process");
        Assert.Equal("identity-mismatch", mismatchProcess.GetProperty("status").GetString());
        Assert.Equal(Environment.ProcessId, mismatchProcess.GetProperty("pid").GetInt32());
    }

    [Fact]
    public async Task Status_InvalidStateFileWithSecretContent_IsUnknownAndDoesNotEchoContent()
    {
        using var dir = new TempDir();
        string stateFile = Path.Combine(dir.Path, "invalid.json");
        string sampleValue = "status-sampleValue-do-not-leak-79ce3f";
        File.WriteAllText(stateFile, "{\"schema\":\"tsubasa-sharp.service-state\",\"sampleValue\":\"" + sampleValue + "\"");

        CliResult result = await RunCliAsync(new[] { "status", "--json", "--state-file", stateFile });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        JsonElement root = ParseJson(result);
        Assert.Equal("unknown", root.GetProperty("state").GetString());
        Assert.Equal("unknown", root.GetProperty("health").GetString());
        Assert.False(root.GetProperty("stale").GetBoolean());
        Assert.Equal("state_file_invalid", root.GetProperty("reason").GetString());
        Assert.Equal("invalid", FindEvidence(root, "state-file").GetProperty("status").GetString());
        Assert.DoesNotContain(sampleValue, result.Stdout);
        Assert.DoesNotContain(sampleValue, result.Stderr);

        File.WriteAllText(stateFile, "{\"schema\":\"tsubasa-sharp.service-state\",\"version\":1,\"state\":\"running\",\"updatedAt\":\"not-a-time\",\"extra\":\"" + sampleValue + "\"}");
        CliResult invalidFields = await RunCliAsync(new[] { "status", "--state-file", stateFile });
        Assert.Equal(0, invalidFields.ExitCode);
        Assert.Equal(string.Empty, invalidFields.Stderr);
        Assert.Contains("state: unknown", invalidFields.Stdout);
        Assert.Contains("reason: state_file_invalid", invalidFields.Stdout);
        Assert.DoesNotContain(sampleValue, invalidFields.Stdout);
        Assert.DoesNotContain(sampleValue, invalidFields.Stderr);
    }

    [Fact]
    public async Task UsageErrors_ReturnTwoWithoutEchoingSecrets()
    {
        string sampleValue = "usage-sampleValue-must-not-be-echoed-1d4e";
        string[][] cases =
        {
            new[] { "doctor", "--password", sampleValue },
            new[] { "doctor", sampleValue },
            new[] { "doctor", "--json=1" },
            new[] { "doctor", "--listen", "missing-port" },
            new[] { "doctor", "--transport", "http" },
            new[] { "doctor", "--recovery=1" },
            new[] { "doctor", "--data-dir=" },
            new[] { "doctor", "--data-dir" },
            new[] { "status", "--json=1" },
            new[] { "status", "--state-file" },
            new[] { "status", sampleValue },
            new[] { "version", "--bogus=" + sampleValue },
        };

        foreach (string[] args in cases)
        {
            CliResult result = await RunCliAsync(args);
            Assert.Equal(2, result.ExitCode);
            Assert.Equal(string.Empty, result.Stdout);
            Assert.Contains("tsubasa-sharp:", result.Stderr);
            Assert.Contains("--help", result.Stderr);
            Assert.DoesNotContain(sampleValue, result.Stdout);
            Assert.DoesNotContain(sampleValue, result.Stderr);
        }
    }

    [Fact]
    public async Task Help_DocumentsOperationalCommandsContractsAndExitCodes()
    {
        CliResult general = await RunCliAsync(new[] { "--help" });
        Assert.Equal(0, general.ExitCode);
        Assert.Equal(string.Empty, general.Stderr);
        Assert.Contains("tsubasa-sharp --version [--json]", general.Stdout);
        Assert.Contains("tsubasa-sharp doctor", general.Stdout);
        Assert.Contains("tsubasa-sharp status", general.Stdout);
        Assert.Contains("--state-file", general.Stdout);
        Assert.Contains("--check", general.Stdout);

        CliResult version = await RunCliAsync(new[] { "version", "--help" });
        Assert.Equal(0, version.ExitCode);
        Assert.Equal(string.Empty, version.Stderr);
        Assert.Contains("tsubasa-sharp version", version.Stdout);
        Assert.Contains("--version [--json]", version.Stdout);
        Assert.Contains("schema", version.Stdout);

        CliResult doctor = await RunCliAsync(new[] { "doctor", "--help" });
        Assert.Equal(0, doctor.ExitCode);
        Assert.Equal(string.Empty, doctor.Stderr);
        Assert.Contains("--check", doctor.Stdout);
        Assert.Contains("--transport", doctor.Stdout);
        Assert.Contains("--profile", doctor.Stdout);
        Assert.Contains("--recovery", doctor.Stdout);
        Assert.Contains("--data-dir PATH", doctor.Stdout);
        Assert.Contains("E_DOCTOR_RECOVERY_PENDING", doctor.Stdout);
        Assert.Contains("complete=false", doctor.Stdout);
        Assert.Contains("runtime-only", doctor.Stdout);
        Assert.Contains("unavailable", doctor.Stdout);
        Assert.Contains("0 = every executed check passed; 1 = at least one executed check failed; 2 = usage error", doctor.Stdout);

        CliResult status = await RunCliAsync(new[] { "status", "--help" });
        Assert.Equal(0, status.ExitCode);
        Assert.Equal(string.Empty, status.Stderr);
        Assert.Contains("tsubasa-sharp.service-state", status.Stdout);
        Assert.Contains("state_file_stale", status.Stdout);
        Assert.Contains("not-checked", status.Stdout);
        Assert.Contains("unsupported", status.Stdout);
        Assert.Contains("30 s", status.Stdout);
        Assert.Contains("Exit codes: 0", status.Stdout);
    }

    private const string DoctorRecoveryLedgerJson = """{"schema":"tsubasa.system-proxy.ledger","version":1,"backendName":"windows-registry","endpoint":{"host":"127.0.0.1","port":7890},"original":{"windows":{"proxyEnable":{"kind":2,"dWordValue":1},"proxyServer":{"kind":0,"stringValue":"old.proxy.example.test:3128"},"proxyOverride":{"kind":1,"stringValue":"<local>"}}},"appliedAtUtc":"2025-01-02T03:04:05+00:00"}""";

    [Fact]
    public async Task Doctor_Recovery_WithoutArtifacts_PassesWithoutCreatingTheDataDirectory()
    {
        using var dir = new TempDir();
        string nested = Path.Combine(dir.Path, "not-created");

        CliResult result = await RunCliAsync(new[] { "doctor", "--json", "--recovery", "--data-dir", nested });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.False(Directory.Exists(nested));
        JsonElement root = ParseJson(result);
        Assert.True(root.GetProperty("ok").GetBoolean());
        JsonElement summary = root.GetProperty("summary");
        Assert.Equal(4, summary.GetProperty("pass").GetInt32());
        Assert.Equal(0, summary.GetProperty("fail").GetInt32());
        Assert.Equal(2, summary.GetProperty("skipped").GetInt32());
        Assert.Equal(new[] { "runtime", "executable", "profile", "listen", "crypto", "recovery" },
            root.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToArray());
        JsonElement recovery = FindCheck(root, "recovery");
        Assert.Equal("pass", recovery.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_OK", recovery.GetProperty("code").GetString());
        JsonElement data = recovery.GetProperty("data");
        Assert.Equal(Path.GetFullPath(nested), data.GetProperty("dataDirectory").GetString());
        Assert.Equal("absent", data.GetProperty("tunnelJournal").GetString());
        Assert.Equal("absent", data.GetProperty("systemProxyLedger").GetString());
        Assert.Contains("live OS routes", recovery.GetProperty("detail").GetString());

        CliResult text = await RunCliAsync(new[] { "doctor", "--recovery", "--data-dir", nested });
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("[pass] recovery", text.Stdout);
        Assert.Contains("tunnelJournal: absent", text.Stdout);
        Assert.False(Directory.Exists(nested));
    }

    [Fact]
    public async Task Doctor_Recovery_ReportsValidArtifactsAsPendingWithoutChangingThem()
    {
        using var dir = new TempDir();
        var journalStore = new TunnelJournalStore(Path.Combine(dir.Path, "tunnel-host.journal.json"));
        var journal = new TunnelJournal
        {
            CreatedAtUtc = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Request = new TunnelPlatformRequest
            {
                InterfaceName = "tsubasa0",
                TunnelAddress = IPAddress.Parse("10.111.222.1"),
                PrefixLength = 30,
                Mtu = 1400,
                DnsServers = [IPAddress.Parse("192.0.2.53")],
                BypassAddresses = [IPAddress.Parse("203.0.113.10")],
            },
            PlatformSnapshot = new TunnelPlatformSnapshot
            {
                PlatformId = "doctor-test-platform",
                InterfaceName = "tsubasa0",
                OriginalState = JsonDocument.Parse("{\"marker\":\"doctor-journal-sample\"}").RootElement.Clone(),
            },
        };
        journalStore.Write(journal);
        byte[] journalBefore = File.ReadAllBytes(journalStore.FilePath);

        CliResult journalResult = await RunCliAsync(new[] { "doctor", "--json", "--recovery", "--data-dir", dir.Path });

        Assert.Equal(1, journalResult.ExitCode);
        Assert.Equal(string.Empty, journalResult.Stderr);
        JsonElement journalRoot = ParseJson(journalResult);
        Assert.False(journalRoot.GetProperty("ok").GetBoolean());
        Assert.Equal(1, journalRoot.GetProperty("summary").GetProperty("fail").GetInt32());
        JsonElement journalCheck = FindCheck(journalRoot, "recovery");
        Assert.Equal("fail", journalCheck.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_RECOVERY_PENDING", journalCheck.GetProperty("code").GetString());
        Assert.Equal("present", journalCheck.GetProperty("data").GetProperty("tunnelJournal").GetString());
        Assert.Equal("absent", journalCheck.GetProperty("data").GetProperty("systemProxyLedger").GetString());
        Assert.Contains("changed nothing", journalCheck.GetProperty("detail").GetString());
        Assert.DoesNotContain("doctor-journal-sample", journalResult.Stdout);
        Assert.DoesNotContain("doctor-journal-sample", journalResult.Stderr);
        Assert.Equal(journalBefore, File.ReadAllBytes(journalStore.FilePath));
        Assert.Equal(new[] { journalStore.FilePath }, Directory.GetFiles(dir.Path));

        var ledgerStore = new SystemProxyLedgerStore(Path.Combine(dir.Path, "ledger"));
        Directory.CreateDirectory(ledgerStore.DirectoryPath);
        File.WriteAllText(ledgerStore.LedgerPath, DoctorRecoveryLedgerJson);
        byte[] ledgerBefore = File.ReadAllBytes(ledgerStore.LedgerPath);

        CliResult ledgerResult = await RunCliAsync(new[] { "doctor", "--json", "--recovery", "--data-dir", ledgerStore.DirectoryPath });

        Assert.Equal(1, ledgerResult.ExitCode);
        JsonElement ledgerRoot = ParseJson(ledgerResult);
        JsonElement ledgerCheck = FindCheck(ledgerRoot, "recovery");
        Assert.Equal("E_DOCTOR_RECOVERY_PENDING", ledgerCheck.GetProperty("code").GetString());
        Assert.Equal("absent", ledgerCheck.GetProperty("data").GetProperty("tunnelJournal").GetString());
        Assert.Equal("present", ledgerCheck.GetProperty("data").GetProperty("systemProxyLedger").GetString());
        Assert.Equal(ledgerBefore, File.ReadAllBytes(ledgerStore.LedgerPath));
        Assert.Equal(new[] { ledgerStore.LedgerPath }, Directory.GetFiles(ledgerStore.DirectoryPath));

        CliResult text = await RunCliAsync(new[] { "doctor", "--recovery", "--data-dir", ledgerStore.DirectoryPath });
        Assert.Equal(1, text.ExitCode);
        Assert.Contains("[fail] recovery (E_DOCTOR_RECOVERY_PENDING)", text.Stdout);
        Assert.Contains("systemProxyLedger: present", text.Stdout);
    }

    [Fact]
    public async Task Doctor_Recovery_DistinguishesCorruptAndUnreadableArtifactsAndPreservesThem()
    {
        using var dir = new TempDir();
        var journalStore = new TunnelJournalStore(Path.Combine(dir.Path, "tunnel-host.journal.json"));
        var ledgerStore = new SystemProxyLedgerStore(dir.Path);
        byte[] corruptJournal = Encoding.UTF8.GetBytes("{not-json doctor-recovery-sample");
        byte[] corruptLedger = Encoding.UTF8.GetBytes("{\"schema\":\"bad-doctor-recovery\"}");
        File.WriteAllBytes(journalStore.FilePath, corruptJournal);
        File.WriteAllBytes(ledgerStore.LedgerPath, corruptLedger);

        CliResult corrupt = await RunCliAsync(new[] { "doctor", "--json", "--recovery", "--data-dir", dir.Path });

        Assert.Equal(1, corrupt.ExitCode);
        Assert.Equal(string.Empty, corrupt.Stderr);
        JsonElement recovery = FindCheck(ParseJson(corrupt), "recovery");
        Assert.Equal("fail", recovery.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_RECOVERY_CORRUPT", recovery.GetProperty("code").GetString());
        Assert.Equal("corrupt", recovery.GetProperty("data").GetProperty("tunnelJournal").GetString());
        Assert.Equal("corrupt", recovery.GetProperty("data").GetProperty("systemProxyLedger").GetString());
        Assert.DoesNotContain("doctor-recovery-sample", corrupt.Stdout);
        Assert.DoesNotContain("doctor-recovery-sample", corrupt.Stderr);
        Assert.Equal(corruptJournal, File.ReadAllBytes(journalStore.FilePath));
        Assert.Equal(corruptLedger, File.ReadAllBytes(ledgerStore.LedgerPath));

        using var unreadableDir = new TempDir();
        Directory.CreateDirectory(Path.Combine(unreadableDir.Path, "tunnel-host.journal.json"));
        CliResult unreadable = await RunCliAsync(new[] { "doctor", "--recovery", "--data-dir", unreadableDir.Path });
        Assert.Equal(1, unreadable.ExitCode);
        Assert.Contains("[fail] recovery (E_DOCTOR_RECOVERY_UNREADABLE)", unreadable.Stdout);
        Assert.Contains("tunnelJournal: unreadable", unreadable.Stdout);
        Assert.Contains("systemProxyLedger: absent", unreadable.Stdout);
    }

    [Fact]
    public async Task Doctor_Recovery_UsesElevatedDataDirectoryByDefaultAndExplicitDataDirectoryWins()
    {
        using var envDir = new TempDir();
        string ledgerPath = Path.Combine(envDir.Path, SystemProxyLedgerStore.FileName);
        File.WriteAllText(ledgerPath, DoctorRecoveryLedgerJson);

        CliResult fromEnvironment = await RunCliAsync(
            new[] { "doctor", "--json", "--recovery" },
            new Dictionary<string, string?> { [TunnelJournalStore.DataDirectoryEnvironmentVariable] = envDir.Path });

        Assert.Equal(1, fromEnvironment.ExitCode);
        JsonElement recovery = FindCheck(ParseJson(fromEnvironment), "recovery");
        Assert.Equal("E_DOCTOR_RECOVERY_PENDING", recovery.GetProperty("code").GetString());
        Assert.Equal(Path.GetFullPath(envDir.Path), recovery.GetProperty("data").GetProperty("dataDirectory").GetString());
        Assert.Equal("present", recovery.GetProperty("data").GetProperty("systemProxyLedger").GetString());

        using var otherDir = new TempDir();
        CliResult explicitDirectory = await RunCliAsync(
            new[] { "doctor", "--json", "--recovery", "--data-dir", otherDir.Path },
            new Dictionary<string, string?> { [TunnelJournalStore.DataDirectoryEnvironmentVariable] = envDir.Path });

        Assert.Equal(0, explicitDirectory.ExitCode);
        JsonElement explicitRecovery = FindCheck(ParseJson(explicitDirectory), "recovery");
        Assert.Equal("E_DOCTOR_OK", explicitRecovery.GetProperty("code").GetString());
        Assert.Equal(Path.GetFullPath(otherDir.Path), explicitRecovery.GetProperty("data").GetProperty("dataDirectory").GetString());
        Assert.Equal("absent", explicitRecovery.GetProperty("data").GetProperty("systemProxyLedger").GetString());
    }

    [Fact]
    public void Doctor_Recovery_InvalidExplicitDirectory_IsAReportedCheckFailure()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        int exitCode = DoctorCommand.Run(new[] { "--json", "--recovery", "--data-dir", "bad\0path" }, output);

        Assert.Equal(1, exitCode);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement recovery = FindCheck(document.RootElement, "recovery");
        Assert.Equal("fail", recovery.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_RECOVERY_DATA_DIRECTORY", recovery.GetProperty("code").GetString());
    }

    private static async Task<CliResult> RunCliAsync(string[] args, IReadOnlyDictionary<string, string?>? environment = null)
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
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                if (pair.Value is null) info.Environment.Remove(pair.Key);
                else info.Environment[pair.Key] = pair.Value;
            }
        }

        using Process process = Process.Start(info) ?? throw new InvalidOperationException("failed to spawn the CLI process");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(CliTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException($"CLI did not exit within {CliTimeout}: {string.Join(" ", args)}");
        }
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return new CliResult(process.ExitCode, stdout, stderr);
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

    private static JsonElement ParseJson(CliResult result)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(result.Stdout);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new Xunit.Sdk.XunitException($"stdout was not one JSON document: {ex.Message}\nstdout:\n{result.Stdout}\nstderr:\n{result.Stderr}");
        }
    }

    private static JsonElement FindCheck(JsonElement root, string id)
    {
        foreach (JsonElement check in root.GetProperty("checks").EnumerateArray())
            if (check.GetProperty("id").GetString() == id) return check;
        throw new Xunit.Sdk.XunitException($"doctor check '{id}' not found");
    }

    private static JsonElement FindNotRun(JsonElement root, string id)
    {
        foreach (JsonElement item in root.GetProperty("notRun").EnumerateArray())
            if (item.GetProperty("id").GetString() == id) return item;
        throw new Xunit.Sdk.XunitException($"doctor notRun entry '{id}' not found");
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

    private static int GetFreePort(string transport)
    {
        bool tcp = transport == "tcp";
        using var socket = new Socket(AddressFamily.InterNetwork, tcp ? SocketType.Stream : SocketType.Dgram, tcp ? ProtocolType.Tcp : ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static void WriteStateFile(
        string path,
        string state,
        DateTimeOffset updatedAt,
        int? pid = null,
        DateTimeOffset? processStartTimeUtc = null,
        string? health = null,
        string? listen = null)
    {
        var document = new Dictionary<string, object?>
        {
            ["schema"] = "tsubasa-sharp.service-state",
            ["version"] = 1,
            ["state"] = state,
            ["updatedAt"] = updatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        };
        if (pid is int value) document["pid"] = value;
        if (processStartTimeUtc is DateTimeOffset start) document["processStartTimeUtc"] = start.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        if (health is not null) document["health"] = health;
        if (listen is not null) document["listen"] = listen;
        File.WriteAllText(path, JsonSerializer.Serialize(document));
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = Directory.CreateTempSubdirectory("tsubasa-cli-ops-").FullName;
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

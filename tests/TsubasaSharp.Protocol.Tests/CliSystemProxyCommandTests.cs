using System.Net;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliSystemProxyCommandTests
{
    private static readonly string[] ReportFields =
    [
        "schema", "v", "command", "ok", "outcome", "supported", "backend", "roles", "endpoint",
        "appliedAt", "ledgerPresent", "ledgerPath", "error",
    ];

    private static string LedgerPath(SystemProxyTempDir dir) => Path.Combine(dir.DirectoryPath, "system-proxy-ledger.json");

    private static async Task<SystemProxyCliRun> RunAsync(FakeSystemProxyBackend backend, SystemProxyTempDir dir, params string[] args)
        => await SystemProxyCliTestHost.RunAsync(backend, dir.DirectoryPath, args);

    private static void AssertReport(JsonElement root, string command, bool ok, string outcome)
    {
        SystemProxyCliTestHost.AssertJsonPropertyNames(root, ReportFields);
        Assert.Equal("tsubasa-sharp.system-proxy", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal(command, root.GetProperty("command").GetString());
        Assert.Equal(ok, root.GetProperty("ok").GetBoolean());
        Assert.Equal(outcome, root.GetProperty("outcome").GetString());
        Assert.Equal("fake-backend", root.GetProperty("backend").GetString());
    }

    [Fact]
    public async Task Status_NoLedger_JsonAndText_ReportIdleWithoutTouchingTheBackend()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        SystemProxyCliRun json = await RunAsync(backend, dir, "status", "--json");

        Assert.Equal(0, json.ExitCode);
        Assert.Equal(string.Empty, json.Stderr);
        Assert.Single(json.Stdout.TrimEnd('\r', '\n').Split('\n'));
        JsonElement root = json.Json();
        AssertReport(root, "status", ok: true, "idle");
        Assert.True(root.GetProperty("supported").GetBoolean());
        Assert.Equal(new[] { "http", "https" }, root.GetProperty("roles").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("endpoint").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("appliedAt").ValueKind);
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(LedgerPath(dir), root.GetProperty("ledgerPath").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        Assert.Equal(0, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(0, backend.CaptureCount);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
        Assert.False(File.Exists(LedgerPath(dir)));

        SystemProxyCliRun text = await RunAsync(backend, dir, "status");

        Assert.Equal(0, text.ExitCode);
        Assert.Equal(string.Empty, text.Stderr);
        Assert.Contains("system-proxy: idle", text.Stdout);
        Assert.Contains("supported: true", text.Stdout);
        Assert.Contains("backend: fake-backend", text.Stdout);
        Assert.Contains("roles: http, https", text.Stdout);
        Assert.Contains("ledger: absent", text.Stdout);
        Assert.Contains("ledgerPath: " + LedgerPath(dir), text.Stdout);
        Assert.DoesNotContain("endpoint:", text.Stdout);
        Assert.DoesNotContain("appliedAt:", text.Stdout);
    }

    [Fact]
    public async Task Enable_AppliesEndpoint_KeepsLedgerAfterExit_AndStatusReportsIt()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        SystemProxyCliRun enable = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");

        Assert.Equal(0, enable.ExitCode);
        Assert.Equal(string.Empty, enable.Stderr);
        JsonElement root = enable.Json();
        AssertReport(root, "enable", ok: true, "enabled");
        JsonElement endpoint = root.GetProperty("endpoint");
        Assert.Equal("127.0.0.1", endpoint.GetProperty("host").GetString());
        Assert.Equal(7890, endpoint.GetProperty("port").GetInt32());
        Assert.True(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        Assert.Equal(1, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(FakeSystemProxyBackend.AppliedSettings(new SystemProxyEndpoint("127.0.0.1", 7890)), backend.Settings);

        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        Assert.True(store.Exists);
        SystemProxyLedger ledger = store.Read()!;
        Assert.Equal("fake-backend", ledger.BackendName);
        Assert.Equal("127.0.0.1", ledger.Endpoint.Host);
        Assert.Equal(7890, ledger.Endpoint.Port);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, ledger.Original.Windows);
        Assert.Equal(CliJson.UtcTimestamp(ledger.AppliedAtUtc), root.GetProperty("appliedAt").GetString());
        Assert.True(DateTimeOffset.TryParse(root.GetProperty("appliedAt").GetString(), out DateTimeOffset appliedAt));
        Assert.Equal(TimeSpan.Zero, appliedAt.Offset);

        // A later status run (a fresh manager over the same ledger) still sees the applied state:
        // the standalone enable command did not dispose the manager and did not undo the OS proxy.
        SystemProxyCliRun status = await RunAsync(backend, dir, "status", "--json");
        Assert.Equal(0, status.ExitCode);
        JsonElement statusRoot = status.Json();
        AssertReport(statusRoot, "status", ok: true, "ledgerPresent");
        Assert.Equal(7890, statusRoot.GetProperty("endpoint").GetProperty("port").GetInt32());
        Assert.True(statusRoot.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(1, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);
        Assert.True(store.Exists);
    }

    [Fact]
    public async Task Enable_SameEndpointIsIdempotent_AndDifferentEndpointReplacesTheApply()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        SystemProxyCliRun second = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");

        Assert.Equal(0, second.ExitCode);
        Assert.Equal("enabled", second.Json().GetProperty("outcome").GetString());
        Assert.Equal(1, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);

        SystemProxyCliRun replacement = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:8080", "--json");

        Assert.Equal(0, replacement.ExitCode);
        JsonElement root = replacement.Json();
        AssertReport(root, "enable", ok: true, "enabled");
        Assert.Equal(8080, root.GetProperty("endpoint").GetProperty("port").GetInt32());
        Assert.Equal(2, backend.ApplyCount);
        Assert.Equal(1, backend.RestoreCount);
        SystemProxyLedger ledger = new SystemProxyLedgerStore(dir.DirectoryPath).Read()!;
        Assert.Equal(8080, ledger.Endpoint.Port);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, ledger.Original.Windows);
        Assert.Equal(FakeSystemProxyBackend.AppliedSettings(new SystemProxyEndpoint("127.0.0.1", 8080)), backend.Settings);
    }

    [Fact]
    public async Task Enable_AcceptsIpv6Literal_AndRejectsUnbracketedIpv6()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        SystemProxyCliRun ipv6 = await RunAsync(backend, dir, "enable", "--endpoint", "[::1]:7890", "--json");
        Assert.Equal(0, ipv6.ExitCode);
        Assert.Equal("::1", ipv6.Json().GetProperty("endpoint").GetProperty("host").GetString());
        Assert.Equal(7890, ipv6.Json().GetProperty("endpoint").GetProperty("port").GetInt32());
        Assert.Equal(new SystemProxyEndpoint("::1", 7890), backend.LastAppliedEndpoint);

        SystemProxyCliRun unbracketed = await RunAsync(backend, dir, "enable", "--endpoint", "::1:7890");
        Assert.Equal(2, unbracketed.ExitCode);
        Assert.Contains("IPv6 literals must be bracketed", unbracketed.Stderr);
        Assert.Equal(string.Empty, unbracketed.Stdout);
        Assert.Equal(1, backend.ApplyCount);
    }

    [Fact]
    public async Task Help_And_UsageErrors_UseExitTwoWithoutTouchingTheBackend()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        SystemProxyCliRun help = await RunAsync(backend, dir, "--help");

        Assert.Equal(0, help.ExitCode);
        Assert.Equal(string.Empty, help.Stderr);
        Assert.Contains("Usage: tsubasa-sharp system-proxy status", help.Stdout);
        Assert.Contains("--endpoint HOST:PORT", help.Stdout);
        Assert.Contains("Exit codes:", help.Stdout);
        Assert.Contains("socks5 --system-proxy", help.Stdout);
        Assert.Contains("system-proxy-ledger.json", help.Stdout);

        SystemProxyCliRun noCommand = await RunAsync(backend, dir, "--json");

        Assert.Equal(2, noCommand.ExitCode);
        Assert.Equal(string.Empty, noCommand.Stdout);
        Assert.Contains("missing system-proxy command", noCommand.Stderr);
        Assert.Contains("Try 'tsubasa-sharp system-proxy --help'.", noCommand.Stderr);

        SystemProxyCliRun noEndpoint = await RunAsync(backend, dir, "enable", "--json");
        Assert.Equal(2, noEndpoint.ExitCode);
        Assert.Equal(string.Empty, noEndpoint.Stdout);
        Assert.Contains("missing required option --endpoint HOST:PORT", noEndpoint.Stderr);

        SystemProxyCliRun badPort = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:0", "--json");
        Assert.Equal(2, badPort.ExitCode);
        Assert.Equal(string.Empty, badPort.Stdout);
        Assert.Contains("1..65535", badPort.Stderr);

        SystemProxyCliRun badHost = await RunAsync(backend, dir, "enable", "--endpoint", "bad host:8080");
        Assert.Equal(2, badHost.ExitCode);
        Assert.Contains("--endpoint:", badHost.Stderr);

        SystemProxyCliRun endpointNotAllowed = await RunAsync(backend, dir, "status", "--endpoint", "127.0.0.1:8080");
        Assert.Equal(2, endpointNotAllowed.ExitCode);
        Assert.Contains("--endpoint is only valid with enable", endpointNotAllowed.Stderr);

        SystemProxyCliRun unknown = await RunAsync(backend, dir, "frobnicate");
        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("unknown system-proxy command", unknown.Stderr);

        SystemProxyCliRun unknownOption = await RunAsync(backend, dir, "status", "--bogus");
        Assert.Equal(2, unknownOption.ExitCode);
        Assert.Contains("unknown option '--bogus'", unknownOption.Stderr);

        Assert.Equal(0, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(0, backend.CaptureCount);
        Assert.Equal(0, backend.CompareCount);
        Assert.False(File.Exists(LedgerPath(dir)));
    }

    [Fact]
    public async Task Disable_RestoresOriginalSettingsExactly_DeletesLedger_AndIsRepeatable()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");

        SystemProxyCliRun disable = await RunAsync(backend, dir, "disable", "--json");

        Assert.Equal(0, disable.ExitCode);
        Assert.Equal(string.Empty, disable.Stderr);
        JsonElement root = disable.Json();
        AssertReport(root, "disable", ok: true, "disabled");
        Assert.Equal(JsonValueKind.Null, root.GetProperty("endpoint").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("appliedAt").ValueKind);
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        Assert.Equal(1, backend.RestoreCount);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
        Assert.False(File.Exists(LedgerPath(dir)));
        Assert.False(new SystemProxyLedgerStore(dir.DirectoryPath).Exists);

        SystemProxyCliRun again = await RunAsync(backend, dir, "disable", "--json");

        Assert.Equal(0, again.ExitCode);
        AssertReport(again.Json(), "disable", ok: true, "alreadyDisabled");
        Assert.Equal(1, backend.RestoreCount);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);

        SystemProxyCliRun status = await RunAsync(backend, dir, "status", "--json");
        Assert.Equal("idle", status.Json().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Disable_WithNoLedger_IsIdempotentSuccessWithoutBackendWrites()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        SystemProxyCliRun json = await RunAsync(backend, dir, "disable", "--json");

        Assert.Equal(0, json.ExitCode);
        Assert.Equal(string.Empty, json.Stderr);
        JsonElement root = json.Json();
        AssertReport(root, "disable", ok: true, "alreadyDisabled");
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(0, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(0, backend.CaptureCount);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);

        SystemProxyCliRun text = await RunAsync(backend, dir, "restore");
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("system-proxy: alreadyDisabled", text.Stdout);
        Assert.Equal(0, backend.RestoreCount);
    }

    [Fact]
    public async Task Disable_RestoreFailure_KeepsLedger_AndRecoverCompletesTheRestore()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        backend.FailOnRestore = true;

        SystemProxyCliRun failed = await RunAsync(backend, dir, "disable", "--json");

        Assert.Equal(1, failed.ExitCode);
        Assert.Equal(string.Empty, failed.Stderr);
        JsonElement failure = failed.Json();
        AssertReport(failure, "disable", ok: false, "error");
        Assert.Equal("restoreFailed", failure.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("fake restore failure", failure.GetProperty("error").GetProperty("message").GetString());
        Assert.True(failure.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(7890, failure.GetProperty("endpoint").GetProperty("port").GetInt32());
        Assert.True(File.Exists(LedgerPath(dir)));
        Assert.Equal(FakeSystemProxyBackend.AppliedSettings(new SystemProxyEndpoint("127.0.0.1", 7890)), backend.Settings);
        Assert.Equal(1, backend.RestoreCount);

        backend.FailOnRestore = false;
        SystemProxyCliRun recovered = await RunAsync(backend, dir, "recover", "--json");

        Assert.Equal(0, recovered.ExitCode);
        Assert.Equal(string.Empty, recovered.Stderr);
        JsonElement root = recovered.Json();
        AssertReport(root, "recover", ok: true, "restored");
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("endpoint").ValueKind);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
        Assert.False(File.Exists(LedgerPath(dir)));
        Assert.Equal(2, backend.RestoreCount);

        SystemProxyCliRun status = await RunAsync(backend, dir, "status", "--json");
        Assert.Equal(0, status.ExitCode);
        Assert.Equal("idle", status.Json().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Enable_ApplyFailure_RollsBackAndLeavesNoLedger()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend { FailOnApply = true };

        SystemProxyCliRun failed = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");

        Assert.Equal(1, failed.ExitCode);
        Assert.Equal(string.Empty, failed.Stderr);
        JsonElement root = failed.Json();
        AssertReport(root, "enable", ok: false, "error");
        Assert.Equal("applyFailed", root.GetProperty("error").GetProperty("code").GetString());
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("endpoint").ValueKind);
        Assert.False(File.Exists(LedgerPath(dir)));
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
        Assert.Equal(1, backend.ApplyCount);
        Assert.Equal(1, backend.RestoreCount);

        backend.FailOnApply = false;
        SystemProxyCliRun retried = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        Assert.Equal(0, retried.ExitCode);
        Assert.Equal("enabled", retried.Json().GetProperty("outcome").GetString());
        Assert.Equal(2, backend.ApplyCount);
    }

    [Fact]
    public async Task Enable_ApplyAndRollbackFailure_KeepsLedger_UntilRecover()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend { FailOnApply = true, FailOnRestore = true };

        SystemProxyCliRun failed = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");

        Assert.Equal(1, failed.ExitCode);
        JsonElement root = failed.Json();
        AssertReport(root, "enable", ok: false, "error");
        Assert.Equal("applyFailed", root.GetProperty("error").GetProperty("code").GetString());
        Assert.True(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(7890, root.GetProperty("endpoint").GetProperty("port").GetInt32());
        Assert.True(File.Exists(LedgerPath(dir)));
        Assert.Equal(7890, new SystemProxyLedgerStore(dir.DirectoryPath).Read()!.Endpoint.Port);

        backend.FailOnApply = false;
        backend.FailOnRestore = false;
        SystemProxyCliRun recovered = await RunAsync(backend, dir, "recover", "--json");

        Assert.Equal(0, recovered.ExitCode);
        Assert.Equal("restored", recovered.Json().GetProperty("outcome").GetString());
        Assert.False(recovered.Json().GetProperty("ledgerPresent").GetBoolean());
        Assert.False(File.Exists(LedgerPath(dir)));
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
    }

    [Fact]
    public async Task Recover_NothingToRecover_IsSuccess()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        SystemProxyCliRun json = await RunAsync(backend, dir, "recover", "--json");

        Assert.Equal(0, json.ExitCode);
        Assert.Equal(string.Empty, json.Stderr);
        JsonElement root = json.Json();
        AssertReport(root, "recover", ok: true, "nothingToRecover");
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(0, backend.CaptureCount);

        SystemProxyCliRun text = await RunAsync(backend, dir, "recover");
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("system-proxy: nothingToRecover", text.Stdout);
    }

    [Fact]
    public async Task Recover_AlreadyRestored_DropsLedgerWithoutRestoringAgain()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        backend.SetOriginalSettings();

        SystemProxyCliRun recovered = await RunAsync(backend, dir, "recover", "--json");

        Assert.Equal(0, recovered.ExitCode);
        JsonElement root = recovered.Json();
        AssertReport(root, "recover", ok: true, "alreadyRestored");
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
        Assert.False(File.Exists(LedgerPath(dir)));
    }

    [Fact]
    public async Task Recover_SkippedUserModified_LeavesUserSettingsAndDropsLedger()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        backend.SetUserSettings("user-proxy.invalid:9999");
        WindowsProxySettings userSettings = backend.Settings;

        SystemProxyCliRun recovered = await RunAsync(backend, dir, "recover", "--json");

        Assert.Equal(0, recovered.ExitCode);
        JsonElement root = recovered.Json();
        AssertReport(root, "recover", ok: true, "skippedUserModified");
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(userSettings, backend.Settings);
        Assert.False(File.Exists(LedgerPath(dir)));
    }

    [Fact]
    public async Task CorruptLedger_IsPreserved_AndEveryCommandReportsLedgerCorrupt()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        string ledgerPath = LedgerPath(dir);
        File.WriteAllText(ledgerPath, "{ this is not a system proxy ledger");

        SystemProxyCliRun status = await RunAsync(backend, dir, "status", "--json");

        Assert.Equal(1, status.ExitCode);
        Assert.Equal(string.Empty, status.Stderr);
        JsonElement statusRoot = status.Json();
        AssertReport(statusRoot, "status", ok: false, "ledgerUnreadable");
        Assert.Equal("ledgerCorrupt", statusRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.True(statusRoot.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal("{ this is not a system proxy ledger", File.ReadAllText(ledgerPath));

        SystemProxyCliRun recover = await RunAsync(backend, dir, "recover", "--json");
        Assert.Equal(1, recover.ExitCode);
        JsonElement recoverRoot = recover.Json();
        AssertReport(recoverRoot, "recover", ok: false, "error");
        Assert.Equal("ledgerCorrupt", recoverRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.True(recoverRoot.GetProperty("ledgerPresent").GetBoolean());
        Assert.Equal("{ this is not a system proxy ledger", File.ReadAllText(ledgerPath));

        SystemProxyCliRun disable = await RunAsync(backend, dir, "disable", "--json");
        Assert.Equal(1, disable.ExitCode);
        Assert.Equal("ledgerCorrupt", disable.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("{ this is not a system proxy ledger", File.ReadAllText(ledgerPath));

        SystemProxyCliRun enable = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        Assert.Equal(1, enable.ExitCode);
        Assert.Equal("ledgerCorrupt", enable.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("{ this is not a system proxy ledger", File.ReadAllText(ledgerPath));

        SystemProxyCliRun text = await RunAsync(backend, dir, "recover");
        Assert.Equal(1, text.ExitCode);
        Assert.Equal(string.Empty, text.Stdout);
        Assert.Contains("tsubasa-sharp: system-proxy: ledgerCorrupt:", text.Stderr);

        Assert.Equal(0, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(0, backend.CompareCount);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
    }

    [Fact]
    public async Task ForeignBackendLedger_IsRejectedAsCorruptAndPreserved()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        var store = new SystemProxyLedgerStore(dir.DirectoryPath);
        store.Write(new SystemProxyLedger
        {
            BackendName = "another-backend",
            Endpoint = SystemProxyEndpoint.Loopback(7890),
            Original = new SystemProxyOriginalSettings { Windows = FakeSystemProxyBackend.InitialSettings },
            AppliedAtUtc = DateTimeOffset.UtcNow,
        });
        string before = File.ReadAllText(store.LedgerPath);

        SystemProxyCliRun recover = await RunAsync(backend, dir, "recover", "--json");

        Assert.Equal(1, recover.ExitCode);
        Assert.Equal("ledgerCorrupt", recover.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllText(store.LedgerPath));
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(FakeSystemProxyBackend.InitialSettings, backend.Settings);
    }

    [Fact]
    public async Task UnsupportedBackend_WithoutLedger_IsReportedHonestly_AndIdleCommandsSucceed()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend { IsSupported = false };

        SystemProxyCliRun status = await RunAsync(backend, dir, "status", "--json");

        Assert.Equal(0, status.ExitCode);
        JsonElement statusRoot = status.Json();
        AssertReport(statusRoot, "status", ok: true, "idle");
        Assert.False(statusRoot.GetProperty("supported").GetBoolean());
        Assert.Empty(statusRoot.GetProperty("roles").EnumerateArray());
        Assert.False(statusRoot.GetProperty("ledgerPresent").GetBoolean());

        SystemProxyCliRun enable = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        Assert.Equal(1, enable.ExitCode);
        JsonElement enableRoot = enable.Json();
        AssertReport(enableRoot, "enable", ok: false, "error");
        Assert.False(enableRoot.GetProperty("supported").GetBoolean());
        Assert.Equal("unsupported", enableRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.False(enableRoot.GetProperty("ledgerPresent").GetBoolean());

        SystemProxyCliRun disable = await RunAsync(backend, dir, "disable", "--json");
        Assert.Equal(0, disable.ExitCode);
        AssertReport(disable.Json(), "disable", ok: true, "alreadyDisabled");

        SystemProxyCliRun recover = await RunAsync(backend, dir, "recover", "--json");
        Assert.Equal(0, recover.ExitCode);
        AssertReport(recover.Json(), "recover", ok: true, "nothingToRecover");

        Assert.Equal(0, backend.ApplyCount);
        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(0, backend.CaptureCount);
        Assert.False(File.Exists(LedgerPath(dir)));
    }

    [Fact]
    public async Task UnsupportedBackend_WithLedger_PreservesIt_AndRecoveryIsAnError()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890", "--json");
        string before = File.ReadAllText(LedgerPath(dir));
        backend.IsSupported = false;

        SystemProxyCliRun status = await RunAsync(backend, dir, "status", "--json");

        Assert.Equal(0, status.ExitCode);
        JsonElement statusRoot = status.Json();
        AssertReport(statusRoot, "status", ok: true, "ledgerPresent");
        Assert.False(statusRoot.GetProperty("supported").GetBoolean());
        Assert.Equal(7890, statusRoot.GetProperty("endpoint").GetProperty("port").GetInt32());

        SystemProxyCliRun disable = await RunAsync(backend, dir, "disable", "--json");
        Assert.Equal(1, disable.ExitCode);
        Assert.Equal("unsupported", disable.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllText(LedgerPath(dir)));

        SystemProxyCliRun recover = await RunAsync(backend, dir, "recover", "--json");
        Assert.Equal(1, recover.ExitCode);
        Assert.Equal("unsupported", recover.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllText(LedgerPath(dir)));

        SystemProxyCliRun enable = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:8080", "--json");
        Assert.Equal(1, enable.ExitCode);
        Assert.Equal("unsupported", enable.Json().GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllText(LedgerPath(dir)));

        Assert.Equal(0, backend.RestoreCount);
        Assert.Equal(1, backend.ApplyCount);
        Assert.Equal(FakeSystemProxyBackend.AppliedSettings(new SystemProxyEndpoint("127.0.0.1", 7890)), backend.Settings);
    }

    [Fact]
    public async Task TextOutput_EnableThenDisable_ReportsOutcomeFields()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();

        SystemProxyCliRun enable = await RunAsync(backend, dir, "enable", "--endpoint", "127.0.0.1:7890");

        Assert.Equal(0, enable.ExitCode);
        Assert.Equal(string.Empty, enable.Stderr);
        Assert.Contains("system-proxy: enabled", enable.Stdout);
        Assert.Contains("supported: true", enable.Stdout);
        Assert.Contains("backend: fake-backend", enable.Stdout);
        Assert.Contains("roles: http, https", enable.Stdout);
        Assert.Contains("ledger: present", enable.Stdout);
        Assert.Contains("endpoint: 127.0.0.1:7890", enable.Stdout);
        Assert.Contains("appliedAt: ", enable.Stdout);

        SystemProxyCliRun status = await RunAsync(backend, dir, "status");
        Assert.Equal(0, status.ExitCode);
        Assert.Contains("system-proxy: ledgerPresent", status.Stdout);
        Assert.Contains("endpoint: 127.0.0.1:7890", status.Stdout);

        SystemProxyCliRun disable = await RunAsync(backend, dir, "disable");
        Assert.Equal(0, disable.ExitCode);
        Assert.Equal(string.Empty, disable.Stderr);
        Assert.Contains("system-proxy: disabled", disable.Stdout);
        Assert.Contains("ledger: absent", disable.Stdout);
        Assert.DoesNotContain("endpoint:", disable.Stdout);
    }

    [Fact]
    public async Task CancelledToken_IsAnOperationalCancelledFailure_WithoutTouchingTheLedger()
    {
        using var dir = new SystemProxyTempDir();
        var backend = new FakeSystemProxyBackend();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        int exitCode = await SystemProxyCommand.RunAsync(
            ["enable", "--endpoint", "127.0.0.1:7890", "--json"],
            stdout,
            stderr,
            cts.Token,
            _ => new SystemProxyManager(backend, new SystemProxyLedgerStore(dir.DirectoryPath)));

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        using JsonDocument document = JsonDocument.Parse(stdout.ToString());
        JsonElement root = document.RootElement;
        AssertReport(root, "enable", ok: false, "error");
        Assert.Equal("cancelled", root.GetProperty("error").GetProperty("code").GetString());
        Assert.False(root.GetProperty("ledgerPresent").GetBoolean());
        Assert.False(File.Exists(LedgerPath(dir)));
        Assert.Equal(0, backend.ApplyCount);
    }
}

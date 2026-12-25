namespace TsubasaSharp.SystemProxy.Tests;

public sealed class GsettingsSystemProxyBackendTests
{
    private const string Proxy = "org.gnome.system.proxy";
    private const string Http = "org.gnome.system.proxy.http";
    private const string Https = "org.gnome.system.proxy.https";
    private const string Socks = "org.gnome.system.proxy.socks";

    [Fact]
    public void Constructor_ProbesModeThroughGsettings_AndIsSupportedOnSuccess()
    {
        var fake = new FakeGsettings();

        var backend = new GsettingsSystemProxyBackend(fake);

        Assert.True(backend.IsSupported);
        Assert.Equal(GsettingsSystemProxyBackend.BackendName, backend.Name);
        var probe = Assert.Single(fake.Calls);
        Assert.Equal("gsettings", probe.FileName);
        Assert.Equal(["get", Proxy, "mode"], probe.Arguments);
    }

    [Fact]
    public void Constructor_ProbeFailureOrMissingTool_IsUnsupported_AndOperationsThrowUnsupported()
    {
        var failing = new FakeGsettings { ProbeSucceeds = false };
        var backend = new GsettingsSystemProxyBackend(failing);

        Assert.False(backend.IsSupported);
        Assert.Equal(SystemProxyErrorCode.Unsupported, Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal()).Code);
        Assert.Equal(SystemProxyErrorCode.Unsupported, Assert.Throws<SystemProxyException>(() => backend.Apply(SystemProxyEndpoint.Loopback(7890))).Code);
        Assert.Equal(SystemProxyErrorCode.Unsupported, Assert.Throws<SystemProxyException>(() => backend.Restore(new SystemProxyOriginalSettings { Linux = ProxyTestData.LinuxOriginal() })).Code);
        Assert.Equal(SystemProxyErrorCode.Unsupported, Assert.Throws<SystemProxyException>(() => backend.CompareWithLedger(ProxyTestData.LinuxLedger())).Code);
        Assert.Single(failing.Calls);

        var missing = new FakeProcessRunner((_, _) => throw new InvalidOperationException("No such file or directory"));
        var missingBackend = new GsettingsSystemProxyBackend(missing);
        Assert.False(missingBackend.IsSupported);
        Assert.Equal(SystemProxyErrorCode.Unsupported, Assert.Throws<SystemProxyException>(() => missingBackend.CaptureOriginal()).Code);
        Assert.Single(missing.Calls);
    }

    [Fact]
    public void CaptureOriginal_ReadsModeIgnoreHostsAndEveryProtocol()
    {
        var (fake, backend) = Create();
        SeedOriginal(fake);
        fake.Calls.Clear();

        var captured = backend.CaptureOriginal();

        AssertLinuxEquals(ProxyTestData.LinuxOriginal(), captured.Linux);
        string[] expected =
        [
            "get org.gnome.system.proxy mode",
            "get org.gnome.system.proxy ignore-hosts",
            "get org.gnome.system.proxy.http host",
            "get org.gnome.system.proxy.http port",
            "get org.gnome.system.proxy.https host",
            "get org.gnome.system.proxy.https port",
            "get org.gnome.system.proxy.socks host",
            "get org.gnome.system.proxy.socks port",
        ];
        Assert.Equal(expected, fake.Calls.Select(c => $"{c.Arguments[0]} {c.Arguments[1]} {c.Arguments[2]}"));
        Assert.All(fake.Calls, call => Assert.Equal("gsettings", call.FileName));
    }

    [Fact]
    public void CaptureOriginal_AcceptsTypeAnnotationEmptyArrayAndUint32Port()
    {
        var (fake, backend) = Create();
        fake.SetRaw(Proxy, "mode", "'none'");
        fake.SetRaw(Proxy, "ignore-hosts", "@as []");
        fake.SetRaw(Http, "port", "uint32 3128");

        var captured = backend.CaptureOriginal().Linux;

        Assert.NotNull(captured);
        Assert.Equal("none", captured.Mode);
        Assert.Empty(captured.IgnoreHosts);
        Assert.Equal(3128, captured.Http.Port);
        Assert.Equal(string.Empty, captured.Http.Host);
        Assert.Equal(new LinuxProxyProtocolSettings { Host = string.Empty, Port = 0 }, captured.Https);
    }

    [Fact]
    public void Apply_WritesEveryProtocolAndIgnoreHosts_ThenModeLast()
    {
        var (fake, backend) = Create();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        fake.Calls.Clear();

        backend.Apply(endpoint);

        Assert.Equal(8, fake.Calls.Count);
        Assert.Equal(
            ["http host", "http port", "https host", "https port", "socks host", "socks port", "ignore-hosts", "mode"],
            fake.Calls.Select(KeyOf));
        Assert.All(fake.Calls, call =>
        {
            Assert.Equal("gsettings", call.FileName);
            Assert.Equal("set", call.Arguments[0]);
        });
        Assert.Equal(["set", Proxy, "mode", "'manual'"], fake.Calls[^1].Arguments);
        foreach (var schema in new[] { Http, Https, Socks })
        {
            Assert.Equal("'127.0.0.1'", fake.GetRaw(schema, "host"));
            Assert.Equal("7890", fake.GetRaw(schema, "port"));
        }

        Assert.Equal(
            GsettingsGVariant.FormatStringArray(GsettingsSystemProxyBackend.DefaultIgnoreHosts),
            fake.GetRaw(Proxy, "ignore-hosts"));
        Assert.Equal("'manual'", fake.GetRaw(Proxy, "mode"));
    }

    [Fact]
    public void Apply_ThenCompare_Restore_ReportsAppliedOriginalAndModified()
    {
        var (fake, backend) = Create();
        SeedOriginal(fake);
        var original = backend.CaptureOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var ledger = ProxyTestData.LinuxLedger(original.Linux, endpoint);

        backend.Apply(endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));
        Assert.Equal("'manual'", fake.GetRaw(Proxy, "mode"));

        backend.Restore(ledger.Original);
        Assert.Equal(["set", Proxy, "mode", "'auto'"], fake.Calls[^1].Arguments);
        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));
        AssertLinuxEquals(ProxyTestData.LinuxOriginal(), backend.CaptureOriginal().Linux);
        Assert.Equal("'auto'", fake.GetRaw(Proxy, "mode"));
        Assert.Equal(
            GsettingsGVariant.FormatStringArray(ProxyTestData.LinuxOriginal().IgnoreHosts),
            fake.GetRaw(Proxy, "ignore-hosts"));
        Assert.Equal("'old.proxy.example.test'", fake.GetRaw(Http, "host"));
        Assert.Equal("3128", fake.GetRaw(Http, "port"));
        Assert.Equal("''", fake.GetRaw(Https, "host"));
        Assert.Equal("0", fake.GetRaw(Https, "port"));

        fake.SetRaw(Proxy, "mode", "'none'");
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
    }

    [Fact]
    public void Restore_FromCleanDefaults_WritesEmptyHostsZeroPortsAndOriginalMode()
    {
        var (fake, backend) = Create();
        var original = backend.CaptureOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);

        backend.Apply(endpoint);
        backend.Restore(original);

        Assert.Equal(["set", Proxy, "mode", "'none'"], fake.Calls[^1].Arguments);
        foreach (var schema in new[] { Http, Https, Socks })
        {
            Assert.Equal("''", fake.GetRaw(schema, "host"));
            Assert.Equal("0", fake.GetRaw(schema, "port"));
        }

        Assert.Equal("[]", fake.GetRaw(Proxy, "ignore-hosts"));
        Assert.Equal("'none'", fake.GetRaw(Proxy, "mode"));
        AssertLinuxEquals(original.Linux!, backend.CaptureOriginal().Linux);
        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ProxyTestData.LinuxLedger(original.Linux, endpoint)));
    }

    [Fact]
    public void Apply_Ipv6Endpoint_WritesBareHostAndComparesApplied()
    {
        var (fake, backend) = Create();
        var original = backend.CaptureOriginal();
        var endpoint = new SystemProxyEndpoint("::1", 8080);

        backend.Apply(endpoint);

        foreach (var schema in new[] { Http, Https, Socks })
        {
            Assert.Equal("'::1'", fake.GetRaw(schema, "host"));
            Assert.Equal("8080", fake.GetRaw(schema, "port"));
        }

        Assert.Equal(
            SystemProxySettingsMatch.Applied,
            backend.CompareWithLedger(ProxyTestData.LinuxLedger(original.Linux, endpoint)));
    }

    [Fact]
    public void CompareWithLedger_ReportsModified_WhenAnyAppliedFieldChanges()
    {
        var (fake, backend) = Create();
        SeedOriginal(fake);
        var original = backend.CaptureOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var ledger = ProxyTestData.LinuxLedger(original.Linux, endpoint);
        backend.Apply(endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        fake.SetRaw(Proxy, "mode", "'auto'");
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));

        backend.Apply(endpoint);
        fake.SetRaw(Http, "port", "9999");
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));

        backend.Apply(endpoint);
        fake.SetRaw(Proxy, "ignore-hosts", "['localhost']");
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));

        backend.Apply(endpoint);
        fake.SetRaw(Socks, "host", "'user.proxy.example.test'");
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
    }

    [Fact]
    public void WrongPlatformLedgers_AreLedgerCorrupt_AndNoCommandsAreRun()
    {
        var (fake, backend) = Create();
        fake.Calls.Clear();

        var compare = Assert.Throws<SystemProxyException>(() => backend.CompareWithLedger(ProxyTestData.WindowsLedger()));
        var restore = Assert.Throws<SystemProxyException>(() => backend.Restore(new SystemProxyOriginalSettings
        {
            Windows = ProxyTestData.WindowsOriginal(),
        }));

        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, compare.Code);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, restore.Code);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void CaptureFailure_OnNonZeroExit_IsSettingsUnavailable_WithCommandDetail()
    {
        var (fake, backend) = Create();
        fake.Intercept = command => command.Arguments.Length >= 3 && command.Arguments[0] == "get" && command.Arguments[2] == "mode"
            ? new ProcessResult(1, string.Empty, "No such schema")
            : null;

        var exception = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, exception.Code);
        Assert.Contains("gsettings get org.gnome.system.proxy mode", exception.Message);
        Assert.Contains("exit code 1", exception.Message);
        Assert.Contains("No such schema", exception.Message);
    }

    [Fact]
    public void CaptureFailure_OnMalformedOutput_IsSettingsUnavailable_WithFormatExceptionInner()
    {
        var (fake, backend) = Create();
        fake.Intercept = command => command.Arguments.Length >= 3 && command.Arguments[0] == "get" && command.Arguments[2] == "mode"
            ? new ProcessResult(0, "manual\n", string.Empty)
            : null;

        var exception = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, exception.Code);
        Assert.IsType<FormatException>(exception.InnerException);
    }

    [Fact]
    public void CaptureFailure_WhenRunnerThrows_IsSettingsUnavailable_WithInnerException()
    {
        var (fake, backend) = Create();
        fake.Intercept = _ => throw new IOException("dbus down");

        var exception = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, exception.Code);
        Assert.IsType<IOException>(exception.InnerException);
    }

    [Fact]
    public void ApplyFailure_OnSet_IsApplyFailed_AndNeverWritesMode()
    {
        var (fake, backend) = Create();
        fake.Intercept = command => command.Arguments.Length >= 4
            && command.Arguments[0] == "set"
            && command.Arguments[1] == Socks
            && command.Arguments[2] == "port"
            ? new ProcessResult(1, string.Empty, "dconf write failed")
            : null;

        var exception = Assert.Throws<SystemProxyException>(() => backend.Apply(SystemProxyEndpoint.Loopback(7890)));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, exception.Code);
        Assert.Contains("gsettings set org.gnome.system.proxy.socks port 7890", exception.Message);
        Assert.Contains("exit code 1", exception.Message);
        Assert.Contains("dconf write failed", exception.Message);
        Assert.Equal("'none'", fake.GetRaw(Proxy, "mode"));
        Assert.DoesNotContain(fake.Calls, call => call.Arguments.Length == 4 && call.Arguments[0] == "set" && call.Arguments[2] == "mode");
    }

    [Fact]
    public void ApplyFailure_WhenRunnerThrows_IsApplyFailed_WithInnerException()
    {
        var (fake, backend) = Create();
        fake.Intercept = _ => throw new InvalidOperationException("runner exploded");

        var exception = Assert.Throws<SystemProxyException>(() => backend.Apply(SystemProxyEndpoint.Loopback(7890)));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, exception.Code);
        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Equal("'none'", fake.GetRaw(Proxy, "mode"));
    }

    [Fact]
    public void RestoreFailure_IsRestoreFailed_AndCanBeRetried()
    {
        var (fake, backend) = Create();
        SeedOriginal(fake);
        var original = backend.CaptureOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var ledger = ProxyTestData.LinuxLedger(original.Linux, endpoint);
        backend.Apply(endpoint);
        fake.Intercept = command => command.Arguments.Length >= 4
            && command.Arguments[0] == "set"
            && command.Arguments[1] == Http
            && command.Arguments[2] == "host"
            ? new ProcessResult(1, string.Empty, "dconf is read-only")
            : null;

        var exception = Assert.Throws<SystemProxyException>(() => backend.Restore(original));

        Assert.Equal(SystemProxyErrorCode.RestoreFailed, exception.Code);
        Assert.Contains("gsettings set org.gnome.system.proxy.http host", exception.Message);
        Assert.Contains("dconf is read-only", exception.Message);
        Assert.Equal("'manual'", fake.GetRaw(Proxy, "mode"));

        fake.Intercept = null;
        backend.Restore(original);
        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));
        AssertLinuxEquals(ProxyTestData.LinuxOriginal(), backend.CaptureOriginal().Linux);
    }

    private static (FakeGsettings Fake, GsettingsSystemProxyBackend Backend) Create()
    {
        var fake = new FakeGsettings();
        var backend = new GsettingsSystemProxyBackend(fake);
        Assert.True(backend.IsSupported);
        return (fake, backend);
    }

    private static void SeedOriginal(FakeGsettings fake)
    {
        fake.SetRaw(Proxy, "mode", "'auto'");
        fake.SetRaw(Proxy, "ignore-hosts", "['localhost', '*.example.test']");
        fake.SetRaw(Http, "host", "'old.proxy.example.test'");
        fake.SetRaw(Http, "port", "3128");
        fake.SetRaw(Https, "host", "''");
        fake.SetRaw(Https, "port", "0");
        fake.SetRaw(Socks, "host", "'127.0.0.1'");
        fake.SetRaw(Socks, "port", "1080");
    }

    private static string KeyOf(RecordedCommand command) =>
        command.Arguments[1] == Proxy
            ? command.Arguments[2]
            : command.Arguments[1][(Proxy.Length + 1)..] + " " + command.Arguments[2];

    private static void AssertLinuxEquals(LinuxProxySettings expected, LinuxProxySettings? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Mode, actual.Mode);
        Assert.Equal(expected.IgnoreHosts, actual.IgnoreHosts);
        Assert.Equal(expected.Http, actual.Http);
        Assert.Equal(expected.Https, actual.Https);
        Assert.Equal(expected.Socks, actual.Socks);
    }
}

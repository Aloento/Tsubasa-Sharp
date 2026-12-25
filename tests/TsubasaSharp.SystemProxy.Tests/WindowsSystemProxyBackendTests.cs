using System.ComponentModel;

namespace TsubasaSharp.SystemProxy.Tests;

public sealed class WindowsSystemProxyBackendTests
{
    [Fact]
    public void CaptureOriginal_ReadsAllFourValuesWithTheirKinds()
    {
        var original = ProxyTestData.WindowsOriginal();
        var registry = new InMemoryWindowsRegistry();
        registry.Seed(original);
        var backend = new WindowsSystemProxyBackend(registry);

        var captured = backend.CaptureOriginal();

        Assert.Equal(WindowsSystemProxyBackend.BackendName, backend.Name);
        Assert.True(backend.IsSupported);
        Assert.Equal(original, captured.Windows);
        Assert.Null(captured.Linux);
        Assert.Null(captured.MacOs);
        Assert.Equal(
            ["get:ProxyEnable", "get:ProxyServer", "get:ProxyOverride", "get:AutoConfigURL"],
            registry.Operations);
    }

    [Fact]
    public void CaptureOriginal_WhenNoValuesExist_ReturnsNulls()
    {
        var backend = new WindowsSystemProxyBackend(new InMemoryWindowsRegistry());

        var captured = backend.CaptureOriginal().Windows;

        Assert.NotNull(captured);
        Assert.Null(captured.ProxyEnable);
        Assert.Null(captured.ProxyServer);
        Assert.Null(captured.ProxyOverride);
        Assert.Null(captured.AutoConfigUrl);
    }

    [Fact]
    public void Apply_WritesManualSettings_DisablesPac_AndNotifiesInOrder()
    {
        var original = ProxyTestData.WindowsOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var registry = new InMemoryWindowsRegistry();
        registry.Seed(original);
        var notifier = new RecordingWinInetNotifier();
        var backend = new WindowsSystemProxyBackend(registry, notifier);

        backend.Apply(endpoint);

        Assert.Equal(ProxyTestData.WindowsApplied(endpoint), registry.Snapshot());
        Assert.Equal(WindowsRegistryValue.FromDWord(1), registry[WindowsSystemProxyBackend.ProxyEnableValueName]);
        Assert.Equal("http=127.0.0.1:7890;https=127.0.0.1:7890", registry[WindowsSystemProxyBackend.ProxyServerValueName]!.StringValue);
        Assert.Equal(WindowsSystemProxyBackend.DefaultBypassList, registry[WindowsSystemProxyBackend.ProxyOverrideValueName]!.StringValue);
        Assert.Null(registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]);
        Assert.Equal(
            ["set:ProxyServer", "set:ProxyOverride", "set:ProxyEnable", "delete:AutoConfigURL"],
            registry.Operations);
        Assert.Equal(["settings-changed", "refresh"], notifier.Calls);
    }

    [Fact]
    public void DefaultBypassList_CoversLoopbackPrivateRangesAndLocalNames()
    {
        var entries = WindowsSystemProxyBackend.DefaultBypassList.Split(';');
        Assert.Equal(21, entries.Length);
        Assert.Contains("localhost", entries);
        Assert.Contains("127.*", entries);
        Assert.Contains("10.*", entries);
        Assert.Contains("192.168.*", entries);
        Assert.Contains("<local>", entries);
        for (var second = 16; second <= 31; second++)
        {
            Assert.Contains($"172.{second}.*", entries);
        }

        Assert.DoesNotContain("172.*", entries);
    }

    [Fact]
    public void Apply_FromCleanRegistry_CreatesValues_AndRestoreRemovesThemAgain()
    {
        var registry = new InMemoryWindowsRegistry();
        var notifier = new RecordingWinInetNotifier();
        var backend = new WindowsSystemProxyBackend(registry, notifier);
        var endpoint = new SystemProxyEndpoint("::1", 8080);
        var original = backend.CaptureOriginal();
        Assert.Empty(registry.Values);

        backend.Apply(endpoint);
        Assert.Equal("http=[::1]:8080;https=[::1]:8080", registry[WindowsSystemProxyBackend.ProxyServerValueName]!.StringValue);

        backend.Restore(original);
        Assert.Empty(registry.Values);
        Assert.Equal(ProxyTestData.WindowsLedger(original.Windows, endpoint).Original.Windows, backend.CaptureOriginal().Windows);
        Assert.Equal(
            ["settings-changed", "refresh", "settings-changed", "refresh"],
            notifier.Calls);
    }

    [Fact]
    public void ApplyThenRestore_RestoresExactPreviousValues_Kinds_DisabledStateAndPac()
    {
        var original = ProxyTestData.WindowsOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var registry = new InMemoryWindowsRegistry();
        registry.Seed(original);
        var notifier = new RecordingWinInetNotifier();
        var backend = new WindowsSystemProxyBackend(registry, notifier);
        var ledger = ProxyTestData.WindowsLedger(original, endpoint);

        backend.Apply(endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        backend.Restore(ledger.Original);

        Assert.Equal(original, registry.Snapshot());
        Assert.Equal(WindowsRegistryValueKind.DWord, registry[WindowsSystemProxyBackend.ProxyEnableValueName]!.Kind);
        Assert.Equal(0, registry[WindowsSystemProxyBackend.ProxyEnableValueName]!.DWordValue);
        Assert.Equal(WindowsRegistryValueKind.ExpandString, registry[WindowsSystemProxyBackend.ProxyOverrideValueName]!.Kind);
        Assert.Equal(WindowsRegistryValueKind.String, registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]!.Kind);
        Assert.Equal("http://pac.example.test/proxy.pac", registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]!.StringValue);
        Assert.Equal(4, notifier.Calls.Count);
        Assert.Equal(["settings-changed", "refresh"], notifier.Calls.TakeLast(2));
        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));
    }

    [Fact]
    public void Restore_KeepsDisabledStateAndOldServerValues()
    {
        var original = new WindowsProxySettings
        {
            ProxyEnable = WindowsRegistryValue.FromDWord(0),
            ProxyServer = WindowsRegistryValue.FromString("stale.proxy.example.test:8080"),
            ProxyOverride = WindowsRegistryValue.FromString("*.example.test"),
        };
        var registry = new InMemoryWindowsRegistry();
        registry.Seed(original);
        var backend = new WindowsSystemProxyBackend(registry);
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var ledger = ProxyTestData.WindowsLedger(original, endpoint);

        backend.Apply(endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));
        backend.Restore(ledger.Original);

        Assert.Equal(original, registry.Snapshot());
        Assert.Equal(0, registry[WindowsSystemProxyBackend.ProxyEnableValueName]!.DWordValue);
        Assert.Null(registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]);
    }

    [Fact]
    public void CompareWithLedger_ReportsAppliedOriginalAndModified()
    {
        var original = ProxyTestData.WindowsOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var registry = new InMemoryWindowsRegistry();
        var backend = new WindowsSystemProxyBackend(registry);
        var ledger = ProxyTestData.WindowsLedger(original, endpoint);
        Action<WindowsProxySettings>[] mutations =
        [
            settings => registry.Seed(WindowsSystemProxyBackend.ProxyEnableValueName, WindowsRegistryValue.FromDWord(0)),
            settings => registry.Seed(WindowsSystemProxyBackend.ProxyServerValueName, WindowsRegistryValue.FromString("user.proxy.example.test:9999")),
            settings => registry.Seed(WindowsSystemProxyBackend.ProxyOverrideValueName, WindowsRegistryValue.FromString("localhost")),
            settings => registry.Seed(WindowsSystemProxyBackend.AutoConfigUrlValueName, WindowsRegistryValue.FromString("http://user-pac.example.test/proxy.pac")),
        ];

        foreach (var mutate in mutations)
        {
            registry.Seed(original);
            backend.Apply(endpoint);
            Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

            mutate(original);
            Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
        }

        registry.Seed(original);
        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));
    }

    [Fact]
    public void CompareAndRestore_RejectLedgersFromAnotherPlatform_AsLedgerCorrupt()
    {
        var registry = new InMemoryWindowsRegistry();
        var notifier = new RecordingWinInetNotifier();
        var backend = new WindowsSystemProxyBackend(registry, notifier);

        var compare = Assert.Throws<SystemProxyException>(() => backend.CompareWithLedger(ProxyTestData.LinuxLedger()));
        var restore = Assert.Throws<SystemProxyException>(() => backend.Restore(new SystemProxyOriginalSettings
        {
            Linux = ProxyTestData.LinuxOriginal(),
        }));

        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, compare.Code);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, restore.Code);
        Assert.Empty(registry.Operations);
        Assert.Empty(notifier.Calls);
    }

    [Fact]
    public void CaptureFailure_IsSettingsUnavailable_AndComparePropagatesIt()
    {
        var registry = new InMemoryWindowsRegistry { FailOnGet = _ => new IOException("denied") };
        var backend = new WindowsSystemProxyBackend(registry);

        var exception = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());
        var compare = Assert.Throws<SystemProxyException>(() => backend.CompareWithLedger(ProxyTestData.WindowsLedger()));

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, exception.Code);
        Assert.IsType<IOException>(exception.InnerException);
        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, compare.Code);
    }

    [Fact]
    public void ApplyFailure_OnSet_IsApplyFailed_AndDoesNotNotify()
    {
        var registry = new InMemoryWindowsRegistry
        {
            FailOnSet = (name, _) => name == WindowsSystemProxyBackend.ProxyEnableValueName ? new IOException("denied") : null,
        };
        var notifier = new RecordingWinInetNotifier();
        var backend = new WindowsSystemProxyBackend(registry, notifier);

        var exception = Assert.Throws<SystemProxyException>(() => backend.Apply(SystemProxyEndpoint.Loopback(7890)));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, exception.Code);
        Assert.IsType<IOException>(exception.InnerException);
        Assert.Empty(notifier.Calls);
        Assert.Equal("http=127.0.0.1:7890;https=127.0.0.1:7890", registry[WindowsSystemProxyBackend.ProxyServerValueName]!.StringValue);
    }

    [Fact]
    public void ApplyFailure_OnPacDelete_IsApplyFailed_AndDoesNotNotify()
    {
        var registry = new InMemoryWindowsRegistry();
        registry.Seed(ProxyTestData.WindowsOriginal());
        registry.FailOnDelete = name => name == WindowsSystemProxyBackend.AutoConfigUrlValueName ? new IOException("denied") : null;
        var notifier = new RecordingWinInetNotifier();
        var backend = new WindowsSystemProxyBackend(registry, notifier);

        var exception = Assert.Throws<SystemProxyException>(() => backend.Apply(SystemProxyEndpoint.Loopback(7890)));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, exception.Code);
        Assert.IsType<IOException>(exception.InnerException);
        Assert.Empty(notifier.Calls);
    }

    [Fact]
    public void ApplyFailure_FromWinInetNotification_IsApplyFailed()
    {
        var registry = new InMemoryWindowsRegistry();
        var notifier = new RecordingWinInetNotifier
        {
            FailOn = call => call == "refresh" ? new Win32Exception(87, "parameter incorrect") : null,
        };
        var backend = new WindowsSystemProxyBackend(registry, notifier);

        var exception = Assert.Throws<SystemProxyException>(() => backend.Apply(SystemProxyEndpoint.Loopback(7890)));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, exception.Code);
        Assert.IsType<Win32Exception>(exception.InnerException);
        Assert.Equal(["settings-changed", "refresh"], notifier.Calls);
        Assert.Equal(WindowsRegistryValue.FromDWord(1), registry[WindowsSystemProxyBackend.ProxyEnableValueName]);
    }

    [Fact]
    public void RestoreFailure_IsRestoreFailed_AndCanBeRetried()
    {
        var original = ProxyTestData.WindowsOriginal();
        var endpoint = SystemProxyEndpoint.Loopback(7890);
        var registry = new InMemoryWindowsRegistry();
        registry.Seed(original);
        var notifier = new RecordingWinInetNotifier();
        var backend = new WindowsSystemProxyBackend(registry, notifier);
        var ledger = ProxyTestData.WindowsLedger(original, endpoint);
        backend.Apply(endpoint);
        registry.FailOnSet = (name, _) => name == WindowsSystemProxyBackend.ProxyEnableValueName ? new IOException("denied") : null;

        var exception = Assert.Throws<SystemProxyException>(() => backend.Restore(ledger.Original));

        Assert.Equal(SystemProxyErrorCode.RestoreFailed, exception.Code);
        Assert.IsType<IOException>(exception.InnerException);
        Assert.Equal(2, notifier.Calls.Count);
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));

        registry.FailOnSet = null;
        backend.Restore(ledger.Original);
        Assert.Equal(original, registry.Snapshot());
        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));
        Assert.Equal(4, notifier.Calls.Count);
    }

    [Fact]
    public void InjectedRegistry_WithoutNotifier_UsesNoOpNotifications_AndWorksOnAnyOS()
    {
        var registry = new InMemoryWindowsRegistry();
        var backend = new WindowsSystemProxyBackend(registry);

        Assert.True(backend.IsSupported);
        backend.Apply(SystemProxyEndpoint.Loopback(7890));

        Assert.Equal(WindowsRegistryValue.FromDWord(1), registry[WindowsSystemProxyBackend.ProxyEnableValueName]);
    }

    [Fact]
    public void DefaultConstruction_IsSupportedExactlyOnWindows_AndDoesNotReadRegistry()
    {
        var backend = new WindowsSystemProxyBackend();

        Assert.Equal(OperatingSystem.IsWindows(), backend.IsSupported);
        Assert.Equal("windows-registry", backend.Name);
    }

    [Fact]
    public void WithoutRegistry_OnNonWindows_ReportsUnsupportedCleanly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var backend = new WindowsSystemProxyBackend();

        Assert.False(backend.IsSupported);
        var capture = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());
        var apply = Assert.Throws<SystemProxyException>(() => backend.Apply(SystemProxyEndpoint.Loopback(7890)));
        Assert.Equal(SystemProxyErrorCode.Unsupported, capture.Code);
        Assert.Equal(SystemProxyErrorCode.Unsupported, apply.Code);
    }

    [Fact]
    public void ProxyServer_UsesPerProtocolHttpAndHttpsEntries_WithoutSocks()
    {
        var formatted = WindowsSystemProxyBackend.FormatProxyServer(SystemProxyEndpoint.Loopback(7890));

        Assert.Equal("http=127.0.0.1:7890;https=127.0.0.1:7890", formatted);
        var entries = formatted.Split(';');
        Assert.Equal(["http=127.0.0.1:7890", "https=127.0.0.1:7890"], entries);
        Assert.False(formatted.Contains("socks=", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            "http=[::1]:8080;https=[::1]:8080",
            WindowsSystemProxyBackend.FormatProxyServer(new SystemProxyEndpoint("::1", 8080)));
    }

    [Fact]
    public void WinInetNotifier_UsesDocumentedInternetOptionValues()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(39, WinInetNotifier.InternetOptionSettingsChanged);
        Assert.Equal(37, WinInetNotifier.InternetOptionRefresh);
    }
}

using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.SystemProxy.Tests;

public sealed class SystemProxyManagerTests
{
    private static readonly SystemProxyEndpoint Endpoint = SystemProxyEndpoint.Loopback(7890);
    private static readonly SystemProxyEndpoint OtherEndpoint = SystemProxyEndpoint.Loopback(7891);

    private sealed record Harness(
        InMemoryWindowsRegistry Registry,
        RecordingWinInetNotifier Notifier,
        DelegatingBackend Backend,
        SystemProxyLedgerStore Store,
        SystemProxyManager Manager) : IDisposable
    {
        public void Dispose() => Manager.Dispose();
    }

    /// <summary>
    /// Builds a manager over the real Windows backend with an in-memory registry and recording notifier.
    /// The registry is seeded with <see cref="ProxyTestData.WindowsOriginal"/> unless another original is given.
    /// </summary>
    private static Harness CreateHarness(TempDirectory temp, WindowsProxySettings? original = null)
    {
        var registry = new InMemoryWindowsRegistry();
        registry.Seed(original ?? ProxyTestData.WindowsOriginal());
        var notifier = new RecordingWinInetNotifier();
        var backend = new DelegatingBackend(new WindowsSystemProxyBackend(registry, notifier));
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var manager = new SystemProxyManager(backend, store);
        return new Harness(registry, notifier, backend, store, manager);
    }

    [Fact]
    public void Constructor_SupportedBackend_StartsDisabled_WithoutTouchingBackendOrLedger()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);

        Assert.True(h.Manager.IsSupported);
        Assert.Equal(WindowsSystemProxyBackend.BackendName, h.Manager.BackendName);
        Assert.Same(h.Store, h.Manager.LedgerStore);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.True(h.Manager.Current.Supported);
        Assert.False(h.Manager.Current.Enabled);
        Assert.Null(h.Manager.Current.Endpoint);
        Assert.Null(h.Manager.Current.Host);
        Assert.Null(h.Manager.Current.Port);
        Assert.Null(h.Manager.Current.LastError);
        Assert.Empty(h.Backend.Calls);
        Assert.False(h.Store.Exists);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task EnableAsync_AppliesEndpoint_WritesLedgerAndNotifiesWinInet()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);

        var snapshot = await h.Manager.EnableAsync(Endpoint);

        Assert.Equal(SystemProxyState.Enabled, snapshot.State);
        Assert.True(snapshot.Enabled);
        Assert.True(snapshot.Supported);
        Assert.Equal(h.Manager.BackendName, snapshot.BackendName);
        Assert.Equal(Endpoint, snapshot.Endpoint);
        Assert.Equal("127.0.0.1", snapshot.Host);
        Assert.Equal(7890, snapshot.Port);
        Assert.Null(snapshot.LastError);
        Assert.Equal(snapshot, h.Manager.Current);
        Assert.Equal(WindowsRegistryValue.FromDWord(1), h.Registry[WindowsSystemProxyBackend.ProxyEnableValueName]);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
        Assert.Equal(WindowsRegistryValue.FromString(WindowsSystemProxyBackend.DefaultBypassList), h.Registry[WindowsSystemProxyBackend.ProxyOverrideValueName]);
        Assert.Null(h.Registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]);
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
        Assert.Equal(["capture", "apply"], h.Backend.Calls);
        Assert.True(h.Store.Exists);
        var ledger = h.Store.Read();
        Assert.NotNull(ledger);
        Assert.Equal(Endpoint, ledger.Endpoint);
        Assert.Equal(h.Manager.BackendName, ledger.BackendName);
        Assert.Equal(ProxyTestData.WindowsOriginal(), ledger.Original.Windows);
        Assert.True(ledger.AppliedAtUtc > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task EnableAsync_WritesLedgerBeforeApplyingSettings()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        SystemProxyLedger? ledgerAtApply = null;
        WindowsProxySettings? registryAtApply = null;
        h.Backend.BeforeCall = call =>
        {
            if (call == "apply")
            {
                ledgerAtApply = h.Store.Read();
                registryAtApply = h.Registry.Snapshot();
            }
        };

        await h.Manager.EnableAsync(Endpoint);

        Assert.NotNull(ledgerAtApply);
        Assert.Equal(Endpoint, ledgerAtApply.Endpoint);
        Assert.Equal(h.Manager.BackendName, ledgerAtApply.BackendName);
        Assert.Equal(ProxyTestData.WindowsOriginal(), ledgerAtApply.Original.Windows);
        Assert.Equal(ProxyTestData.WindowsOriginal(), registryAtApply);
    }

    [Fact]
    public async Task EnableAsync_SameEndpointTwice_IsNoOp_WithoutRecapturingOriginal()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        var firstLedger = h.Store.Read();
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var snapshot = await h.Manager.EnableAsync(Endpoint);

        Assert.True(snapshot.Enabled);
        Assert.Equal(Endpoint, snapshot.Endpoint);
        Assert.Null(snapshot.LastError);
        Assert.Equal(["compare"], h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.Equal(firstLedger, h.Store.Read());
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
    }

    [Fact]
    public async Task EnableAsync_DifferentEndpoint_RestoresOriginalFirst_AndKeepsOriginalInLedger()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var snapshot = await h.Manager.EnableAsync(OtherEndpoint);

        Assert.True(snapshot.Enabled);
        Assert.Equal(OtherEndpoint, snapshot.Endpoint);
        Assert.Equal(7891, snapshot.Port);
        Assert.Equal(["compare", "restore", "capture", "apply"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh", "settings-changed", "refresh"], h.Notifier.Calls);
        var ledger = h.Store.Read();
        Assert.NotNull(ledger);
        Assert.Equal(OtherEndpoint, ledger.Endpoint);
        Assert.Equal(ProxyTestData.WindowsOriginal(), ledger.Original.Windows);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7891;https=127.0.0.1:7891"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
        Assert.Equal(WindowsRegistryValue.FromDWord(1), h.Registry[WindowsSystemProxyBackend.ProxyEnableValueName]);
        Assert.Null(h.Registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]);
        Assert.Equal(OtherEndpoint, h.Manager.Current.Endpoint);
    }

    [Fact]
    public async Task EnableAsync_WithStaleAppliedLedgerAndDifferentEndpoint_RestoresOriginalBeforeApplying()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var snapshot = await next.EnableAsync(OtherEndpoint);

        Assert.True(snapshot.Enabled);
        Assert.Equal(OtherEndpoint, snapshot.Endpoint);
        Assert.Equal(["compare", "restore", "capture", "apply"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh", "settings-changed", "refresh"], h.Notifier.Calls);
        var ledger = h.Store.Read();
        Assert.NotNull(ledger);
        Assert.Equal(OtherEndpoint, ledger.Endpoint);
        Assert.Equal(ProxyTestData.WindowsOriginal(), ledger.Original.Windows);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7891;https=127.0.0.1:7891"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
        Assert.Equal(WindowsRegistryValue.FromDWord(1), h.Registry[WindowsSystemProxyBackend.ProxyEnableValueName]);
        Assert.Null(h.Registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]);
        Assert.True(h.Store.Exists);
    }

    [Fact]
    public async Task EnableAsync_WithStaleLedger_PreservesUserModifiedSettingsAsNewOriginal()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        h.Registry.Seed(WindowsSystemProxyBackend.ProxyServerValueName, WindowsRegistryValue.FromString("custom.proxy.example.test:9999"));
        var modified = new WindowsProxySettings
        {
            ProxyEnable = WindowsRegistryValue.FromDWord(1),
            ProxyServer = WindowsRegistryValue.FromString("custom.proxy.example.test:9999"),
            ProxyOverride = WindowsRegistryValue.FromString(WindowsSystemProxyBackend.DefaultBypassList),
        };
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var snapshot = await next.EnableAsync(OtherEndpoint);

        Assert.True(snapshot.Enabled);
        Assert.Equal(OtherEndpoint, snapshot.Endpoint);
        Assert.Equal(["compare", "capture", "apply"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
        var ledger = h.Store.Read();
        Assert.NotNull(ledger);
        Assert.Equal(OtherEndpoint, ledger.Endpoint);
        Assert.Equal(modified, ledger.Original.Windows);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7891;https=127.0.0.1:7891"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
    }

    [Fact]
    public async Task EnableAsync_WithStaleLedgerAlreadyOriginal_DeletesLedgerWithoutRestoring()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        h.Registry.Seed(ProxyTestData.WindowsOriginal());
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var snapshot = await next.EnableAsync(OtherEndpoint);

        Assert.True(snapshot.Enabled);
        Assert.Equal(OtherEndpoint, snapshot.Endpoint);
        Assert.Equal(["compare", "capture", "apply"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
        var ledger = h.Store.Read();
        Assert.NotNull(ledger);
        Assert.Equal(OtherEndpoint, ledger.Endpoint);
        Assert.Equal(ProxyTestData.WindowsOriginal(), ledger.Original.Windows);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7891;https=127.0.0.1:7891"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
        Assert.Null(h.Registry[WindowsSystemProxyBackend.AutoConfigUrlValueName]);
    }

    [Fact]
    public async Task EnableAsync_WhenApplyFailsAfterPartialWrite_RollsBackAndCleansLedger()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        var failOnce = true;
        h.Registry.FailOnSet = (name, _) =>
        {
            if (failOnce && name == WindowsSystemProxyBackend.ProxyEnableValueName)
            {
                failOnce = false;
                return new IOException("registry write failed");
            }

            return null;
        };

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.EnableAsync(Endpoint));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, ex.Code);
        Assert.Contains("registry write failed", ex.Message);
        Assert.Equal(SystemProxyErrorCode.ApplyFailed, h.Manager.Current.LastError!.Code);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.Null(h.Manager.Current.Endpoint);
        Assert.False(h.Store.Exists);
        Assert.Equal(["capture", "apply", "restore"], h.Backend.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
    }

    [Fact]
    public async Task EnableAsync_WhenApplyFailsAndRollbackFails_KeepsLedgerForRecovery()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        h.Registry.FailOnSet = (name, _) =>
            name == WindowsSystemProxyBackend.ProxyEnableValueName ? new IOException("registry locked") : null;

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.EnableAsync(Endpoint));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, ex.Code);
        Assert.Contains("registry locked", ex.Message);
        Assert.Contains("Automatic rollback to the original settings also failed", ex.Message);
        Assert.Contains("The restore ledger was kept for recovery.", ex.Message);
        var aggregate = Assert.IsType<AggregateException>(ex.InnerException);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.Equal(SystemProxyErrorCode.ApplyFailed, h.Manager.Current.LastError!.Code);
        Assert.False(h.Manager.Current.Enabled);
        Assert.True(h.Store.Exists);
        Assert.Equal(["capture", "apply", "restore"], h.Backend.Calls);
        var ledger = h.Store.Read();
        Assert.NotNull(ledger);
        Assert.Equal(Endpoint, ledger.Endpoint);
        Assert.Equal(ProxyTestData.WindowsOriginal(), ledger.Original.Windows);

        h.Registry.FailOnSet = null;
        var restored = await h.Manager.DisableAsync();

        Assert.False(restored.Enabled);
        Assert.Null(restored.LastError);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public async Task EnableAsync_WhenCaptureFails_IsSettingsUnavailable_AndNothingIsWritten()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        h.Registry.FailOnGet = name =>
            name == WindowsSystemProxyBackend.ProxyEnableValueName ? new IOException("cannot read registry") : null;

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.EnableAsync(Endpoint));

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, ex.Code);
        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, h.Manager.Current.LastError!.Code);
        Assert.False(h.Manager.Current.Enabled);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.False(h.Store.Exists);
        Assert.Equal(["capture"], h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task EnableAsync_WhenLedgerCannotBeWritten_DoesNotChangeSettings()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        // Capture runs after the initial ledger read and before the atomic write. Turning the ledger path
        // into a directory at that point makes the write fail without also making the initial read fail.
        h.Backend.BeforeCall = call =>
        {
            if (call == "capture")
            {
                Directory.CreateDirectory(h.Store.LedgerPath);
            }
        };

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.EnableAsync(Endpoint));

        Assert.Equal(SystemProxyErrorCode.LedgerUnavailable, ex.Code);
        Assert.True(Directory.Exists(h.Store.LedgerPath));
        Assert.Equal(SystemProxyErrorCode.LedgerUnavailable, h.Manager.Current.LastError!.Code);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.Equal(["capture"], h.Backend.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.Empty(h.Notifier.Calls);
        Assert.Empty(Directory.GetFiles(temp.DirectoryPath));
    }

    [Fact]
    public async Task DisableAsync_RestoresOriginalExactly_AndDeletesLedger()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var snapshot = await h.Manager.DisableAsync();

        Assert.Equal(SystemProxyState.Disabled, snapshot.State);
        Assert.False(snapshot.Enabled);
        Assert.True(snapshot.Supported);
        Assert.Null(snapshot.Endpoint);
        Assert.Null(snapshot.LastError);
        Assert.Equal(snapshot, h.Manager.Current);
        Assert.Equal(["restore"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public async Task DisableAsync_UserModifiedSettings_RestoresCapturedOriginalAnyway()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        h.Registry.Seed(WindowsSystemProxyBackend.ProxyServerValueName, WindowsRegistryValue.FromString("custom.proxy.example.test:9999"));
        h.Backend.Calls.Clear();

        var snapshot = await h.Manager.DisableAsync();

        Assert.False(snapshot.Enabled);
        Assert.Null(snapshot.LastError);
        Assert.Equal(["restore"], h.Backend.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public async Task DisableAsync_WithoutLedger_ThrowsNotApplied_AndLeavesSettingsAlone()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.DisableAsync());

        Assert.Equal(SystemProxyErrorCode.NotApplied, ex.Code);
        Assert.Equal(ex.Code, h.Manager.Current.LastError!.Code);
        Assert.Equal(ex.Message, h.Manager.Current.LastError.Message);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.Empty(h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.False(h.Store.Exists);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task DisableAsync_WhenRestoreFails_SetsLastError_KeepsLedger_ThenRetrySucceeds()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        h.Backend.BeforeCall = call =>
        {
            if (call == "restore")
            {
                throw new IOException("restore io failure");
            }
        };

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.DisableAsync());

        Assert.Equal(SystemProxyErrorCode.RestoreFailed, ex.Code);
        Assert.Equal(ex.Code, h.Manager.Current.LastError!.Code);
        Assert.True(h.Manager.Current.Enabled);
        Assert.Equal(Endpoint, h.Manager.Current.Endpoint);
        Assert.True(h.Store.Exists);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
        Assert.IsType<IOException>(ex.InnerException);

        h.Backend.BeforeCall = null;
        var snapshot = await h.Manager.DisableAsync();

        Assert.False(snapshot.Enabled);
        Assert.Null(snapshot.LastError);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public async Task RecoverIfNeededAsync_WithoutLedger_ReturnsNothingToRecover()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);

        var result = await h.Manager.RecoverIfNeededAsync();

        Assert.Equal(SystemProxyRecoveryOutcome.NothingToRecover, result.Outcome);
        Assert.Equal(SystemProxyState.Disabled, result.Snapshot.State);
        Assert.Null(result.Snapshot.LastError);
        Assert.Equal(result.Snapshot, h.Manager.Current);
        Assert.Empty(h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.False(h.Store.Exists);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task RecoverIfNeededAsync_WithAppliedLedger_RestoresOriginalAndDeletesLedger()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var result = await next.RecoverIfNeededAsync();

        Assert.Equal(SystemProxyRecoveryOutcome.Restored, result.Outcome);
        Assert.Equal(SystemProxyState.Disabled, result.Snapshot.State);
        Assert.False(result.Snapshot.Enabled);
        Assert.Null(result.Snapshot.Endpoint);
        Assert.Null(result.Snapshot.LastError);
        Assert.Equal(result.Snapshot, next.Current);
        Assert.Equal(["compare", "restore"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public async Task RecoverIfNeededAsync_WhenAlreadyOriginal_DeletesLedgerWithoutRestoring()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        h.Registry.Seed(ProxyTestData.WindowsOriginal());
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var result = await next.RecoverIfNeededAsync();

        Assert.Equal(SystemProxyRecoveryOutcome.AlreadyRestored, result.Outcome);
        Assert.Equal(SystemProxyState.Disabled, result.Snapshot.State);
        Assert.Null(result.Snapshot.LastError);
        Assert.Equal(["compare"], h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.False(h.Store.Exists);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task RecoverIfNeededAsync_WhenUserModified_DoesNotClobber_AndClearsLedger()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        var modified = new WindowsProxySettings
        {
            ProxyEnable = WindowsRegistryValue.FromDWord(1),
            ProxyServer = WindowsRegistryValue.FromString("other.proxy.example.test:8080"),
            ProxyOverride = WindowsRegistryValue.FromString(WindowsSystemProxyBackend.DefaultBypassList),
        };
        h.Registry.Seed(WindowsSystemProxyBackend.ProxyServerValueName, modified.ProxyServer);
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        var result = await next.RecoverIfNeededAsync();

        Assert.Equal(SystemProxyRecoveryOutcome.SkippedUserModified, result.Outcome);
        Assert.Equal(SystemProxyState.Disabled, result.Snapshot.State);
        Assert.False(result.Snapshot.Enabled);
        Assert.Null(result.Snapshot.LastError);
        Assert.Equal(["compare"], h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.False(h.Store.Exists);
        Assert.Equal(modified, h.Registry.Snapshot());
    }

    [Fact]
    public async Task RecoverIfNeededAsync_WhenRestoreFails_KeepsLedger_ThenRetryRestores()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        h.Backend.BeforeCall = call =>
        {
            if (call == "restore")
            {
                throw new IOException("restore io failure");
            }
        };

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => next.RecoverIfNeededAsync());

        Assert.Equal(SystemProxyErrorCode.RestoreFailed, ex.Code);
        Assert.Equal(ex.Code, next.Current.LastError!.Code);
        Assert.Equal(SystemProxyState.Disabled, next.Current.State);
        Assert.True(h.Store.Exists);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);

        h.Backend.BeforeCall = null;
        var result = await next.RecoverIfNeededAsync();

        Assert.Equal(SystemProxyRecoveryOutcome.Restored, result.Outcome);
        Assert.Null(result.Snapshot.LastError);
        Assert.Equal(SystemProxyState.Disabled, result.Snapshot.State);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public async Task RecoverIfNeededAsync_WhenCompareThrowsUnexpectedException_IsSettingsUnavailable_AndKeepsLedger()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        using var next = new SystemProxyManager(h.Backend, h.Store);
        h.Backend.BeforeCall = call =>
        {
            if (call == "compare")
            {
                throw new InvalidOperationException("compare exploded");
            }
        };

        var ex = await Assert.ThrowsAsync<SystemProxyException>(() => next.RecoverIfNeededAsync());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, ex.Code);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Contains("compare exploded", ex.Message);
        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, next.Current.LastError!.Code);
        Assert.True(h.Store.Exists);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);

        h.Backend.BeforeCall = null;
        var result = await next.RecoverIfNeededAsync();

        Assert.Equal(SystemProxyRecoveryOutcome.Restored, result.Outcome);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public async Task CorruptLedger_IsReportedExplicitly_AndPreserved_ForAllOperations()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        File.WriteAllText(h.Store.LedgerPath, "{not valid json");
        var originalBytes = File.ReadAllBytes(h.Store.LedgerPath);

        var enableEx = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.EnableAsync(Endpoint));
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, enableEx.Code);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, h.Manager.Current.LastError!.Code);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.Empty(h.Backend.Calls);
        Assert.Equal(originalBytes, File.ReadAllBytes(h.Store.LedgerPath));
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());

        var disableEx = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.DisableAsync());
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, disableEx.Code);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, h.Manager.Current.LastError!.Code);
        var recoverEx = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.RecoverIfNeededAsync());
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, recoverEx.Code);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, h.Manager.Current.LastError!.Code);
        Assert.Empty(h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.Equal(originalBytes, File.ReadAllBytes(h.Store.LedgerPath));
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task LedgerFromAnotherBackend_IsLedgerCorrupt_AndPreserved()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        var foreign = ProxyTestData.WindowsLedger() with { BackendName = "foreign-backend" };
        h.Store.Write(foreign);

        var enableEx = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.EnableAsync(Endpoint));
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, enableEx.Code);
        var disableEx = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.DisableAsync());
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, disableEx.Code);
        var recoverEx = await Assert.ThrowsAsync<SystemProxyException>(() => h.Manager.RecoverIfNeededAsync());
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, recoverEx.Code);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, h.Manager.Current.LastError!.Code);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.Empty(h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.Equal(foreign, h.Store.Read());
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());

        h.Manager.Dispose();
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, h.Manager.Current.LastError!.Code);
        Assert.Equal(foreign, h.Store.Read());
        Assert.Empty(h.Backend.Calls);
    }

    [Fact]
    public async Task UnsupportedBackend_ReportsUnsupported_AndPreservesExistingLedger()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var ledger = ProxyTestData.WindowsLedger();
        store.Write(ledger);
        var backend = new UnsupportedSystemProxyBackend("no supported proxy host");
        using var manager = new SystemProxyManager(backend, store);

        Assert.False(manager.IsSupported);
        Assert.Equal(SystemProxyState.Unsupported, manager.Current.State);
        Assert.False(manager.Current.Supported);
        Assert.False(manager.Current.Enabled);
        Assert.Equal("unsupported", manager.BackendName);
        Assert.Equal(SystemProxyErrorCode.Unsupported, manager.Current.LastError!.Code);
        Assert.Equal("no supported proxy host", manager.Current.LastError.Message);

        var enableEx = await Assert.ThrowsAsync<SystemProxyException>(() => manager.EnableAsync(Endpoint));
        var disableEx = await Assert.ThrowsAsync<SystemProxyException>(() => manager.DisableAsync());
        var recoverEx = await Assert.ThrowsAsync<SystemProxyException>(() => manager.RecoverIfNeededAsync());
        Assert.Equal(SystemProxyErrorCode.Unsupported, enableEx.Code);
        Assert.Equal(SystemProxyErrorCode.Unsupported, disableEx.Code);
        Assert.Equal(SystemProxyErrorCode.Unsupported, recoverEx.Code);
        Assert.Contains("restore ledger exists", recoverEx.Message);
        Assert.Equal(SystemProxyErrorCode.Unsupported, manager.Current.LastError!.Code);
        Assert.Equal(SystemProxyState.Unsupported, manager.Current.State);
        Assert.True(store.Exists);
        Assert.Equal(ledger, store.Read());

        manager.Dispose();
        Assert.True(store.Exists);
        Assert.Equal(ledger, store.Read());
        Assert.Equal(SystemProxyErrorCode.Unsupported, manager.Current.LastError!.Code);
        manager.Dispose();
        Assert.True(store.Exists);
    }

    [Fact]
    public async Task UnsupportedBackend_WithoutLedger_RecoversNothing_AndDisposeIsNoOp()
    {
        using var temp = new TempDirectory();
        var store = new SystemProxyLedgerStore(temp.DirectoryPath);
        var manager = new SystemProxyManager(new UnsupportedSystemProxyBackend("no supported proxy host"), store);
        try
        {
            var result = await manager.RecoverIfNeededAsync();
            Assert.Equal(SystemProxyRecoveryOutcome.NothingToRecover, result.Outcome);
            Assert.Equal(SystemProxyState.Unsupported, result.Snapshot.State);
            Assert.Equal(SystemProxyErrorCode.Unsupported, result.Snapshot.LastError!.Code);
            Assert.Equal(result.Snapshot, manager.Current);
            Assert.False(store.Exists);
        }
        finally
        {
            manager.Dispose();
        }

        Assert.Equal(SystemProxyState.Unsupported, manager.Current.State);
        Assert.Equal(SystemProxyErrorCode.Unsupported, manager.Current.LastError!.Code);
        Assert.False(store.Exists);
    }

    [Fact]
    public async Task Dispose_RestoresOriginalDeletesLedger_AndFurtherOperationsThrowObjectDisposed()
    {
        using var temp = new TempDirectory();
        var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        h.Backend.Calls.Clear();
        h.Notifier.Calls.Clear();

        h.Manager.Dispose();

        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
        Assert.Equal(["restore"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.Null(h.Manager.Current.LastError);
        Assert.Null(h.Manager.Current.Endpoint);

        h.Manager.Dispose();
        Assert.Equal(["restore"], h.Backend.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());

        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Manager.EnableAsync(Endpoint));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Manager.DisableAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Manager.RecoverIfNeededAsync());
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.Equal(["restore"], h.Backend.Calls);
    }

    [Fact]
    public void Dispose_WithoutLedger_IsNoOp()
    {
        using var temp = new TempDirectory();
        var h = CreateHarness(temp);

        var exception = Record.Exception(() => h.Manager.Dispose());

        Assert.Null(exception);
        Assert.Empty(h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.Null(h.Manager.Current.LastError);
    }

    [Fact]
    public async Task Dispose_WhenRestoreFails_DoesNotThrow_RecordsError_AndKeepsLedger()
    {
        using var temp = new TempDirectory();
        var h = CreateHarness(temp);
        await h.Manager.EnableAsync(Endpoint);
        h.Backend.BeforeCall = call =>
        {
            if (call == "restore")
            {
                throw new IOException("dispose restore failure");
            }
        };

        var exception = Record.Exception(() => h.Manager.Dispose());

        Assert.Null(exception);
        Assert.Equal(SystemProxyErrorCode.RestoreFailed, h.Manager.Current.LastError!.Code);
        Assert.Equal(SystemProxyState.Enabled, h.Manager.Current.State);
        Assert.Equal(Endpoint, h.Manager.Current.Endpoint);
        Assert.True(h.Store.Exists);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);

        h.Backend.BeforeCall = null;
        using var next = new SystemProxyManager(h.Backend, h.Store);
        var result = await next.RecoverIfNeededAsync();

        Assert.Equal(SystemProxyRecoveryOutcome.Restored, result.Outcome);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
        Assert.False(h.Store.Exists);
    }

    [Fact]
    public void Dispose_WithCorruptLedger_RecordsLedgerCorrupt_AndPreservesFile()
    {
        using var temp = new TempDirectory();
        var h = CreateHarness(temp);
        File.WriteAllText(h.Store.LedgerPath, "not a ledger");

        var exception = Record.Exception(() => h.Manager.Dispose());

        Assert.Null(exception);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, h.Manager.Current.LastError!.Code);
        Assert.Equal("not a ledger", File.ReadAllText(h.Store.LedgerPath));
        Assert.Empty(h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task PreCancelledToken_DoesNothing_ForEveryOperation()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Manager.EnableAsync(Endpoint, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Manager.DisableAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Manager.RecoverIfNeededAsync(cts.Token));

        Assert.Null(h.Manager.Current.LastError);
        Assert.Equal(SystemProxyState.Disabled, h.Manager.Current.State);
        Assert.Empty(h.Backend.Calls);
        Assert.Empty(h.Notifier.Calls);
        Assert.False(h.Store.Exists);
        Assert.Equal(ProxyTestData.WindowsOriginal(), h.Registry.Snapshot());
    }

    [Fact]
    public async Task Operations_AreSerialized_AndWaitingCallCanCancel_WithoutSettingLastError()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Backend.BeforeCall = call =>
        {
            if (call == "apply")
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
        };

        var enabling = Task.Run(() => h.Manager.EnableAsync(Endpoint));
        await entered.Task;
        using var cts = new CancellationTokenSource();
        var queuedDisable = h.Manager.DisableAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedDisable);

        Assert.Null(h.Manager.Current.LastError);
        Assert.False(h.Manager.Current.Enabled);
        Assert.Equal(["capture", "apply"], h.Backend.Calls);

        release.SetResult();
        var snapshot = await enabling;

        Assert.True(snapshot.Enabled);
        Assert.Equal(Endpoint, snapshot.Endpoint);
        Assert.Null(snapshot.LastError);
        Assert.True(h.Manager.Current.Enabled);
        Assert.Equal(["capture", "apply"], h.Backend.Calls);
        Assert.Equal(["settings-changed", "refresh"], h.Notifier.Calls);
        Assert.True(h.Store.Exists);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
    }

    [Fact]
    public async Task EnableAsync_CancelledDuringInFlightApply_CompletesAndReportsEnabled()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Backend.BeforeCall = call =>
        {
            if (call == "apply")
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
        };
        using var cts = new CancellationTokenSource();

        var enabling = Task.Run(() => h.Manager.EnableAsync(Endpoint, cts.Token));
        await entered.Task;
        cts.Cancel();
        release.SetResult();
        var snapshot = await enabling;

        Assert.True(snapshot.Enabled);
        Assert.Equal(Endpoint, snapshot.Endpoint);
        Assert.Null(snapshot.LastError);
        Assert.True(h.Manager.Current.Enabled);
        Assert.True(h.Store.Exists);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7890;https=127.0.0.1:7890"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
    }

    [Fact]
    public async Task ConcurrentEnableCalls_AreSerialized_AndKeepFirstSavedOriginal()
    {
        using var temp = new TempDirectory();
        using var h = CreateHarness(temp);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyCount = 0;
        h.Backend.BeforeCall = call =>
        {
            if (call == "apply" && Interlocked.Increment(ref applyCount) == 1)
            {
                entered.SetResult();
                release.Task.GetAwaiter().GetResult();
            }
        };

        var first = Task.Run(() => h.Manager.EnableAsync(Endpoint));
        await entered.Task;
        var second = Task.Run(() => h.Manager.EnableAsync(OtherEndpoint));
        release.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.True(results[0].Enabled);
        Assert.Equal(Endpoint, results[0].Endpoint);
        Assert.True(results[1].Enabled);
        Assert.Equal(OtherEndpoint, results[1].Endpoint);
        Assert.Equal(OtherEndpoint, h.Manager.Current.Endpoint);
        Assert.Null(h.Manager.Current.LastError);
        Assert.Equal(["capture", "apply", "compare", "restore", "capture", "apply"], h.Backend.Calls);
        var ledger = h.Store.Read();
        Assert.NotNull(ledger);
        Assert.Equal(OtherEndpoint, ledger.Endpoint);
        Assert.Equal(ProxyTestData.WindowsOriginal(), ledger.Original.Windows);
        Assert.Equal(WindowsRegistryValue.FromString("http=127.0.0.1:7891;https=127.0.0.1:7891"), h.Registry[WindowsSystemProxyBackend.ProxyServerValueName]);
        Assert.Equal(WindowsRegistryValue.FromDWord(1), h.Registry[WindowsSystemProxyBackend.ProxyEnableValueName]);
    }
}

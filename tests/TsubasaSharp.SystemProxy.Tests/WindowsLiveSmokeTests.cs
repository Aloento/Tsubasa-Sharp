using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.SystemProxy.Tests;

/// <summary>
/// Opt-in gate for the Windows live smoke test. The test changes the current user's real Internet
/// Settings and notifies WinINet, so it is skipped unless TSUBASA_SYSTEM_PROXY_LIVE=1 is set explicitly.
/// </summary>
public sealed class WindowsLiveFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "TSUBASA_SYSTEM_PROXY_LIVE";

    public WindowsLiveFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The live system proxy smoke test only runs on Windows.";
        }
        else if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1")
        {
            Skip = "Opt in with TSUBASA_SYSTEM_PROXY_LIVE=1; this test writes to the current user's Internet Settings and notifies WinINet.";
        }
    }
}

public sealed class WindowsLiveSmokeTests
{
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
            Assert.Equal(WindowsRegistryValue.FromString(endpoint.ToString()), live.ProxyServer);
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
}

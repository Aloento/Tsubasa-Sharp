using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class TunnelHostRecoveryTests
{
    [Fact]
    public async Task Static_recovery_restores_stale_journal_checks_platform_and_lock_and_deletes_only_after_success()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        var platform = new FakeTunnelPlatform(folder.JournalPath, id: "fake-platform");
        var options = TestOptions.Create(platform, folder.JournalPath, _ => throw new InvalidOperationException("device must not open"));

        Assert.False(await TunnelHost.RecoverAsync(options));
        store.Write(TestOptions.CreateStaleJournal(options, "other-platform"));
        TunnelHostException mismatch = await Assert.ThrowsAsync<TunnelHostException>(() => TunnelHost.RecoverAsync(options));
        Assert.Equal(TunnelHostErrorCode.RecoveryFailed, mismatch.Code);
        Assert.Equal(0, platform.RestoreCalls);
        Assert.True(File.Exists(folder.JournalPath));

        store.Write(TestOptions.CreateStaleJournal(options, platform.Id));
        using (TunnelJournalLock held = store.AcquireLock())
        {
            TunnelHostException locked = await Assert.ThrowsAsync<TunnelHostException>(() => TunnelHost.RecoverAsync(options));
            Assert.Equal(TunnelHostErrorCode.JournalLocked, locked.Code);
            Assert.Equal(0, platform.RestoreCalls);
            Assert.True(File.Exists(folder.JournalPath));
        }

        Assert.True(await TunnelHost.RecoverAsync(options));
        Assert.Equal(1, platform.RestoreCalls);
        Assert.False(File.Exists(folder.JournalPath));
        TunnelPlatformRequest restoredRequest = Assert.Single(platform.RestoreRequests);
        Assert.Equal("10.111.222.1", restoredRequest.TunnelAddress.ToString());
        Assert.Equal(30, restoredRequest.PrefixLength);
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10" }, restoredRequest.BypassAddresses.Select(address => address.ToString()).ToArray());
        Assert.False(await TunnelHost.RecoverAsync(options));
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Null(store.Read());
    }

    [Fact]
    public async Task Start_recovers_stale_journal_before_device_capture_apply_and_counts_recovery()
    {
        using var folder = new TempFolder();
        var trace = new TestTrace();
        var device = new FakeTunDevice(trace, "device");
        var platform = new FakeTunnelPlatform(folder.JournalPath, trace);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        var store = new TunnelJournalStore(folder.JournalPath);
        store.Write(TestOptions.CreateStaleJournal(options, platform.Id));
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        TunnelHostSnapshot running = host.GetSnapshot();

        Assert.Equal(TunnelHostState.Running, running.State);
        Assert.Equal(1, running.RecoveryCount);
        Assert.Equal(1, running.Generation);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.True(platform.JournalExistedAtApply);
        string[] traceOrder = trace.ToArray();
        int staleRestore = Array.IndexOf(traceOrder, "platform.restore");
        int capture = Array.IndexOf(traceOrder, "platform.capture");
        int apply = Array.IndexOf(traceOrder, "platform.apply");
        Assert.True(staleRestore >= 0 && capture > staleRestore && apply > capture, string.Join(",", traceOrder));
        Assert.Contains(host.GetLogs(), entry => entry.Code == "Recovered");

        await host.StopAsync();
        Assert.Equal(2, platform.RestoreCalls);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.Equal(TunnelHostState.Stopped, host.State);
    }

    [Fact]
    public async Task Failed_startup_recovery_blocks_before_device_open_and_next_start_retries_successfully()
    {
        using var folder = new TempFolder();
        int deviceCreations = 0;
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { RestoreFailuresRemaining = 1 };
        var options = TestOptions.Create(platform, folder.JournalPath, _ =>
        {
            deviceCreations++;
            return device;
        });
        var store = new TunnelJournalStore(folder.JournalPath);
        store.Write(TestOptions.CreateStaleJournal(options, platform.Id));
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.RecoveryFailed, error.Code);
        TunnelHostSnapshot blocked = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Blocked, blocked.State);
        Assert.True(blocked.PendingRestore);
        Assert.True(blocked.JournalPresent);
        Assert.Equal(TunnelHostErrorCode.RecoveryFailed, blocked.LastErrorCode);
        Assert.Equal(0, blocked.RecoveryCount);
        Assert.Equal(0, deviceCreations);
        Assert.Equal(0, platform.CaptureCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.True(File.Exists(folder.JournalPath));

        await host.StartAsync();
        TunnelHostSnapshot running = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Running, running.State);
        Assert.Equal(1, running.RecoveryCount);
        Assert.Equal(1, running.Generation);
        Assert.Equal(1, deviceCreations);
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.Equal(2, platform.RestoreCalls);
        Assert.Equal(0, device.DisposeCount);

        await host.StopAsync();
        Assert.Equal(3, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.Equal(TunnelHostState.Stopped, host.State);
    }

    [Fact]
    public async Task Corrupt_journal_fails_closed_blocks_startup_and_is_retained_after_dispose()
    {
        using var folder = new TempFolder();
        await File.WriteAllTextAsync(folder.JournalPath, "{\"schema\":");
        int deviceCreations = 0;
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ =>
        {
            deviceCreations++;
            return new FakeTunDevice();
        });
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, error.Code);
        TunnelHostSnapshot blocked = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Blocked, blocked.State);
        Assert.True(blocked.PendingRestore);
        Assert.True(blocked.JournalPresent);
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, blocked.LastErrorCode);
        Assert.Equal(0, deviceCreations);
        Assert.Empty(platform.Calls);
        Assert.True(File.Exists(folder.JournalPath));

        await host.DisposeAsync();
        TunnelHostSnapshot disposed = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Blocked, disposed.State);
        Assert.True(disposed.PendingRestore);
        Assert.True(disposed.JournalPresent);
        Assert.True(File.Exists(folder.JournalPath));
    }

    [Fact]
    public async Task Journal_lock_held_by_a_live_owner_blocks_start_without_side_effects_then_retry_succeeds()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        int deviceCreations = 0;
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ =>
        {
            deviceCreations++;
            return new FakeTunDevice();
        });

        using (TunnelJournalLock held = store.AcquireLock())
        {
            await using var blockedHost = new TunnelHost(options);
            TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => blockedHost.StartAsync());
            Assert.Equal(TunnelHostErrorCode.JournalLocked, error.Code);
            TunnelHostSnapshot snapshot = blockedHost.GetSnapshot();
            Assert.Equal(TunnelHostState.Stopped, snapshot.State);
            Assert.Equal(TunnelHostErrorCode.JournalLocked, snapshot.LastErrorCode);
            Assert.False(snapshot.JournalPresent);
            Assert.Equal(0, deviceCreations);
            Assert.Empty(platform.Calls);
            Assert.False(File.Exists(folder.JournalPath));
        }

        await using var host = new TunnelHost(options);
        await host.StartAsync();
        Assert.Equal(TunnelHostState.Running, host.State);
        Assert.Equal(1, deviceCreations);
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.ApplyCalls);
        await host.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, host.State);
        Assert.Equal(1, platform.RestoreCalls);
    }
}

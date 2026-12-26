using TsubasaSharp.Tun.Runtime;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class TunnelHostLifecycleTests
{
    [Fact]
    public async Task Device_open_failure_touches_neither_os_state_nor_journal()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => throw new InvalidOperationException("raw-device-detail-7154"));
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.DeviceOpenFailed, error.Code);
        Assert.Empty(platform.Calls);
        Assert.False(File.Exists(folder.JournalPath));
        TunnelHostSnapshot snapshot = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, snapshot.State);
        Assert.False(snapshot.JournalPresent);
        Assert.False(snapshot.OsStateApplied);
        Assert.False(snapshot.DataPlaneStarted);
        Assert.False(snapshot.PendingRestore);
        Assert.Equal(TunnelHostErrorCode.DeviceOpenFailed, snapshot.LastErrorCode);
        Assert.DoesNotContain(host.GetLogs(), entry => entry.Message.Contains("raw-device-detail-7154", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Managed_netstack_starts_without_gvisor_helper_and_disposes_device_on_stop()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = new TunnelHostOptions
        {
            InterfaceName = "tsubasa0",
            TunnelAddress = System.Net.IPAddress.Parse("10.111.222.1"),
            PrefixLength = 30,
            Mtu = 1400,
            DnsServers = [TestOptions.DnsPrimary],
            RelayBypassAddresses = [TestOptions.RelayAddress],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            DeviceFactory = _ => device,
            JournalPath = folder.JournalPath,
            Netstack = TunNetstack.Managed,
            GvisorHelperPath = null,
        };
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        Assert.Equal(TunnelHostState.Running, host.State);
        Assert.True(host.GetSnapshot().DataPlaneStarted);
        Assert.NotEmpty(platform.Calls);
        Assert.Equal(0, device.DisposeCount);

        await host.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, host.State);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
    }

    [Fact]
    public async Task Capture_failure_disposes_device_without_applying_or_journaling()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(folder.JournalPath)
        {
            CaptureException = new InvalidOperationException("capture-raw-marker-8241"),
        };
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.PlatformCaptureFailed, error.Code);
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.Equal(0, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        TunnelHostSnapshot snapshot = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, snapshot.State);
        Assert.False(snapshot.OsStateApplied);
        Assert.False(snapshot.PendingRestore);
        Assert.Equal(TunnelHostErrorCode.PlatformCaptureFailed, snapshot.LastErrorCode);
        Assert.DoesNotContain(host.GetLogs(), entry => entry.Message.Contains("capture-raw-marker-8241", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Journal_write_failure_does_not_apply_os_state()
    {
        using var folder = new TempFolder();
        string journalAsDirectory = Path.Combine(folder.Root, "journal-as-directory");
        Directory.CreateDirectory(journalAsDirectory);
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(journalAsDirectory);
        var options = TestOptions.Create(platform, journalAsDirectory, _ => device);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.JournalWriteFailed, error.Code);
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.Equal(0, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.True(Directory.Exists(journalAsDirectory));
        TunnelHostSnapshot snapshot = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, snapshot.State);
        Assert.False(snapshot.JournalPresent);
        Assert.False(snapshot.PendingRestore);
        Assert.Equal(TunnelHostErrorCode.JournalWriteFailed, snapshot.LastErrorCode);
    }

    [Fact]
    public async Task Start_writes_journal_before_apply_exposes_running_snapshot_and_stop_restores_in_order()
    {
        using var folder = new TempFolder();
        var trace = new TestTrace();
        var device = new FakeTunDevice(trace, "device");
        var platform = new FakeTunnelPlatform(folder.JournalPath, trace);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        TunnelHostSnapshot running = host.GetSnapshot();

        Assert.Equal(TunnelHostState.Running, host.State);
        Assert.Equal("tsubasa0", running.InterfaceName);
        Assert.Equal("fake-platform", running.PlatformId);
        Assert.Equal(Path.GetFullPath(folder.JournalPath), running.JournalPath);
        Assert.True(running.JournalPresent);
        Assert.True(running.OsStateApplied);
        Assert.True(running.DataPlaneStarted);
        Assert.False(running.DataPlaneCompleted);
        Assert.False(running.PendingRestore);
        Assert.Null(running.LastErrorCode);
        Assert.Null(running.LastError);
        Assert.Equal(1, running.Generation);
        Assert.Equal(0, running.RecoveryCount);
        Assert.Equal(0, running.RollbackCount);
        Assert.Equal(TimeSpan.Zero, running.TransitionedAtUtc.Offset);
        Assert.True(running.DataPlane.Started);
        Assert.False(running.DataPlane.Completed);
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.True(platform.JournalExistedAtApply);
        Assert.Equal(0, device.DisposeCount);
        string journalText = await File.ReadAllTextAsync(folder.JournalPath);
        Assert.Contains("tsubasa.tunnel-host.journal", journalText);
        Assert.Contains("captured-original", journalText);

        await host.StartAsync();
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.Equal(1, host.GetSnapshot().Generation);
        Assert.Equal(TunnelHostState.Running, host.State);
        await device.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await host.StopAsync();
        TunnelHostSnapshot stopped = host.GetSnapshot();

        Assert.Equal(TunnelHostState.Stopped, stopped.State);
        Assert.False(stopped.JournalPresent);
        Assert.False(stopped.OsStateApplied);
        Assert.False(stopped.PendingRestore);
        Assert.True(stopped.DataPlaneStarted);
        Assert.True(stopped.DataPlaneCompleted);
        Assert.Null(stopped.LastErrorCode);
        Assert.Equal(1, stopped.RollbackCount);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        string[] traceOrder = trace.ToArray();
        int applyIndex = Array.IndexOf(traceOrder, "platform.apply");
        int readCancelledIndex = Array.IndexOf(traceOrder, "device.readCancelled");
        int restoreIndex = Array.IndexOf(traceOrder, "platform.restore");
        int disposeIndex = Array.IndexOf(traceOrder, "device.dispose");
        Assert.True(applyIndex >= 0, string.Join(",", traceOrder));
        Assert.True(readCancelledIndex > applyIndex, string.Join(",", traceOrder));
        Assert.True(restoreIndex > readCancelledIndex, string.Join(",", traceOrder));
        Assert.True(disposeIndex > restoreIndex, string.Join(",", traceOrder));

        await host.StopAsync();
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        IReadOnlyList<TunnelHostLogEntry> logs = host.GetLogs();
        Assert.Equal(logs.Select(entry => entry.Sequence).OrderBy(sequence => sequence), logs.Select(entry => entry.Sequence));
        Assert.Contains(logs, entry => entry.Code == "JournalWritten");
        Assert.Contains(logs, entry => entry.Code == "PlatformApplied");
        Assert.Contains(logs, entry => entry.Code == "Running");
        Assert.Contains(logs, entry => entry.Code == "OsRestored");
        Assert.Contains(logs, entry => entry.Code == "Stopped");
    }

    [Fact]
    public async Task Start_adopts_device_reported_interface_name_for_capture_journal_apply_and_restore()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice { InterfaceName = "utun7" };
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        await host.StartAsync();

        TunnelHostSnapshot running = host.GetSnapshot();
        Assert.Equal("utun7", running.InterfaceName);
        Assert.Equal("utun7", platform.LastCaptureRequest!.InterfaceName);
        TunnelJournal journal = new TunnelJournalStore(folder.JournalPath).Read()!;
        Assert.Equal("utun7", journal.Request.InterfaceName);
        Assert.Equal("utun7", journal.PlatformSnapshot.InterfaceName);

        await host.StopAsync();

        Assert.Equal("utun7", Assert.Single(platform.RestoreRequests).InterfaceName);
        Assert.Equal(1, device.DisposeCount);
    }

    [Fact]
    public async Task Apply_failure_rolls_back_before_throwing_and_host_can_start_again()
    {
        using var folder = new TempFolder();
        var firstDevice = new FakeTunDevice();
        var secondDevice = new FakeTunDevice();
        var queue = new Queue<FakeTunDevice>([firstDevice, secondDevice]);
        var platform = new FakeTunnelPlatform(folder.JournalPath)
        {
            ApplyException = new IOException("apply-raw-marker-5521"),
        };
        var options = TestOptions.Create(platform, folder.JournalPath, _ => queue.Dequeue());
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.PlatformApplyFailed, error.Code);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, firstDevice.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        TunnelHostSnapshot failed = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, failed.State);
        Assert.False(failed.JournalPresent);
        Assert.False(failed.OsStateApplied);
        Assert.False(failed.DataPlaneStarted);
        Assert.False(failed.PendingRestore);
        Assert.Equal(TunnelHostErrorCode.PlatformApplyFailed, failed.LastErrorCode);
        Assert.Equal(1, failed.RollbackCount);
        Assert.DoesNotContain(host.GetLogs(), entry => entry.Message.Contains("apply-raw-marker-5521", StringComparison.Ordinal));
        Assert.Contains(host.GetLogs(), entry => entry.Code == "OsRestored");

        platform.ApplyException = null;
        await host.StartAsync();
        TunnelHostSnapshot restarted = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Running, restarted.State);
        Assert.Equal(2, restarted.Generation);
        Assert.True(restarted.OsStateApplied);
        Assert.Equal(2, platform.ApplyCalls);
        Assert.Equal(1, firstDevice.DisposeCount);
        Assert.Equal(0, secondDevice.DisposeCount);

        await host.StopAsync();
        Assert.Equal(2, platform.RestoreCalls);
        Assert.Equal(1, secondDevice.DisposeCount);
        Assert.Equal(TunnelHostState.Stopped, host.State);
        Assert.Equal(2, host.GetSnapshot().RollbackCount);
    }

    [Fact]
    public async Task Apply_failure_with_failed_rollback_blocks_and_stop_retry_restores_os_state()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(folder.JournalPath)
        {
            ApplyException = new IOException("apply unavailable"),
            RestoreFailuresRemaining = 1,
        };
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.RollbackFailed, error.Code);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(0, device.DisposeCount);
        Assert.True(File.Exists(folder.JournalPath));
        TunnelHostSnapshot blocked = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Blocked, blocked.State);
        Assert.True(blocked.PendingRestore);
        Assert.True(blocked.JournalPresent);
        Assert.False(blocked.OsStateApplied);
        Assert.Equal(TunnelHostErrorCode.RollbackFailed, blocked.LastErrorCode);
        Assert.Contains(host.GetLogs(), entry => entry.Code == "RestoreFailed");

        await host.StopAsync();
        TunnelHostSnapshot restored = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, restored.State);
        Assert.False(restored.PendingRestore);
        Assert.False(restored.JournalPresent);
        Assert.Null(restored.LastErrorCode);
        Assert.Equal(2, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.Equal(1, host.GetSnapshot().RollbackCount);
    }

    [Fact]
    public async Task Cancellation_during_capture_disposes_device_without_os_mutation()
    {
        using var folder = new TempFolder();
        var firstDevice = new FakeTunDevice();
        var secondDevice = new FakeTunDevice();
        var queue = new Queue<FakeTunDevice>([firstDevice, secondDevice]);
        var platform = new FakeTunnelPlatform(folder.JournalPath) { CaptureWaitsForCancellation = true };
        var options = TestOptions.Create(platform, folder.JournalPath, _ => queue.Dequeue());
        await using var host = new TunnelHost(options);
        using var cancellation = new CancellationTokenSource();

        Task start = host.StartAsync(cancellation.Token);
        await platform.CaptureEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.Equal(0, platform.RestoreCalls);
        Assert.Equal(1, firstDevice.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        TunnelHostSnapshot cancelled = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, cancelled.State);
        Assert.False(cancelled.PendingRestore);
        Assert.False(cancelled.OsStateApplied);
        Assert.Null(cancelled.LastErrorCode);

        platform.CaptureWaitsForCancellation = false;
        await host.StartAsync();
        Assert.Equal(TunnelHostState.Running, host.State);
        Assert.Equal(0, secondDevice.DisposeCount);
        await host.StopAsync();
        Assert.Equal(1, secondDevice.DisposeCount);
    }

    [Fact]
    public async Task Cancellation_during_apply_rolls_back_os_state_and_throws_cancellation()
    {
        using var folder = new TempFolder();
        var firstDevice = new FakeTunDevice();
        var secondDevice = new FakeTunDevice();
        var queue = new Queue<FakeTunDevice>([firstDevice, secondDevice]);
        var platform = new FakeTunnelPlatform(folder.JournalPath) { ApplyWaitsForCancellation = true };
        var options = TestOptions.Create(platform, folder.JournalPath, _ => queue.Dequeue());
        await using var host = new TunnelHost(options);
        using var cancellation = new CancellationTokenSource();

        Task start = host.StartAsync(cancellation.Token);
        await platform.ApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, firstDevice.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        TunnelHostSnapshot cancelled = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, cancelled.State);
        Assert.False(cancelled.PendingRestore);
        Assert.False(cancelled.OsStateApplied);
        Assert.Equal(TunnelHostErrorCode.PlatformApplyFailed, cancelled.LastErrorCode);
        Assert.Contains(host.GetLogs(), entry => entry.Code == "OsRestored");

        platform.ApplyWaitsForCancellation = false;
        await host.StartAsync();
        Assert.Equal(TunnelHostState.Running, host.State);
        await host.StopAsync();
        Assert.Equal(2, platform.RestoreCalls);
        Assert.Equal(1, secondDevice.DisposeCount);
    }

    [Fact]
    public async Task Stop_restore_failure_blocks_with_pending_restore_and_retry_succeeds()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);
        await host.StartAsync();
        await device.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        platform.RestoreFailuresRemaining = 1;

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StopAsync());

        Assert.Equal(TunnelHostErrorCode.RestoreFailed, error.Code);
        TunnelHostSnapshot blocked = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Blocked, blocked.State);
        Assert.True(blocked.PendingRestore);
        Assert.True(blocked.JournalPresent);
        Assert.True(blocked.OsStateApplied);
        Assert.True(blocked.DataPlaneStarted);
        Assert.True(blocked.DataPlaneCompleted);
        Assert.Equal(TunnelHostErrorCode.RestoreFailed, blocked.LastErrorCode);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(0, device.DisposeCount);
        Assert.True(File.Exists(folder.JournalPath));

        await host.StopAsync();
        TunnelHostSnapshot stopped = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, stopped.State);
        Assert.False(stopped.PendingRestore);
        Assert.False(stopped.JournalPresent);
        Assert.False(stopped.OsStateApplied);
        Assert.Null(stopped.LastErrorCode);
        Assert.Equal(2, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.Equal(1, stopped.RollbackCount);
    }

    [Fact]
    public async Task Unexpected_data_plane_exit_degrades_after_restoring_and_closing_device()
    {
        using var folder = new TempFolder();
        var trace = new TestTrace();
        var device = new FakeTunDevice(trace, "device", exitImmediately: true);
        var platform = new FakeTunnelPlatform(folder.JournalPath, trace);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        TunnelHostSnapshot degraded = await TestWait.ForStateAsync(host, TunnelHostState.Degraded);

        Assert.Equal(TunnelHostErrorCode.DataPlaneExited, degraded.LastErrorCode);
        Assert.False(degraded.PendingRestore);
        Assert.False(degraded.JournalPresent);
        Assert.False(degraded.OsStateApplied);
        Assert.True(degraded.DataPlaneStarted);
        Assert.True(degraded.DataPlaneCompleted);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.Contains(host.GetLogs(), entry => entry.Code == "DataPlaneExited");
        string[] traceOrder = trace.ToArray();
        int restoreIndex = Array.IndexOf(traceOrder, "platform.restore");
        int disposeIndex = Array.IndexOf(traceOrder, "device.dispose");
        Assert.True(restoreIndex >= 0 && disposeIndex > restoreIndex, string.Join(",", traceOrder));

        await host.StopAsync();
        TunnelHostSnapshot stopped = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, stopped.State);
        Assert.Null(stopped.LastErrorCode);
        Assert.Equal(1, platform.RestoreCalls);
    }

    [Fact]
    public async Task Run_throws_data_plane_exited_when_device_loop_ends_by_itself()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice(exitImmediately: true);
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.RunAsync());

        Assert.Equal(TunnelHostErrorCode.DataPlaneExited, error.Code);
        TunnelHostSnapshot degraded = await TestWait.ForStateAsync(host, TunnelHostState.Degraded);
        Assert.False(degraded.PendingRestore);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
    }

    [Fact]
    public async Task Run_cancellation_stops_data_plane_restores_os_state_and_rethrows()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);
        using var cancellation = new CancellationTokenSource();

        Task run = host.RunAsync(cancellation.Token);
        await device.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        TunnelHostSnapshot snapshot = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, snapshot.State);
        Assert.False(snapshot.PendingRestore);
        Assert.False(snapshot.JournalPresent);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
    }

    [Fact]
    public async Task Logs_and_journal_do_not_contain_rules_or_raw_failure_text_and_logs_are_bounded()
    {
        using var folder = new TempFolder();
        const string ruleMarker = "rule-marker-9471.invalid";
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var queue = new Queue<FakeTunDevice>([new FakeTunDevice(), new FakeTunDevice(), new FakeTunDevice()]);
        var options = TestOptions.Create(
            platform,
            folder.JournalPath,
            _ => queue.Dequeue(),
            "RULE DOMAIN," + ruleMarker + ",REJECT\nRULE MATCH,REJECT",
            logCapacity: 4);
        await using var host = new TunnelHost(options);

        for (int i = 0; i < 2; i++)
        {
            await host.StartAsync();
            string journalText = await File.ReadAllTextAsync(folder.JournalPath);
            Assert.DoesNotContain(ruleMarker, journalText, StringComparison.Ordinal);
            Assert.DoesNotContain("RULE MATCH", journalText, StringComparison.Ordinal);
            await host.StopAsync();
        }
        platform.CaptureException = new InvalidOperationException("raw-failure-marker-6630");
        await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        IReadOnlyList<TunnelHostLogEntry> logs = host.GetLogs();
        Assert.InRange(logs.Count, 1, 4);
        Assert.Equal(logs.Select(entry => entry.Sequence).OrderBy(sequence => sequence), logs.Select(entry => entry.Sequence));
        Assert.DoesNotContain(logs, entry => entry.Message.Contains(ruleMarker, StringComparison.Ordinal));
        Assert.DoesNotContain(logs, entry => entry.Message.Contains("raw-failure-marker-6630", StringComparison.Ordinal));
        Assert.All(logs, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Code)));
        Assert.False(File.Exists(folder.JournalPath));
    }

    [Fact]
    public async Task Dispose_releases_handles_leaves_journal_when_restore_fails_and_static_recovery_finishes()
    {
        using var folder = new TempFolder();
        var device = new FakeTunDevice();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath, _ => device);
        var host = new TunnelHost(options);
        await host.StartAsync();
        await device.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        platform.RestoreFailuresRemaining = 1;

        await host.DisposeAsync();
        TunnelHostSnapshot blocked = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Blocked, blocked.State);
        Assert.True(blocked.PendingRestore);
        Assert.True(blocked.JournalPresent);
        Assert.Equal(TunnelHostErrorCode.RestoreFailed, blocked.LastErrorCode);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.True(File.Exists(folder.JournalPath));

        Assert.True(await TunnelHost.RecoverAsync(options));
        Assert.Equal(2, platform.RestoreCalls);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.False(await TunnelHost.RecoverAsync(options));
        Assert.Equal(2, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        await host.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.StartAsync());
    }
}

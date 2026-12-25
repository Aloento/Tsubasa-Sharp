namespace TsubasaSharp.SystemProxy.Tests;

public sealed class SystemProxyRoleTests
{
    [Fact]
    public void WindowsBackend_ReportsHttpAndHttps_NotSocks()
    {
        var backend = new WindowsSystemProxyBackend(new InMemoryWindowsRegistry());

        Assert.True(backend.IsSupported);
        Assert.Equal(SystemProxyRole.Http | SystemProxyRole.Https, backend.SupportedRoles);
        Assert.Equal(SystemProxyRole.None, backend.SupportedRoles & SystemProxyRole.Socks);
    }

    [Fact]
    public void WindowsDefaultBackend_ReportsRolesOnlyWhenSupported()
    {
        var backend = new WindowsSystemProxyBackend();

        Assert.Equal(
            OperatingSystem.IsWindows() ? SystemProxyRole.Http | SystemProxyRole.Https : SystemProxyRole.None,
            backend.SupportedRoles);
    }

    [Fact]
    public void MacOsBackend_ReportsAllRolesWhenProbeSucceeds_AndNoneWhenItFails()
    {
        var supported = new MacOsSystemProxyBackend(new FakeNetworkSetup("Ethernet"));
        Assert.True(supported.IsSupported);
        Assert.Equal(SystemProxyRole.All, supported.SupportedRoles);

        var unsupported = new MacOsSystemProxyBackend(new FakeNetworkSetup("Ethernet") { ProbeSucceeds = false });
        Assert.False(unsupported.IsSupported);
        Assert.Equal(SystemProxyRole.None, unsupported.SupportedRoles);
    }

    [Fact]
    public void GsettingsBackend_ReportsAllRolesWhenProbeSucceeds_AndNoneWhenItFails()
    {
        var supported = new GsettingsSystemProxyBackend(new FakeGsettings());
        Assert.True(supported.IsSupported);
        Assert.Equal(SystemProxyRole.All, supported.SupportedRoles);

        var unsupported = new GsettingsSystemProxyBackend(new FakeGsettings { ProbeSucceeds = false });
        Assert.False(unsupported.IsSupported);
        Assert.Equal(SystemProxyRole.None, unsupported.SupportedRoles);
    }

    [Fact]
    public void UnsupportedBackend_ReportsNoRoles()
    {
        var backend = new UnsupportedSystemProxyBackend("not available");

        Assert.Equal(SystemProxyRole.None, backend.SupportedRoles);
    }

    [Fact]
    public async Task Manager_WindowsSnapshots_ReportOnlyHttpAndHttps_BeforeAndAfterEnableAndDisable()
    {
        using var temp = new TempDirectory();
        var backend = new DelegatingBackend(new WindowsSystemProxyBackend(new InMemoryWindowsRegistry()));
        using var manager = new SystemProxyManager(backend, new SystemProxyLedgerStore(temp.DirectoryPath));
        var expected = SystemProxyRole.Http | SystemProxyRole.Https;

        Assert.Equal(expected, manager.SupportedRoles);
        Assert.Equal(expected, manager.Current.SupportedRoles);

        var enabled = await manager.EnableAsync(SystemProxyEndpoint.Loopback(7890));
        Assert.True(enabled.Enabled);
        Assert.Equal(expected, enabled.SupportedRoles);
        Assert.Equal(expected, manager.SupportedRoles);

        var disabled = await manager.DisableAsync();
        Assert.Equal(SystemProxyState.Disabled, disabled.State);
        Assert.Equal(expected, disabled.SupportedRoles);
    }

    [Fact]
    public async Task Manager_GsettingsSnapshots_ReportAllRoles()
    {
        using var temp = new TempDirectory();
        var backend = new GsettingsSystemProxyBackend(new FakeGsettings());
        using var manager = new SystemProxyManager(backend, new SystemProxyLedgerStore(temp.DirectoryPath));

        Assert.Equal(SystemProxyRole.All, manager.Current.SupportedRoles);
        var enabled = await manager.EnableAsync(SystemProxyEndpoint.Loopback(7890));
        Assert.Equal(SystemProxyRole.All, enabled.SupportedRoles);
        var disabled = await manager.DisableAsync();
        Assert.Equal(SystemProxyRole.All, disabled.SupportedRoles);
    }

    [Fact]
    public async Task Manager_UnsupportedSnapshots_ReportNoRoles()
    {
        using var temp = new TempDirectory();
        using var manager = new SystemProxyManager(
            new UnsupportedSystemProxyBackend("not available"),
            new SystemProxyLedgerStore(temp.DirectoryPath));

        Assert.Equal(SystemProxyRole.None, manager.SupportedRoles);
        Assert.Equal(SystemProxyRole.None, manager.Current.SupportedRoles);
        await Assert.ThrowsAsync<SystemProxyException>(() => manager.EnableAsync(SystemProxyEndpoint.Loopback(7890)));
        Assert.Equal(SystemProxyRole.None, manager.Current.SupportedRoles);
    }
}

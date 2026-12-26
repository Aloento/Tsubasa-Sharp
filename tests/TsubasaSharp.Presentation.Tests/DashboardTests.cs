using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class DashboardTests
{
    private static (DashboardViewModel Vm, FakeSession Session, FakeActiveProfile Profiles, LocalizationService Loc) Create(
        string language = LocalizationService.ChineseSimplified)
    {
        var loc = TestData.Loc(language);
        var session = new FakeSession();
        var profiles = new FakeActiveProfile();
        return (new DashboardViewModel(session, loc, profiles), session, profiles, loc);
    }

    [Fact]
    public void Initial_Disconnected_IsLocalizedAndEmpty()
    {
        (DashboardViewModel vm, _, _, LocalizationService loc) = Create();
        Assert.Equal(ClientConnectionState.Disconnected, vm.State);
        Assert.True(vm.IsDisconnected);
        Assert.False(vm.IsConnecting);
        Assert.False(vm.IsConnected);
        Assert.False(vm.IsError);
        Assert.Equal(loc[LocKeys.DashboardStateStopped], vm.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintStopped], vm.StateHint);
        Assert.False(vm.HasActiveProfile);
        Assert.Equal(loc[LocKeys.DashboardNoActiveProfile], vm.ActiveProfileName);
        Assert.Equal(string.Empty, vm.ActiveProfileEndpoint);
        Assert.Equal(string.Empty, vm.ActiveProfileSummary);
        Assert.False(vm.HasEndpoint);
        Assert.Equal(loc[LocKeys.DashboardNoEndpoint], vm.EndpointText);
        Assert.Equal("0", vm.ActiveConnectionsText);
        Assert.Equal("0", vm.TotalConnectionsText);
        Assert.Equal("0 B", vm.BytesUpText);
        Assert.Equal("0 B", vm.BytesDownText);
        Assert.Equal("—", vm.ConnectedSinceText);
        Assert.False(vm.HasSessionError);
        Assert.False(vm.HasActionError);
        Assert.False(vm.HasCopyFeedback);
        Assert.False(vm.StartCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Start_WithoutProfile_ShowsLocalizedErrorAndNeverCallsController()
    {
        (DashboardViewModel vm, FakeSession session, _, LocalizationService loc) = Create();
        await vm.StartAsync();
        Assert.True(vm.HasActionError);
        Assert.Equal(loc[LocKeys.DashboardErrorNoProfile], vm.ActionErrorText);
        Assert.False(vm.HasActionErrorDetail);
        Assert.Equal(0, session.StartCalls);
        Assert.False(vm.IsBusy);
        Assert.Equal(ClientConnectionState.Disconnected, vm.State);
    }

    [Fact]
    public void TunnelStatus_ReportsLocalLayer3FactsAndCounters()
    {
        var loc = TestData.Loc();
        var session = new FakeSession();
        var tunnel = new ClientTunnelStatus(
            "10.9.0.2", 24, "fd09::2", 64, Ipv6Enabled: true, Mtu: 1380,
            PacketsToTunnel: 7, PacketsFromTunnel: 8,
            BytesToTunnel: 700, BytesFromTunnel: 900,
            LocalDrops: 3, Active: true);
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 5, state: ClientConnectionState.Connected) with { TunnelStatus = tunnel }, raise: false);

        var vm = new DashboardViewModel(session, loc, new FakeActiveProfile());

        Assert.True(vm.HasTunnelStatus);
        Assert.Same(tunnel, vm.TunnelStatus);
        Assert.Equal("10.9.0.2/24", vm.TunnelIpv4Text);
        Assert.Equal("fd09::2/64 · " + loc[LocKeys.DashboardTunnelIpv6Enabled], vm.TunnelIpv6Text);
        Assert.Equal("1,380", vm.TunnelMtuText);
        Assert.Equal("7", vm.TunnelPacketsToTunnelText);
        Assert.Equal("8", vm.TunnelPacketsFromTunnelText);
        Assert.Equal("700 B", vm.TunnelBytesToTunnelText);
        Assert.Equal("900 B", vm.TunnelBytesFromTunnelText);
        Assert.Equal("3", vm.TunnelLocalDropsText);
        Assert.True(vm.TunnelStatus!.Active);
    }

    [Fact]
    public void TunnelStatus_DisabledIpv6UsesLocalBlockingTextAndClearsWhenStatusBecomesNull()
    {
        var loc = TestData.Loc();
        var session = new FakeSession();
        var profiles = new FakeActiveProfile();
        var disabled = new ClientTunnelStatus(
            "10.9.0.2", 24, null, 0, Ipv6Enabled: false, Mtu: 1400,
            PacketsToTunnel: 0, PacketsFromTunnel: 0,
            BytesToTunnel: 0, BytesFromTunnel: 0,
            LocalDrops: 0, Active: true);
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected) with { TunnelStatus = disabled }, raise: false);
        var vm = new DashboardViewModel(session, loc, profiles);

        Assert.True(vm.HasTunnelStatus);
        Assert.False(vm.TunnelStatus!.Ipv6Active);
        Assert.True(vm.TunnelStatus.Ipv6BlockedLocally);
        Assert.Equal(loc[LocKeys.DashboardTunnelIpv6Disabled], vm.TunnelIpv6Text);
        Assert.Equal("1,400", vm.TunnelMtuText);

        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 2, state: ClientConnectionState.Disconnected));

        Assert.False(vm.HasTunnelStatus);
        Assert.Null(vm.TunnelStatus);
        Assert.Equal(string.Empty, vm.TunnelIpv4Text);
        Assert.Equal(string.Empty, vm.TunnelIpv6Text);
        Assert.Equal(string.Empty, vm.TunnelPacketsToTunnelText);
        Assert.Equal(string.Empty, vm.TunnelBytesFromTunnelText);
        Assert.Equal(string.Empty, vm.TunnelLocalDropsText);
    }

    [Fact]
    public void ActiveProfileSelection_UpdatesSummaryAndStartAvailability()
    {
        (DashboardViewModel vm, _, FakeActiveProfile profiles, LocalizationService loc) = Create();
        ClientProfile profile = TestData.Profile(name: "Home node", host: "node.example", port: 8443, generation: 12, repairs: 4, harq: true, obfs: ObfsPrefix.Tls);
        profiles.Set(profile);

        Assert.True(vm.HasActiveProfile);
        Assert.Equal("Home node", vm.ActiveProfileName);
        Assert.Equal("node.example:8443", vm.ActiveProfileEndpoint);
        Assert.Equal(DisplayText.ProfileSummary(loc, profile), vm.ActiveProfileSummary);
        Assert.Equal(loc[LocKeys.DashboardNoActiveProfileHint], vm.ActiveProfileHint);
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.Equal(loc[LocKeys.DashboardStart], vm.StartLabel);

        profiles.Set(null);
        Assert.False(vm.HasActiveProfile);
        Assert.False(vm.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task Start_Success_ShowsLiveEndpointMetricsAndConnectedSince()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        ClientProfile profile = TestData.Profile(name: "Home node");
        profiles.Set(profile);
        var props = new List<string?>();
        vm.PropertyChanged += (_, e) => props.Add(e.PropertyName);

        await vm.StartCommand.ExecuteAsync();

        Assert.Equal(1, session.StartCalls);
        Assert.Same(profile, session.LastStartProfile);
        Assert.Equal(ClientConnectionState.Connected, vm.State);
        Assert.False(vm.IsConnected);
        Assert.True(vm.IsEngineReady);
        Assert.True(vm.IsLocalOnly);
        Assert.False(vm.IsDisconnected);
        Assert.Equal(loc[LocKeys.DashboardStateEngineReady], vm.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintEngineReady], vm.StateHint);
        Assert.True(vm.HasEndpoint);
        Assert.Equal("127.0.0.1:1080", vm.EndpointText);
        Assert.Equal("2", vm.ActiveConnectionsText);
        Assert.Equal("3", vm.TotalConnectionsText);
        Assert.Equal("2.0 KB", vm.BytesUpText);
        Assert.Equal("4.0 KB", vm.BytesDownText);
        Assert.Equal(DisplayFormat.Timestamp(DateTimeOffset.UnixEpoch.AddDays(2)), vm.ConnectedSinceText);
        Assert.False(vm.HasSessionError);
        Assert.False(vm.HasActionError);
        Assert.False(vm.IsStarting);
        Assert.False(vm.IsBusy);
        Assert.False(vm.StartCommand.CanExecute(null));
        Assert.True(vm.StopCommand.CanExecute(null));
        Assert.Contains(string.Empty, props);
    }

    [Fact]
    public async Task Start_WhileInFlight_IsBusyLabelsStartingAndBlocksCommands()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        ClientProfile profile = TestData.Profile();
        profiles.Set(profile);
        var gate = new TaskCompletionSource<ClientSessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnStart = async (p, _) =>
        {
            session.SetSnapshot(FakeSession.MakeSnapshot(revision: 2, state: ClientConnectionState.Connecting, profile: p));
            return await gate.Task;
        };

        Task startTask = vm.StartAsync();

        Assert.True(vm.IsStarting);
        Assert.True(vm.IsBusy);
        Assert.Equal(ClientConnectionState.Connecting, vm.State);
        Assert.Equal(loc[LocKeys.DashboardStateStarting], vm.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStarting], vm.StartLabel);
        Assert.False(vm.StartCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
        Assert.True(vm.IsConnecting);

        await vm.StartAsync();
        Assert.Equal(1, session.StartCalls);

        ClientSessionSnapshot connected = FakeSession.MakeSnapshot(revision: 3, state: ClientConnectionState.Connected, profile: profile, proxyHost: "127.0.0.1", proxyPort: 1080, activeConnections: 1, totalConnections: 1, bytesUp: 1, bytesDown: 2, connectedSince: DateTimeOffset.UtcNow);
        gate.SetResult(connected);
        await startTask;

        Assert.False(vm.IsStarting);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsConnected);
        Assert.True(vm.IsEngineReady);
        Assert.True(vm.IsLocalOnly);
        Assert.Equal("127.0.0.1:1080", vm.EndpointText);
        Assert.Equal("1", vm.ActiveConnectionsText);
        Assert.Equal("2 B", vm.BytesDownText);
        Assert.True(vm.StopCommand.CanExecute(null));
    }

    [Fact]
    public async Task Start_ErrorSnapshot_ShowsLocalizedActionErrorAndAllowsStopOrRetry()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        ClientProfile profile = TestData.Profile();
        profiles.Set(profile);
        session.OnStart = (p, _) =>
        {
            ClientSessionSnapshot failed = FakeSession.MakeSnapshot(revision: 2, state: ClientConnectionState.Error, profile: p, errorMessage: "engine process exited");
            session.SetSnapshot(failed);
            return Task.FromResult(failed);
        };

        await vm.StartAsync();

        Assert.Equal(ClientConnectionState.Error, vm.State);
        Assert.True(vm.IsError);
        Assert.Equal(loc[LocKeys.DashboardStateError], vm.StateLabel);
        Assert.True(vm.HasSessionError);
        Assert.Equal("engine process exited", vm.SessionErrorText);
        Assert.True(vm.HasActionError);
        Assert.Equal(loc[LocKeys.DashboardErrorStartGeneric], vm.ActionErrorText);
        Assert.Equal("engine process exited", vm.ActionErrorDetail);
        Assert.False(vm.IsBusy);
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.True(vm.StopCommand.CanExecute(null));
    }

    public static IEnumerable<object[]> StartFailureCases()
    {
        yield return [new ClientCliNotFoundException("tsubasa-sharp.exe not found"), LocKeys.DashboardErrorCliMissing];
        yield return [new ClientProfileValidationException("ServerPort", "Invalid port"), LocKeys.DashboardErrorProfileInvalid];
        yield return [new ClientSessionConflictException(TestData.Profile(name: "active"), TestData.Profile(name: "requested")), LocKeys.DashboardErrorConflict];
        yield return [new ObjectDisposedException("ClientSessionController"), LocKeys.DashboardErrorDisposed];
        yield return [new InvalidOperationException("unexpected"), LocKeys.DashboardErrorStartGeneric];
    }

    [Theory]
    [MemberData(nameof(StartFailureCases))]
    public async Task Start_ControllerExceptions_MapToLocalizedErrorWithRawDetail(Exception failure, string expectedKey)
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        profiles.Set(TestData.Profile());
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 2));
        session.OnStart = (_, _) => Task.FromException<ClientSessionSnapshot>(failure);

        await vm.StartAsync();

        Assert.True(vm.HasActionError);
        Assert.Equal(loc[expectedKey], vm.ActionErrorText);
        Assert.Equal(failure.Message, vm.ActionErrorDetail);
        Assert.True(vm.HasActionErrorDetail);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsStarting);
        Assert.Equal(ClientConnectionState.Disconnected, vm.State);
    }

    [Fact]
    public async Task Start_Cancellation_IsNotShownAsAnError()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, _) = Create();
        profiles.Set(TestData.Profile());
        session.OnStart = (_, _) => Task.FromException<ClientSessionSnapshot>(new OperationCanceledException());

        await vm.StartAsync();

        Assert.False(vm.HasActionError);
        Assert.False(vm.IsBusy);
        Assert.Equal(ClientConnectionState.Disconnected, vm.State);
    }

    [Fact]
    public async Task Stop_Success_ReturnsToDisconnectedAndClearsEndpoint()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        profiles.Set(TestData.Profile());
        await vm.StartAsync();
        session.OnStop = _ =>
        {
            ClientSessionSnapshot stopped = FakeSession.MakeSnapshot(revision: 10);
            session.SetSnapshot(stopped);
            return Task.FromResult(stopped);
        };

        await vm.StopAsync();

        Assert.Equal(1, session.StopCalls);
        Assert.True(vm.IsDisconnected);
        Assert.Equal(loc[LocKeys.DashboardStateStopped], vm.StateLabel);
        Assert.False(vm.HasEndpoint);
        Assert.Equal(loc[LocKeys.DashboardNoEndpoint], vm.EndpointText);
        Assert.False(vm.HasSessionError);
        Assert.False(vm.IsBusy);
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));
    }

    [Fact]
    public async Task Stop_WhileInFlight_IsBusyWithStoppingLabel()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        profiles.Set(TestData.Profile());
        await vm.StartAsync();
        var gate = new TaskCompletionSource<ClientSessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnStop = _ => gate.Task;

        Task stopTask = vm.StopAsync();

        Assert.True(vm.IsStopping);
        Assert.True(vm.IsBusy);
        Assert.Equal(loc[LocKeys.DashboardStopping], vm.StopLabel);
        Assert.False(vm.StartCommand.CanExecute(null));
        Assert.False(vm.StopCommand.CanExecute(null));

        gate.SetResult(FakeSession.MakeSnapshot(revision: 9));
        await stopTask;
        Assert.False(vm.IsStopping);
        Assert.True(vm.IsDisconnected);
    }

    [Fact]
    public async Task Stop_Exception_ShowsLocalizedStopErrorAndRefreshesSnapshot()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        profiles.Set(TestData.Profile());
        await vm.StartAsync();
        session.OnStop = _ => Task.FromException<ClientSessionSnapshot>(new InvalidOperationException("stop blew up"));

        await vm.StopAsync();

        Assert.True(vm.HasActionError);
        Assert.Equal(loc[LocKeys.DashboardErrorStopGeneric], vm.ActionErrorText);
        Assert.Equal("stop blew up", vm.ActionErrorDetail);
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsStopping);
        Assert.False(vm.IsConnected);
        Assert.True(vm.IsEngineReady);
    }

    [Fact]
    public async Task StateChange_ToError_ShowsSessionErrorText()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        profiles.Set(TestData.Profile());
        await vm.StartAsync();
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 5, state: ClientConnectionState.Error, profile: profiles.ActiveProfile, errorMessage: "ready timeout"));

        Assert.True(vm.IsError);
        Assert.Equal(loc[LocKeys.DashboardStateError], vm.StateLabel);
        Assert.True(vm.HasSessionError);
        Assert.Equal("ready timeout", vm.SessionErrorText);
        Assert.False(vm.HasActionError);
        Assert.True(vm.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task StateChange_StaleRevision_IsIgnored()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, _) = Create();
        profiles.Set(TestData.Profile());
        await vm.StartAsync();
        int changes = 0;
        vm.PropertyChanged += (_, _) => changes++;
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 0, state: ClientConnectionState.Disconnected));
        Assert.False(vm.IsConnected);
        Assert.True(vm.IsEngineReady);
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task LanguageSwitch_RefreshesAllVisibleLabels()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, LocalizationService loc) = Create();
        profiles.Set(TestData.Profile());
        profiles.Set(null);
        await vm.StartAsync();
        Assert.True(vm.HasActionError);
        Assert.Equal(loc[LocKeys.DashboardErrorNoProfile], vm.ActionErrorText);

        loc.SetLanguage("en-US");

        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardStateStopped], vm.StateLabel);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardNoActiveProfile], vm.ActiveProfileName);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardNoEndpoint], vm.EndpointText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardErrorNoProfile], vm.ActionErrorText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardStart], vm.StartLabel);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardStop], vm.StopLabel);
    }

    [Fact]
    public void CopyFeedback_IsLocalizedAndCanBeCleared()
    {
        (DashboardViewModel vm, _, _, LocalizationService loc) = Create();
        vm.ReportCopyResult(true);
        Assert.True(vm.HasCopyFeedback);
        Assert.Equal(loc[LocKeys.DashboardCopySuccess], vm.CopyFeedback);
        vm.ReportCopyResult(false);
        Assert.Equal(loc[LocKeys.DashboardCopyFailure], vm.CopyFeedback);
        loc.SetLanguage("en-US");
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardCopyFailure], vm.CopyFeedback);
        vm.ClearCopyFeedback();
        Assert.False(vm.HasCopyFeedback);
        Assert.Equal(string.Empty, vm.CopyFeedback);
    }

    [Fact]
    public async Task Dispose_UnsubscribesFromSessionAndProfileChanges()
    {
        (DashboardViewModel vm, FakeSession session, FakeActiveProfile profiles, _) = Create();
        profiles.Set(TestData.Profile());
        vm.Dispose();
        int changes = 0;
        vm.PropertyChanged += (_, _) => changes++;
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 7, state: ClientConnectionState.Connected));
        profiles.Set(null);
        Assert.Equal(0, changes);
        Assert.True(vm.IsDisconnected);
        await Task.CompletedTask;
    }
}

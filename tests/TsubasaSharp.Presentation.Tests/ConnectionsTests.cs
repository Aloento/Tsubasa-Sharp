using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ConnectionsTests
{
    [Fact]
    public void Initial_ShowsAggregateCountersAndNoFabricatedRows()
    {
        DateTimeOffset since = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);
        DateTimeOffset updated = since.AddSeconds(90);
        ClientSessionSnapshot snapshot = FakeSession.MakeSnapshot(
            revision: 4,
            state: ClientConnectionState.Connected,
            profile: TestData.Profile(),
            proxyHost: "127.0.0.1",
            proxyPort: 1080,
            activeConnections: 2,
            totalConnections: 5,
            bytesUp: 2048,
            bytesDown: 1024L * 1024,
            connectedSince: since) with { UpdatedAt = updated };
        var loc = TestData.Loc();
        var vm = new ConnectionsViewModel(new FakeSession(snapshot), loc);

        Assert.Equal(ClientConnectionState.Connected, vm.State);
        Assert.Equal(loc[LocKeys.DashboardStateEngineReady], vm.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintEngineReady], vm.StateHint);
        Assert.False(vm.IsConnected);
        Assert.True(vm.IsLocalOnly);
        Assert.True(vm.IsActive);
        Assert.Equal("2", vm.ActiveConnectionsText);
        Assert.Equal("5", vm.TotalConnectionsText);
        Assert.Equal("2.0 KB", vm.BytesUpText);
        Assert.Equal("1.00 MB", vm.BytesDownText);
        Assert.Equal(DisplayFormat.Timestamp(since), vm.ConnectedSinceText);
        Assert.Equal(DisplayFormat.Timestamp(updated), vm.UpdatedAtText);
        Assert.NotNull(vm.ConnectionRows);
        Assert.Empty(vm.ConnectionRows);
    }

    [Fact]
    public void Changed_WithNewerRevision_UpdatesEveryAggregate()
    {
        var session = new FakeSession();
        var loc = TestData.Loc();
        var vm = new ConnectionsViewModel(session, loc);
        Assert.True(vm.IsConnected == false);
        Assert.Equal(ClientConnectionState.Disconnected, vm.State);

        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connecting));
        Assert.False(vm.IsConnected);
        Assert.True(vm.IsActive);
        Assert.Equal(loc[LocKeys.DashboardStateStarting], vm.StateLabel);

        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 2, state: ClientConnectionState.Connected, activeConnections: 10, totalConnections: 20, bytesUp: 1024, bytesDown: 1536, connectedSince: DateTimeOffset.UnixEpoch));
        Assert.False(vm.IsConnected);
        Assert.True(vm.IsLocalOnly);
        Assert.Equal("10", vm.ActiveConnectionsText);
        Assert.Equal("20", vm.TotalConnectionsText);
        Assert.Equal("1.0 KB", vm.BytesUpText);
        Assert.Equal("1.5 KB", vm.BytesDownText);
        Assert.Equal(DisplayFormat.Timestamp(DateTimeOffset.UnixEpoch), vm.ConnectedSinceText);
        Assert.Empty(vm.ConnectionRows);
    }

    [Fact]
    public void StaleRevision_IsIgnored()
    {
        var session = new FakeSession(FakeSession.MakeSnapshot(revision: 5, state: ClientConnectionState.Connected, activeConnections: 3, totalConnections: 4));
        var vm = new ConnectionsViewModel(session, TestData.Loc());

        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 2, state: ClientConnectionState.Disconnected));

        Assert.True(vm.IsActive);
        Assert.False(vm.IsConnected);
        Assert.Equal("3", vm.ActiveConnectionsText);
        Assert.Equal("4", vm.TotalConnectionsText);
    }

    [Fact]
    public void LanguageSwitch_RefreshesLabelsButKeepsNumbers()
    {
        var loc = TestData.Loc();
        var session = new FakeSession(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected, activeConnections: 3));
        var vm = new ConnectionsViewModel(session, loc);
        string before = vm.StateLabel;

        loc.SetLanguage("en-US");

        Assert.NotEqual(before, vm.StateLabel);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardStateEngineReady], vm.StateLabel);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardStateHintEngineReady], vm.StateHint);
        Assert.Equal("3", vm.ActiveConnectionsText);
    }

    [Fact]
    public void Dispose_StopsListening()
    {
        var loc = TestData.Loc();
        var session = new FakeSession();
        var vm = new ConnectionsViewModel(session, loc);
        vm.Dispose();
        int changes = 0;
        vm.PropertyChanged += (_, _) => changes++;
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 2, state: ClientConnectionState.Connected));
        loc.SetLanguage("en-US");
        Assert.Equal(0, changes);
        Assert.Equal(ClientConnectionState.Disconnected, vm.State);
    }
}

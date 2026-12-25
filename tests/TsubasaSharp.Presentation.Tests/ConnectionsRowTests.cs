using System.Collections.Specialized;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ConnectionsRowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static ClientConnectionRow Row(
        long id,
        ClientConnectionRowState state = ClientConnectionRowState.Open,
        ClientConnectionProtocol protocol = ClientConnectionProtocol.Socks5,
        string? host = "example.com",
        int? port = 443,
        long bytesUp = 0,
        long bytesDown = 0,
        string? error = null,
        DateTimeOffset? connectedAt = null,
        DateTimeOffset? closedAt = null)
    {
        DateTimeOffset start = connectedAt ?? T0.AddSeconds(id);
        DateTimeOffset? end = closedAt ?? (state == ClientConnectionRowState.Open ? null : start.AddSeconds(5));
        return new ClientConnectionRow(id, protocol, host, port, start, end, bytesUp, bytesDown, state, error);
    }

    private static ClientSessionSnapshot Snapshot(
        long revision,
        ClientConnectionState state = ClientConnectionState.Connected,
        IReadOnlyList<ClientConnectionRow>? rows = null,
        string? errorMessage = null,
        long activeConnections = 1,
        long totalConnections = 1,
        long bytesUp = 0,
        long bytesDown = 0) =>
        FakeSession.MakeSnapshot(
            revision: revision,
            state: state,
            errorMessage: errorMessage,
            activeConnections: activeConnections,
            totalConnections: totalConnections,
            bytesUp: bytesUp,
            bytesDown: bytesDown,
            connectedSince: state == ClientConnectionState.Disconnected ? null : T0) with
        { ConnectionRows = rows ?? Array.Empty<ClientConnectionRow>() };

    private static List<NotifyCollectionChangedEventArgs> TrackCollection(INotifyCollectionChanged collection)
    {
        var events = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, e) => events.Add(e);
        return events;
    }

    [Fact]
    public void InitialRows_AreProjectedNewestFirst_WithLocalizedValues()
    {
        var loc = TestData.Loc("en-US");
        ClientConnectionRow newest = Row(3, ClientConnectionRowState.Closed, ClientConnectionProtocol.HttpConnect, "2001:db8::1", 8443, 2048, 1536, "upstream closed\r\n  safely");
        ClientConnectionRow open = Row(2, ClientConnectionRowState.Open, ClientConnectionProtocol.Socks5, "example.com", 1080, 0, 1024);
        ClientConnectionRow oldest = Row(1, ClientConnectionRowState.Rejected, ClientConnectionProtocol.HttpPlain, null, null, 0, 0, "blocked");
        var session = new FakeSession(Snapshot(9, rows: [newest, open, oldest], activeConnections: 1, totalConnections: 3, bytesUp: 2048, bytesDown: 2560));

        using var vm = new ConnectionsViewModel(session, loc);

        Assert.Equal(new long[] { 3, 2, 1 }, vm.ConnectionRows.Select(r => r.Id).ToArray());
        ConnectionRowViewModel first = vm.ConnectionRows[0];
        Assert.Same(newest, first.Row);
        Assert.Equal("[2001:db8::1]:8443", first.TargetText);
        Assert.Equal(loc[LocKeys.ConnectionsProtocolHttpConnect], first.ProtocolText);
        Assert.Equal(loc[LocKeys.ConnectionsRowStateClosed], first.StateText);
        Assert.Equal("2.0 KB", first.BytesUpText);
        Assert.Equal("1.5 KB", first.BytesDownText);
        Assert.False(first.IsOpen);
        Assert.True(first.IsClosed);
        Assert.True(first.IsTerminal);
        Assert.Equal(loc[LocKeys.ConnectionsTimeLabelEnded], first.TimeLabel);
        Assert.Equal(DisplayFormat.Timestamp(newest.ConnectedAt), first.ConnectedAtText);
        Assert.Equal(DisplayFormat.Timestamp(newest.ClosedAt), first.ClosedAtText);
        Assert.Equal(DisplayFormat.Timestamp(newest.ClosedAt), first.TimeText);
        Assert.Equal("upstream closed safely", first.ErrorText);
        Assert.True(first.HasError);

        ConnectionRowViewModel second = vm.ConnectionRows[1];
        Assert.Equal("example.com:1080", second.TargetText);
        Assert.Equal("SOCKS5", second.ProtocolText);
        Assert.Equal(loc[LocKeys.ConnectionsRowStateOpen], second.StateText);
        Assert.Equal("0 B", second.BytesUpText);
        Assert.Equal("1.0 KB", second.BytesDownText);
        Assert.True(second.IsOpen);
        Assert.False(second.IsClosed);
        Assert.False(second.IsTerminal);
        Assert.Equal(loc[LocKeys.ConnectionsTimeLabelConnected], second.TimeLabel);
        Assert.Equal(DisplayFormat.Timestamp(second.ConnectedAt), second.TimeText);
        Assert.Equal("—", second.ClosedAtText);
        Assert.Empty(second.ErrorText);
        Assert.False(second.HasError);

        ConnectionRowViewModel third = vm.ConnectionRows[2];
        Assert.Equal(loc[LocKeys.ConnectionsTargetUnknown], third.TargetText);
        Assert.Equal("HTTP (plain)", third.ProtocolText);
        Assert.Equal(loc[LocKeys.ConnectionsRowStateRejected], third.StateText);
        Assert.True(third.IsTerminal);
        Assert.True(vm.HasRows);
        Assert.False(vm.ShowEmptyState);
        Assert.False(vm.ShowStoppedEmptyState);
        Assert.False(vm.ShowNoRowsEmptyState);
        Assert.Equal("1", vm.ActiveConnectionsText);
        Assert.Equal("3", vm.TotalConnectionsText);
        Assert.Equal("2.0 KB", vm.BytesUpText);
        Assert.Equal("2.5 KB", vm.BytesDownText);

        var readOnly = Assert.IsAssignableFrom<IList<ConnectionRowViewModel>>(vm.ConnectionRows);
        Assert.True(readOnly.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => readOnly.Add(vm.ConnectionRows[0]));
    }

    [Fact]
    public void NewRow_IsInsertedAtFront_WithoutRebuildingExistingRows()
    {
        var loc = TestData.Loc("en-US");
        var session = new FakeSession(Snapshot(1, rows: [Row(2), Row(1)]));
        using var vm = new ConnectionsViewModel(session, loc);
        ConnectionRowViewModel row2 = vm.ConnectionRows[0];
        ConnectionRowViewModel row1 = vm.ConnectionRows[1];
        var events = TrackCollection(vm.ConnectionRows);
        int row2Changes = 0;
        int row1Changes = 0;
        row2.PropertyChanged += (_, _) => row2Changes++;
        row1.PropertyChanged += (_, _) => row1Changes++;

        session.SetSnapshot(Snapshot(2, rows: [Row(3), Row(2), Row(1)]));

        Assert.Equal(new long[] { 3, 2, 1 }, vm.ConnectionRows.Select(r => r.Id).ToArray());
        Assert.Same(row2, vm.ConnectionRows[1]);
        Assert.Same(row1, vm.ConnectionRows[2]);
        Assert.Equal(0, row2Changes);
        Assert.Equal(0, row1Changes);
        NotifyCollectionChangedEventArgs changed = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, changed.Action);
        Assert.Equal(0, changed.NewStartingIndex);
        Assert.Equal(3L, Assert.IsType<ConnectionRowViewModel>(changed.NewItems![0]).Id);
    }

    [Fact]
    public void UpdatedRow_UpdatesInPlace_AndRaisesSpecificPropertyChanges()
    {
        var loc = TestData.Loc("en-US");
        var session = new FakeSession(Snapshot(1, rows: [Row(10, bytesUp: 1024, bytesDown: 1024)]));
        using var vm = new ConnectionsViewModel(session, loc);
        ConnectionRowViewModel item = Assert.Single(vm.ConnectionRows);
        var events = TrackCollection(vm.ConnectionRows);
        var names = new List<string?>();
        item.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        DateTimeOffset closedAt = T0.AddMinutes(3);
        ClientConnectionRow closed = Row(10, ClientConnectionRowState.Closed, bytesUp: 3072, bytesDown: 4096, error: "  failed\r\ncleanly  ", closedAt: closedAt);

        session.SetSnapshot(Snapshot(2, rows: [closed], activeConnections: 0, totalConnections: 1));

        Assert.Same(item, Assert.Single(vm.ConnectionRows));
        Assert.Equal(closed, item.Row);
        Assert.Equal(ClientConnectionRowState.Closed, item.State);
        Assert.Equal(loc[LocKeys.ConnectionsRowStateClosed], item.StateText);
        Assert.False(item.IsOpen);
        Assert.True(item.IsClosed);
        Assert.True(item.IsTerminal);
        Assert.Equal("3.0 KB", item.BytesUpText);
        Assert.Equal("4.0 KB", item.BytesDownText);
        Assert.Equal(loc[LocKeys.ConnectionsTimeLabelEnded], item.TimeLabel);
        Assert.Equal(DisplayFormat.Timestamp(closedAt), item.TimeText);
        Assert.Equal(DisplayFormat.Timestamp(closedAt), item.ClosedAtText);
        Assert.Equal("failed cleanly", item.ErrorText);
        Assert.True(item.HasError);
        Assert.Empty(events);
        Assert.Contains(nameof(ConnectionRowViewModel.Row), names);
        Assert.Contains(nameof(ConnectionRowViewModel.BytesUpText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.BytesDownText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.StateText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.IsOpen), names);
        Assert.Contains(nameof(ConnectionRowViewModel.IsClosed), names);
        Assert.Contains(nameof(ConnectionRowViewModel.IsTerminal), names);
        Assert.Contains(nameof(ConnectionRowViewModel.TimeLabel), names);
        Assert.Contains(nameof(ConnectionRowViewModel.TimeText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.ErrorText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.HasError), names);
        Assert.DoesNotContain(nameof(ConnectionRowViewModel.ProtocolText), names);
    }

    [Fact]
    public void StatsTicks_AndEquivalentRowCopies_DoNotChurnRows()
    {
        var loc = TestData.Loc("en-US");
        ClientSessionSnapshot initial = Snapshot(5, rows: [Row(2), Row(1)]);
        var session = new FakeSession(initial);
        using var vm = new ConnectionsViewModel(session, loc);
        ConnectionRowViewModel item2 = vm.ConnectionRows[0];
        var events = TrackCollection(vm.ConnectionRows);
        int itemChanges = 0;
        item2.PropertyChanged += (_, _) => itemChanges++;

        session.SetSnapshot(initial with
        {
            Revision = 6,
            ActiveConnections = 4,
            TotalConnections = 9,
            BytesUp = 2048,
            BytesDown = 4096,
            UpdatedAt = initial.UpdatedAt.AddSeconds(1),
        });

        Assert.Equal("4", vm.ActiveConnectionsText);
        Assert.Equal("9", vm.TotalConnectionsText);
        Assert.Equal("2.0 KB", vm.BytesUpText);
        Assert.Equal("4.0 KB", vm.BytesDownText);
        Assert.Empty(events);
        Assert.Equal(0, itemChanges);

        session.RaiseChanged();
        Assert.Empty(events);
        Assert.Equal(0, itemChanges);

        IReadOnlyList<ClientConnectionRow> copy = initial.ConnectionRows.ToArray();
        session.SetSnapshot(initial with
        {
            Revision = 7,
            ConnectionRows = copy,
            ActiveConnections = 5,
            BytesUp = 4096,
        });

        Assert.Equal("5", vm.ActiveConnectionsText);
        Assert.Equal("4.0 KB", vm.BytesUpText);
        Assert.Equal(new long[] { 2, 1 }, vm.ConnectionRows.Select(r => r.Id).ToArray());
        Assert.Same(item2, vm.ConnectionRows[0]);
        Assert.Empty(events);
        Assert.Equal(0, itemChanges);
    }

    [Fact]
    public void SnapshotCapEviction_RemovesOldestRows_AndKeepsSurvivors()
    {
        var loc = TestData.Loc("en-US");
        var session = new FakeSession(Snapshot(1, rows: [Row(3), Row(2), Row(1)]));
        using var vm = new ConnectionsViewModel(session, loc);
        ConnectionRowViewModel row3 = vm.ConnectionRows[0];
        ConnectionRowViewModel row2 = vm.ConnectionRows[1];
        ConnectionRowViewModel row1 = vm.ConnectionRows[2];
        var events = TrackCollection(vm.ConnectionRows);

        session.SetSnapshot(Snapshot(2, rows: [Row(4), Row(3), Row(2)]));

        Assert.Equal(new long[] { 4, 3, 2 }, vm.ConnectionRows.Select(r => r.Id).ToArray());
        Assert.Same(row3, vm.ConnectionRows[1]);
        Assert.Same(row2, vm.ConnectionRows[2]);
        Assert.DoesNotContain(row1, vm.ConnectionRows);
        Assert.Equal(2, events.Count);
        Assert.Equal(NotifyCollectionChangedAction.Remove, events[0].Action);
        Assert.Equal(2, events[0].OldStartingIndex);
        Assert.Equal(NotifyCollectionChangedAction.Add, events[1].Action);
        Assert.Equal(0, events[1].NewStartingIndex);
        Assert.DoesNotContain(events, e => e.Action == NotifyCollectionChangedAction.Reset);
    }

    [Fact]
    public void EmptyState_DistinguishesStoppedFromActiveWithNoRows()
    {
        var loc = TestData.Loc("en-US");
        var session = new FakeSession(Snapshot(1, state: ClientConnectionState.Disconnected, rows: []));
        using var vm = new ConnectionsViewModel(session, loc);

        Assert.False(vm.HasRows);
        Assert.True(vm.ShowEmptyState);
        Assert.True(vm.ShowStoppedEmptyState);
        Assert.False(vm.ShowNoRowsEmptyState);
        Assert.Equal(loc[LocKeys.ConnectionsEmptyTitle], vm.EmptyTitle);
        Assert.Equal(loc[LocKeys.ConnectionsEmptyBody], vm.EmptyBody);
        Assert.Equal(loc[LocKeys.ConnectionsEmptyHint], vm.EmptyHint);
        Assert.Equal(loc[LocKeys.ConnectionsSourceNote], vm.SourceNote);

        session.SetSnapshot(Snapshot(2, state: ClientConnectionState.Connecting, rows: []));
        Assert.True(vm.IsActive);
        Assert.True(vm.ShowEmptyState);
        Assert.False(vm.ShowStoppedEmptyState);
        Assert.True(vm.ShowNoRowsEmptyState);
        Assert.Equal(loc[LocKeys.ConnectionsNoRowsTitle], vm.EmptyTitle);
        Assert.Equal(loc[LocKeys.ConnectionsNoRowsBody], vm.EmptyBody);
        Assert.Equal(loc[LocKeys.ConnectionsNoRowsHint], vm.EmptyHint);

        session.SetSnapshot(Snapshot(3, state: ClientConnectionState.Connected, rows: [Row(1)]));
        Assert.True(vm.HasRows);
        Assert.False(vm.ShowEmptyState);
        Assert.False(vm.ShowStoppedEmptyState);
        Assert.False(vm.ShowNoRowsEmptyState);

        session.SetSnapshot(Snapshot(4, state: ClientConnectionState.Error, rows: [], errorMessage: "engine exited"));
        Assert.Empty(vm.ConnectionRows);
        Assert.True(vm.ShowEmptyState);
        Assert.True(vm.ShowStoppedEmptyState);
        Assert.False(vm.ShowNoRowsEmptyState);
        Assert.Equal(loc[LocKeys.ConnectionsEmptyTitle], vm.EmptyTitle);
        Assert.Equal("engine exited", session.Snapshot.ErrorMessage);

        session.SetSnapshot(Snapshot(5, state: ClientConnectionState.Connected, rows: [Row(2)]));
        Assert.Equal(2L, Assert.Single(vm.ConnectionRows).Id);
        session.SetSnapshot(Snapshot(6, state: ClientConnectionState.Disconnected, rows: []));
        Assert.Empty(vm.ConnectionRows);
        Assert.True(vm.ShowStoppedEmptyState);
        Assert.Equal(loc[LocKeys.ConnectionsEmptyTitle], vm.EmptyTitle);
    }

    [Fact]
    public void FailedRow_UsesBoundedSingleLineError_AndBlankErrorsAreEmpty()
    {
        var loc = TestData.Loc("en-US");
        string longError = "upstream reset\r\n\tby peer  " + new string('x', 400);
        ClientConnectionRow failed = Row(1, ClientConnectionRowState.Failed, protocol: ClientConnectionProtocol.HttpConnect, error: longError);
        ClientConnectionRow failedBlank = Row(2, ClientConnectionRowState.Failed, error: " \r\n\t ");
        using var vm = new ConnectionsViewModel(new FakeSession(Snapshot(1, rows: [failed, failedBlank])), loc);

        ConnectionRowViewModel first = vm.ConnectionRows[0];
        Assert.True(first.HasError);
        Assert.DoesNotContain("\r", first.ErrorText);
        Assert.DoesNotContain("\n", first.ErrorText);
        Assert.DoesNotContain("\t", first.ErrorText);
        Assert.StartsWith("upstream reset by peer ", first.ErrorText);
        Assert.Equal(256, first.ErrorText.Length);
        Assert.EndsWith("…", first.ErrorText);
        Assert.True(first.IsTerminal);
        Assert.False(first.IsOpen);

        ConnectionRowViewModel second = vm.ConnectionRows[1];
        Assert.False(second.HasError);
        Assert.Equal(string.Empty, second.ErrorText);
        Assert.Equal(loc[LocKeys.ConnectionsRowStateFailed], first.StateText);
    }

    [Fact]
    public void LanguageSwitch_RefreshesExistingRowsAndEmptyLabelsInPlace()
    {
        var loc = TestData.Loc();
        var rowSession = new FakeSession(Snapshot(1, state: ClientConnectionState.Connected, rows: [Row(2, ClientConnectionRowState.Rejected, ClientConnectionProtocol.Unknown, null, null, error: "blocked")]));
        var emptySession = new FakeSession(Snapshot(1, state: ClientConnectionState.Disconnected, rows: []));
        using var vm = new ConnectionsViewModel(rowSession, loc);
        using var emptyVm = new ConnectionsViewModel(emptySession, loc);
        ConnectionRowViewModel row = Assert.Single(vm.ConnectionRows);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ConnectionsTargetUnknown], row.TargetText);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ConnectionsEmptyTitle], emptyVm.EmptyTitle);
        var names = new List<string?>();
        row.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        loc.SetLanguage("en-US");

        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsTargetUnknown], row.TargetText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsProtocolUnknown], row.ProtocolText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsRowStateRejected], row.StateText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsTimeLabelEnded], row.TimeLabel);
        Assert.Same(row, Assert.Single(vm.ConnectionRows));
        Assert.Contains(nameof(ConnectionRowViewModel.TargetText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.ProtocolText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.StateText), names);
        Assert.Contains(nameof(ConnectionRowViewModel.TimeLabel), names);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsEmptyTitle], emptyVm.EmptyTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsEmptyBody], emptyVm.EmptyBody);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsEmptyHint], emptyVm.EmptyHint);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ConnectionsSourceNote], emptyVm.SourceNote);
    }

    [Fact]
    public void StaleRevision_DoesNotReplaceRows()
    {
        var loc = TestData.Loc("en-US");
        var session = new FakeSession(Snapshot(5, rows: [Row(2), Row(1)]));
        using var vm = new ConnectionsViewModel(session, loc);
        ConnectionRowViewModel row2 = vm.ConnectionRows[0];
        var events = TrackCollection(vm.ConnectionRows);

        session.SetSnapshot(Snapshot(2, state: ClientConnectionState.Disconnected, rows: []));

        Assert.Equal(new long[] { 2, 1 }, vm.ConnectionRows.Select(r => r.Id).ToArray());
        Assert.Same(row2, vm.ConnectionRows[0]);
        Assert.True(vm.HasRows);
        Assert.Empty(events);
    }

    [Theory]
    [InlineData(ClientConnectionProtocol.Unknown, LocKeys.ConnectionsProtocolUnknown)]
    [InlineData(ClientConnectionProtocol.Socks5, LocKeys.ConnectionsProtocolSocks5)]
    [InlineData(ClientConnectionProtocol.HttpConnect, LocKeys.ConnectionsProtocolHttpConnect)]
    [InlineData(ClientConnectionProtocol.HttpPlain, LocKeys.ConnectionsProtocolHttpPlain)]
    public void ProtocolKeys_MapEveryValue_WithParity(ClientConnectionProtocol protocol, string expectedKey)
    {
        Assert.Equal(expectedKey, DisplayText.ConnectionProtocolKey(protocol));
        Assert.False(string.IsNullOrWhiteSpace(LocalizationCatalog.ChineseSimplified[expectedKey]));
        Assert.False(string.IsNullOrWhiteSpace(LocalizationCatalog.English[expectedKey]));
    }

    [Theory]
    [InlineData(ClientConnectionRowState.Open, LocKeys.ConnectionsRowStateOpen)]
    [InlineData(ClientConnectionRowState.Closed, LocKeys.ConnectionsRowStateClosed)]
    [InlineData(ClientConnectionRowState.Failed, LocKeys.ConnectionsRowStateFailed)]
    [InlineData(ClientConnectionRowState.Rejected, LocKeys.ConnectionsRowStateRejected)]
    [InlineData((ClientConnectionRowState)99, LocKeys.ConnectionsRowStateUnknown)]
    public void RowStateKeys_MapEveryValue_WithParity(ClientConnectionRowState state, string expectedKey)
    {
        Assert.Equal(expectedKey, DisplayText.ConnectionRowStateKey(state));
        Assert.False(string.IsNullOrWhiteSpace(LocalizationCatalog.ChineseSimplified[expectedKey]));
        Assert.False(string.IsNullOrWhiteSpace(LocalizationCatalog.English[expectedKey]));
    }
}

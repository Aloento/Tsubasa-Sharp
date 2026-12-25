using System.Globalization;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class LogsTests
{
    private static (LogsViewModel Vm, FakeSession Session, LocalizationService Loc) Create()
    {
        var loc = TestData.Loc();
        var session = new FakeSession();
        return (new LogsViewModel(session, loc), session, loc);
    }

    private static ClientSessionLogEntry[] Sample() =>
    [
        TestData.Log(ClientSessionLogLevel.Debug, "dialing 127.0.0.1:443", 0),
        TestData.Log(ClientSessionLogLevel.Info, "SOCKS5 listening on 127.0.0.1:1080", 1),
        TestData.Log(ClientSessionLogLevel.Warning, "handshake retry #2", 2),
        TestData.Log(ClientSessionLogLevel.Error, "client disconnected: PeerReset", 3),
    ];

    [Fact]
    public void Empty_InitialState_IsLocalized()
    {
        (LogsViewModel vm, _, LocalizationService loc) = Create();
        Assert.True(vm.ShowEmpty);
        Assert.False(vm.ShowFilteredEmpty);
        Assert.False(vm.ShowLogList);
        Assert.Equal(loc.Format(LocKeys.LogsCount, 0, 0), vm.CountText);
        Assert.Equal(5, vm.LevelOptions.Count);
        Assert.Null(vm.SelectedLevelOption.Level);
        Assert.Equal(loc[LocKeys.LogsLevelAll], vm.SelectedLevelOption.Label);
        Assert.True(vm.AutoScroll);
        Assert.Empty(vm.FilteredLogs);
        Assert.False(vm.HasClearError);
    }

    [Fact]
    public void ExistingControllerLogs_AreLoadedOnConstruction()
    {
        var loc = TestData.Loc();
        var session = new FakeSession();
        session.ReplaceLogs(Sample(), raise: false);
        var vm = new LogsViewModel(session, loc);

        Assert.Equal(4, vm.TotalCount);
        Assert.Equal(4, vm.FilteredLogs.Count);
        Assert.True(vm.ShowLogList);
        Assert.False(vm.ShowEmpty);
        Assert.False(vm.ShowFilteredEmpty);
        Assert.Equal(loc.Format(LocKeys.LogsCount, 4, 4), vm.CountText);
        Assert.Equal("dialing 127.0.0.1:443", vm.FilteredLogs[0].Message);
        Assert.Equal(loc[LocKeys.LogsLevelWarning], vm.FilteredLogs[2].LevelText);
        Assert.Equal(ClientSessionLogLevel.Warning, vm.FilteredLogs[2].Level);
        Assert.Equal(DisplayFormat.LogTime(vm.FilteredLogs[2].Entry.Timestamp), vm.FilteredLogs[2].TimeText);
    }

    [Fact]
    public void LevelFilter_ShowsOnlyMatchingRowsAndUpdatesState()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        Assert.Equal(4, vm.FilteredLogs.Count);

        vm.SelectedLevelOption = vm.LevelOptions.Single(o => o.Level == ClientSessionLogLevel.Warning);

        LogRowViewModel row = Assert.Single(vm.FilteredLogs);
        Assert.Equal(ClientSessionLogLevel.Warning, row.Level);
        Assert.Equal("handshake retry #2", row.Message);
        Assert.Equal(loc.Format(LocKeys.LogsCount, 1, 4), vm.CountText);
        Assert.True(vm.ShowLogList);
        Assert.False(vm.ShowEmpty);

        vm.SelectedLevelOption = vm.LevelOptions.Single(o => o.Level == ClientSessionLogLevel.Error);
        Assert.Equal("client disconnected: PeerReset", Assert.Single(vm.FilteredLogs).Message);

        vm.SelectedLevelOption = vm.LevelOptions[0];
        Assert.Equal(4, vm.FilteredLogs.Count);
    }

    [Fact]
    public void TextSearch_IsCaseInsensitiveTrimmedAndCombinesWithLevel()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());

        vm.SearchText = "  SOCKS5  ";
        Assert.Equal("SOCKS5 listening on 127.0.0.1:1080", Assert.Single(vm.FilteredLogs).Message);
        Assert.Equal(1, vm.FilteredCount);
        Assert.Equal(4, vm.TotalCount);

        vm.SearchText = "peerreset";
        Assert.Equal("client disconnected: PeerReset", Assert.Single(vm.FilteredLogs).Message);

        vm.SelectedLevelOption = vm.LevelOptions.Single(o => o.Level == ClientSessionLogLevel.Info);
        Assert.Empty(vm.FilteredLogs);
        Assert.True(vm.ShowFilteredEmpty);
        Assert.False(vm.ShowEmpty);
        Assert.False(vm.ShowLogList);
        Assert.Equal(0, vm.FilteredCount);
        Assert.Equal(4, vm.TotalCount);

        vm.SelectedLevelOption = vm.LevelOptions[0];
        Assert.Single(vm.FilteredLogs);
        vm.SearchText = string.Empty;
        Assert.Equal(4, vm.FilteredLogs.Count);
    }

    [Fact]
    public void NewLogs_ArriveLiveAndKeepTheActiveFilter()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());
        vm.SelectedLevelOption = vm.LevelOptions.Single(o => o.Level == ClientSessionLogLevel.Error);
        vm.SearchText = "reset";
        Assert.Single(vm.FilteredLogs);

        session.AddLog(TestData.Log(ClientSessionLogLevel.Error, "PeerReset again", 4));
        Assert.Equal(2, vm.FilteredLogs.Count);
        Assert.Equal(5, vm.TotalCount);
        Assert.Equal("PeerReset again", vm.FilteredLogs[^1].Message);

        session.AddLog(TestData.Log(ClientSessionLogLevel.Info, "another reset info", 5));
        Assert.Equal(2, vm.FilteredLogs.Count);
        Assert.Equal(6, vm.TotalCount);
    }

    [Fact]
    public void StatsOnlyChange_DoesNotRebuildRows()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());
        LogRowViewModel first = vm.FilteredLogs[0];
        int changes = 0;
        vm.PropertyChanged += (_, _) => changes++;

        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected, activeConnections: 99));

        Assert.Same(first, vm.FilteredLogs[0]);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Clear_ClearsControllerLogsAndShowsEmptyState()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        vm.SelectedLevelOption = vm.LevelOptions.Single(o => o.Level == ClientSessionLogLevel.Error);
        vm.SearchText = "reset";

        vm.Clear();

        Assert.Equal(1, session.ClearCalls);
        Assert.Empty(vm.FilteredLogs);
        Assert.True(vm.ShowEmpty);
        Assert.False(vm.ShowFilteredEmpty);
        Assert.False(vm.ShowLogList);
        Assert.False(vm.HasClearError);
        Assert.Equal(loc.Format(LocKeys.LogsCount, 0, 0), vm.CountText);
        // Filters stay in place after clearing.
        Assert.Equal(ClientSessionLogLevel.Error, vm.SelectedLevelOption.Level);
        Assert.Equal("reset", vm.SearchText);
    }

    [Fact]
    public void Clear_Failure_IsShownAsLocalizedError()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        session.OnClear = () => throw new IOException("buffer locked");

        vm.Clear();

        Assert.True(vm.HasClearError);
        Assert.Equal(loc[LocKeys.LogsClearError], vm.ClearErrorText);
        Assert.Equal(4, vm.FilteredLogs.Count);
        Assert.False(vm.ShowEmpty);
    }

    [Fact]
    public void AutoScrollToggle_IsIndependentOfFiltering()
    {
        (LogsViewModel vm, _, _) = Create();
        var props = new List<string?>();
        vm.PropertyChanged += (_, e) => props.Add(e.PropertyName);
        vm.AutoScroll = false;
        Assert.False(vm.AutoScroll);
        Assert.Contains(nameof(LogsViewModel.AutoScroll), props);
        vm.AutoScroll = false;
        Assert.Single(props);
        vm.AutoScroll = true;
        Assert.True(vm.AutoScroll);
    }

    [Fact]
    public void LanguageSwitch_RefreshesOptionsRowsAndCounts()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        Assert.Equal(loc[LocKeys.LogsLevelAll], vm.LevelOptions[0].Label);
        Assert.Equal(loc[LocKeys.LogsLevelWarning], vm.FilteredLogs[2].LevelText);

        loc.SetLanguage("en-US");

        Assert.Equal(LocalizationCatalog.English[LocKeys.LogsLevelAll], vm.LevelOptions[0].Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.LogsLevelWarning], vm.LevelOptions[3].Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.LogsLevelWarning], vm.FilteredLogs[2].LevelText);
        Assert.Equal(loc.Format(LocKeys.LogsCount, 4, 4), vm.CountText);
    }

    [Fact]
    public void Dispose_StopsListeningToSession()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        vm.Dispose();
        session.ReplaceLogs(Sample());
        Assert.Empty(vm.FilteredLogs);
        Assert.True(vm.ShowEmpty);
    }

    [Fact]
    public void CopyText_ExportsOnlyVisibleRowsWithInvariantTimestampAndLevel()
    {
        (LogsViewModel vm, FakeSession session, _) = Create();
        session.ReplaceLogs(Sample());
        vm.SelectedLevelOption = vm.LevelOptions.Single(o => o.Level == ClientSessionLogLevel.Warning);
        vm.SearchText = "retry";

        LogRowViewModel row = Assert.Single(vm.FilteredLogs);
        string expected = row.Entry.Timestamp.ToString("O", CultureInfo.InvariantCulture)
            + " [WARN] handshake retry #2" + Environment.NewLine;
        Assert.Equal(expected, vm.BuildCopyText());

        vm.SearchText = "no-match";
        Assert.Empty(vm.FilteredLogs);
        Assert.Equal(string.Empty, vm.BuildCopyText());
    }

    [Fact]
    public void CopyFeedback_IsLocalizedByLanguageAndFailureReplacesSuccess()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        Assert.False(vm.HasCopyFeedback);
        Assert.Equal(string.Empty, vm.CopyFeedback);

        vm.ReportCopyResult(copied: true, count: 2);
        Assert.True(vm.HasCopyFeedback);
        Assert.Equal(loc.Format(LocKeys.LogsCopySuccess, 2), vm.CopyFeedback);

        loc.SetLanguage("en-US");
        Assert.Equal("Copied log rows: 2.", vm.CopyFeedback);

        vm.ReportCopyResult(copied: false, count: 2);
        Assert.True(vm.HasCopyFeedback);
        Assert.Equal(loc[LocKeys.LogsCopyFailure], vm.CopyFeedback);

        vm.ClearCopyFeedback();
        Assert.False(vm.HasCopyFeedback);
        Assert.Equal(string.Empty, vm.CopyFeedback);
    }

    [Fact]
    public void ExportFeedback_IsLocalizedByLanguageAndFailureReplacesSuccess()
    {
        (LogsViewModel vm, FakeSession session, LocalizationService loc) = Create();
        session.ReplaceLogs(Sample());
        Assert.False(vm.HasExportFeedback);
        Assert.Equal(string.Empty, vm.ExportFeedback);

        vm.ReportExportResult(saved: true, count: 3);
        Assert.True(vm.HasExportFeedback);
        Assert.Equal(loc.Format(LocKeys.LogsExportSuccess, 3), vm.ExportFeedback);
        Assert.DoesNotContain("handshake", vm.ExportFeedback, StringComparison.OrdinalIgnoreCase);

        loc.SetLanguage("en-US");
        Assert.Equal("Saved 3 log rows.", vm.ExportFeedback);

        vm.ReportExportResult(saved: false, count: 3);
        Assert.True(vm.HasExportFeedback);
        Assert.Equal(loc[LocKeys.LogsExportFailure], vm.ExportFeedback);

        vm.ClearExportFeedback();
        Assert.False(vm.HasExportFeedback);
        Assert.Equal(string.Empty, vm.ExportFeedback);
    }

    [Fact]
    public void ExportFileName_UsesPortableInvariantTimestamp()
    {
        var timestamp = new DateTimeOffset(2026, 12, 25, 22, 7, 9, TimeSpan.FromHours(8));

        Assert.Equal("tsubasa-sharp-logs-20261225-220709.txt", LogsViewModel.BuildExportFileName(timestamp));
        Assert.Equal("tsubasa-sharp-logs-20261225-000000.txt", LogsViewModel.BuildExportFileName(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero)));
    }
}

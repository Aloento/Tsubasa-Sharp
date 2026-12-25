using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class UpdateSettingsTests
{
    private static SettingsViewModel Create(FakeUpdateService? updateService, LocalizationService loc) =>
        new(loc, new InMemoryPreferences(), null, new FakeSession(),
            new AppInfo("0.1.0", ".NET 11", "Avalonia", "Windows"), updateService: updateService);

    private static UpdateCheckInfo CheckResult(
        UpdateUiCheckStatus status,
        string current = "0.1.0",
        string? latest = "1.0.0",
        UpdateServiceError error = UpdateServiceError.None) => new()
        {
            Status = status,
            CurrentVersion = current,
            LatestVersion = latest,
            Error = error,
        };

    private static UpdateStageInfo StageResult(
        UpdateUiStageStatus status,
        string current = "0.1.0",
        string? latest = "1.0.0",
        UpdateServiceError error = UpdateServiceError.None,
        string? stagedPath = null) => new()
        {
            Status = status,
            CurrentVersion = current,
            LatestVersion = latest,
            Error = error,
            StagedPath = stagedPath,
        };

    [Fact]
    public async Task WithoutService_CardIsUnavailable_AndActionsAreInert()
    {
        LocalizationService loc = TestData.Loc("en-US");
        using SettingsViewModel vm = Create(null, loc);

        Assert.False(vm.HasUpdateService);
        Assert.Equal(UpdateUiStatus.Idle, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusIdle], vm.UpdateStatusTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateDetailIdle], vm.UpdateStatusDetail);
        Assert.True(vm.HasUpdateDetail);
        Assert.False(vm.HasUpdateError);
        Assert.False(vm.HasUpdateLatestVersion);
        Assert.Equal("0.1.0", vm.UpdateCurrentVersionText);
        Assert.False(vm.IsUpdateBusy);
        Assert.False(vm.CanCheckForUpdates);
        Assert.False(vm.CanDownloadUpdate);
        Assert.False(vm.CanCancelUpdate);
        Assert.False(vm.CanOpenUpdateFolder);
        Assert.False(vm.ShowDownloadUpdate);
        Assert.False(vm.HasUpdateStagedPath);
        Assert.Equal(string.Empty, vm.UpdateStagedPath);
        Assert.False(vm.HasUpdateFolderOpenError);
        Assert.Equal(string.Empty, vm.UpdateFolderOpenErrorText);
        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.DownloadUpdateCommand.CanExecute(null));
        Assert.False(vm.CancelUpdateCommand.CanExecute(null));
        Assert.False(vm.OpenUpdateFolderCommand.CanExecute(null));

        await vm.CheckForUpdatesAsync();
        await vm.DownloadUpdateAsync();
        vm.CancelUpdate();
        vm.OpenUpdateFolder();

        Assert.Equal(UpdateUiStatus.Idle, vm.UpdateStatus);
    }

    [Fact]
    public async Task WithService_StartupAndInitialize_DoNotContactNetwork()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService();
        using SettingsViewModel vm = Create(update, loc);

        Assert.True(vm.HasUpdateService);
        Assert.True(vm.CanCheckForUpdates);
        Assert.True(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.CanDownloadUpdate);
        Assert.Equal(0, update.CheckCalls);
        Assert.Equal(0, update.StageCalls);

        await vm.InitializeAsync();

        Assert.Equal(0, update.CheckCalls);
        Assert.Equal(0, update.StageCalls);
        Assert.Equal(UpdateUiStatus.Idle, vm.UpdateStatus);
        Assert.False(vm.HasUpdateLatestVersion);
    }

    [Fact]
    public async Task Check_UpToDate_ShowsVerifiedVersions_AndOffersNoDownload()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.UpToDate, "1.8.0", "1.8.0")),
        };
        using SettingsViewModel vm = Create(update, loc);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.CheckForUpdatesAsync();

        Assert.Equal(1, update.CheckCalls);
        Assert.Equal(0, update.StageCalls);
        Assert.Equal(UpdateUiStatus.UpToDate, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusUpToDate], vm.UpdateStatusTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateDetailUpToDate], vm.UpdateStatusDetail);
        Assert.Equal("1.8.0", vm.UpdateCurrentVersionText);
        Assert.Equal("1.8.0", vm.UpdateLatestVersionText);
        Assert.True(vm.HasUpdateLatestVersion);
        Assert.False(vm.HasUpdateError);
        Assert.False(vm.IsUpdateBusy);
        Assert.False(vm.ShowDownloadUpdate);
        Assert.False(vm.CanDownloadUpdate);
        Assert.True(vm.CanCheckForUpdates);
        Assert.True(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.DownloadUpdateCommand.CanExecute(null));
        Assert.Contains(nameof(SettingsViewModel.UpdateStatus), changed);
        Assert.Contains(nameof(SettingsViewModel.UpdateLatestVersionText), changed);
    }

    [Fact]
    public async Task Check_Available_ThenDownloadReportsProgress_AndOnlyStages()
    {
        LocalizationService loc = TestData.Loc("en-US");
        const string stagedPath = "C:\\staging\\example\\tsubasa-2.0.0.zip";
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        using SettingsViewModel vm = Create(update, loc);

        await vm.CheckForUpdatesAsync();

        Assert.Equal(UpdateUiStatus.Available, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusAvailable], vm.UpdateStatusTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateDetailAvailable], vm.UpdateStatusDetail);
        Assert.True(vm.ShowDownloadUpdate);
        Assert.True(vm.CanDownloadUpdate);
        Assert.True(vm.DownloadUpdateCommand.CanExecute(null));
        Assert.Equal("1.4.0", vm.UpdateCurrentVersionText);
        Assert.Equal("2.0.0", vm.UpdateLatestVersionText);
        Assert.Equal(0, vm.UpdateDownloadPercent);

        string? titleDuring = null;
        int percentDuring = -1;
        bool busyDuring = false;
        bool canCheckDuring = true;
        bool canDownloadDuring = true;
        bool canCancelDuring = false;
        bool showDownloadDuring = false;
        var changed = new List<string?>();
        update.OnStage = (progress, _) =>
        {
            progress!.Report(new UpdateDownloadProgressInfo(5, 10));
            titleDuring = vm.UpdateStatusTitle;
            percentDuring = vm.UpdateDownloadPercent;
            busyDuring = vm.IsUpdateBusy;
            canCheckDuring = vm.CanCheckForUpdates;
            canDownloadDuring = vm.CanDownloadUpdate;
            canCancelDuring = vm.CanCancelUpdate;
            showDownloadDuring = vm.ShowDownloadUpdate;
            return Task.FromResult(StageResult(UpdateUiStageStatus.Staged, "1.4.0", "2.0.0", stagedPath: stagedPath));
        };
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.DownloadUpdateAsync();

        Assert.Equal(1, update.StageCalls);
        Assert.Equal(loc.Format(LocKeys.SettingsUpdateStatusDownloading, 50), titleDuring);
        Assert.Contains("50%", titleDuring);
        Assert.Equal(50, percentDuring);
        Assert.True(busyDuring);
        Assert.False(canCheckDuring);
        Assert.False(canDownloadDuring);
        Assert.True(canCancelDuring);
        Assert.True(showDownloadDuring);
        Assert.Contains(nameof(SettingsViewModel.UpdateDownloadPercent), changed);
        Assert.Contains(nameof(SettingsViewModel.UpdateStatusTitle), changed);

        Assert.Equal(UpdateUiStatus.Staged, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusStaged], vm.UpdateStatusTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateDetailStaged], vm.UpdateStatusDetail);
        Assert.Equal(100, vm.UpdateDownloadPercent);
        Assert.Equal("2.0.0", vm.UpdateLatestVersionText);
        Assert.False(vm.IsUpdateBusy);
        Assert.False(vm.IsUpdateDownloading);
        Assert.False(vm.IsUpdateChecking);
        Assert.False(vm.ShowDownloadUpdate);
        Assert.False(vm.CanDownloadUpdate);
        Assert.False(vm.CanCancelUpdate);
        Assert.True(vm.CanCheckForUpdates);
        Assert.False(vm.HasUpdateError);
        Assert.Contains("manual", vm.UpdateStatusTitle, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.HasUpdateStagedPath);
        Assert.Equal(stagedPath, vm.UpdateStagedPath);
        Assert.True(vm.CanOpenUpdateFolder);
        Assert.True(vm.OpenUpdateFolderCommand.CanExecute(null));
        Assert.False(vm.HasUpdateFolderOpenError);
        Assert.Equal(string.Empty, vm.UpdateFolderOpenErrorText);
        Assert.Equal(0, update.OpenFolderCalls);
        Assert.Contains("archive is ready", vm.UpdateStatusDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Check_NoReleaseForPlatform_IsHonest_AndDoesNotOfferDownload()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.NoReleaseForPlatform, "1.4.0", "2.0.0")),
        };
        using SettingsViewModel vm = Create(update, loc);

        await vm.CheckForUpdatesAsync();

        Assert.Equal(UpdateUiStatus.NoReleaseForPlatform, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusNoRelease], vm.UpdateStatusTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateDetailNoRelease], vm.UpdateStatusDetail);
        Assert.Equal("2.0.0", vm.UpdateLatestVersionText);
        Assert.False(vm.ShowDownloadUpdate);
        Assert.False(vm.CanDownloadUpdate);
        Assert.Equal(0, update.StageCalls);
    }

    [Fact]
    public async Task Errors_UseFixedLocalizedText_ForEveryCategory_AndFollowLanguageSwitch()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService();
        using SettingsViewModel vm = Create(update, loc);

        foreach (UpdateServiceError error in Enum.GetValues<UpdateServiceError>())
        {
            UpdateServiceError expected = error == UpdateServiceError.None ? UpdateServiceError.Unexpected : error;
            update.OnCheck = _ => Task.FromResult(CheckResult(
                UpdateUiCheckStatus.Error, "1.4.0", "2.0.0", error));

            await vm.CheckForUpdatesAsync();

            string key = ExpectedErrorKey(expected);
            Assert.Equal(UpdateUiStatus.Error, vm.UpdateStatus);
            Assert.True(vm.HasUpdateError);
            Assert.False(vm.HasUpdateDetail);
            Assert.Equal(string.Empty, vm.UpdateStatusDetail);
            Assert.Equal(string.Empty, vm.UpdateLatestVersionText);
            Assert.False(vm.HasUpdateLatestVersion);
            Assert.Equal("1.4.0", vm.UpdateCurrentVersionText);
            Assert.Equal(LocalizationCatalog.English[key], vm.UpdateErrorText);
            Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusError], vm.UpdateStatusTitle);
            Assert.False(vm.IsUpdateBusy);
            Assert.False(vm.CanDownloadUpdate);
            Assert.False(vm.ShowDownloadUpdate);

            loc.SetLanguage("zh-Hans");
            Assert.Equal(LocalizationCatalog.ChineseSimplified[key], vm.UpdateErrorText);
            Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsUpdateStatusError], vm.UpdateStatusTitle);
            loc.SetLanguage("en-US");
        }

        update.OnCheck = _ => Task.FromResult(CheckResult(
            UpdateUiCheckStatus.Error, "1.4.0", latest: null, (UpdateServiceError)999));
        await vm.CheckForUpdatesAsync();
        Assert.Equal(UpdateUiStatus.Error, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateErrorUnexpected], vm.UpdateErrorText);
    }

    [Fact]
    public async Task UnexpectedException_IsSanitized_AndNeverRendered()
    {
        LocalizationService loc = TestData.Loc("en-US");
        const string marker = "not-for-display-exception-marker";
        const string examplePath = "/home/example-owner/private-update";
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromException<UpdateCheckInfo>(
                new InvalidOperationException(marker + " " + examplePath + " <b>raw-html</b>")),
        };
        using SettingsViewModel vm = Create(update, loc);

        await vm.CheckForUpdatesAsync();

        Assert.Equal(UpdateUiStatus.Error, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateErrorUnexpected], vm.UpdateErrorText);
        string[] displayed = [vm.UpdateStatusTitle, vm.UpdateStatusDetail, vm.UpdateErrorText, vm.UpdateCurrentVersionText, vm.UpdateLatestVersionText];
        foreach (string text in displayed)
        {
            Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
            Assert.DoesNotContain(examplePath, text, StringComparison.Ordinal);
            Assert.DoesNotContain("raw-html", text, StringComparison.Ordinal);
        }

        Assert.False(vm.IsUpdateBusy);
        Assert.True(vm.CanCheckForUpdates);
    }

    [Fact]
    public async Task DownloadRejected_ShowsLocalizedDownloadError_AndClearsOffer()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
            OnStage = (_, _) => Task.FromResult(StageResult(
                UpdateUiStageStatus.Error, "1.4.0", error: UpdateServiceError.DownloadRejected)),
        };
        using SettingsViewModel vm = Create(update, loc);
        await vm.CheckForUpdatesAsync();

        await vm.DownloadUpdateAsync();

        Assert.Equal(UpdateUiStatus.Error, vm.UpdateStatus);
        Assert.True(vm.HasUpdateError);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateErrorDownloadRejected], vm.UpdateErrorText);
        Assert.False(vm.HasUpdateDetail);
        Assert.False(vm.HasUpdateLatestVersion);
        Assert.False(vm.IsUpdateBusy);
        Assert.False(vm.ShowDownloadUpdate);
        Assert.Equal(1, update.StageCalls);
    }

    [Fact]
    public async Task Busy_DisablesCommands_AndIgnoresReentrantActions()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var checkGate = new TaskCompletionSource<UpdateCheckInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = new FakeUpdateService { OnCheck = _ => checkGate.Task };
        using SettingsViewModel vm = Create(update, loc);

        Task checkTask = vm.CheckForUpdatesAsync();

        Assert.True(vm.IsUpdateBusy);
        Assert.True(vm.IsUpdateChecking);
        Assert.False(vm.IsUpdateDownloading);
        Assert.Equal(UpdateUiStatus.Checking, vm.UpdateStatus);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusChecking], vm.UpdateStatusTitle);
        Assert.False(vm.HasUpdateDetail);
        Assert.False(vm.CanCheckForUpdates);
        Assert.False(vm.CanDownloadUpdate);
        Assert.True(vm.CanCancelUpdate);
        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.DownloadUpdateCommand.CanExecute(null));
        Assert.True(vm.CancelUpdateCommand.CanExecute(null));

        await vm.CheckForUpdatesAsync();
        await vm.DownloadUpdateAsync();
        Assert.Equal(1, update.CheckCalls);
        Assert.Equal(0, update.StageCalls);

        checkGate.SetResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0"));
        await checkTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(UpdateUiStatus.Available, vm.UpdateStatus);
        Assert.True(vm.CanDownloadUpdate);
        Assert.True(vm.CanCheckForUpdates);

        var stageGate = new TaskCompletionSource<UpdateStageInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        update.OnStage = (_, _) => stageGate.Task;
        Task downloadTask = vm.DownloadUpdateAsync();

        Assert.True(vm.IsUpdateBusy);
        Assert.True(vm.IsUpdateDownloading);
        Assert.False(vm.IsUpdateChecking);
        Assert.False(vm.CanCheckForUpdates);
        Assert.False(vm.CanDownloadUpdate);
        Assert.True(vm.CanCancelUpdate);
        Assert.True(vm.ShowDownloadUpdate);
        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.False(vm.DownloadUpdateCommand.CanExecute(null));
        Assert.True(vm.CancelUpdateCommand.CanExecute(null));

        await vm.CheckForUpdatesAsync();
        await vm.DownloadUpdateAsync();
        Assert.Equal(1, update.CheckCalls);
        Assert.Equal(1, update.StageCalls);

        stageGate.SetResult(StageResult(UpdateUiStageStatus.Staged, "1.4.0", "2.0.0"));
        await downloadTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(UpdateUiStatus.Staged, vm.UpdateStatus);
        Assert.False(vm.IsUpdateBusy);
        Assert.True(vm.CanCheckForUpdates);
    }

    [Fact]
    public async Task CancelDuringCheck_ReturnsToIdle_AndCancelsServiceToken()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                return CheckResult(UpdateUiCheckStatus.UpToDate);
            },
        };
        using SettingsViewModel vm = Create(update, loc);

        Task checkTask = vm.CheckForUpdatesAsync();
        Assert.True(vm.IsUpdateBusy);
        Assert.False(update.LastCheckToken.IsCancellationRequested);

        vm.CancelUpdate();
        await checkTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(update.LastCheckToken.IsCancellationRequested);
        Assert.Equal(UpdateUiStatus.Idle, vm.UpdateStatus);
        Assert.False(vm.IsUpdateBusy);
        Assert.False(vm.HasUpdateError);
        Assert.False(vm.HasUpdateLatestVersion);
        Assert.Equal(0, vm.UpdateDownloadPercent);
        Assert.True(vm.CanCheckForUpdates);
        Assert.False(vm.CanCancelUpdate);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateStatusIdle], vm.UpdateStatusTitle);
    }

    [Fact]
    public async Task CancelDuringDownload_RestoresAvailable_AndCancelsServiceToken()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        using SettingsViewModel vm = Create(update, loc);
        await vm.CheckForUpdatesAsync();

        update.OnStage = async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return StageResult(UpdateUiStageStatus.Staged);
        };
        Task downloadTask = vm.DownloadUpdateAsync();
        Assert.True(vm.IsUpdateBusy);

        vm.CancelUpdate();
        await downloadTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(update.LastStageToken.IsCancellationRequested);
        Assert.Equal(UpdateUiStatus.Available, vm.UpdateStatus);
        Assert.False(vm.IsUpdateBusy);
        Assert.False(vm.HasUpdateError);
        Assert.Equal("2.0.0", vm.UpdateLatestVersionText);
        Assert.True(vm.HasUpdateLatestVersion);
        Assert.Equal(0, vm.UpdateDownloadPercent);
        Assert.True(vm.CanDownloadUpdate);
        Assert.True(vm.ShowDownloadUpdate);
        Assert.True(vm.CanCheckForUpdates);

        update.OnStage = (_, _) => Task.FromResult(StageResult(
            UpdateUiStageStatus.Error, "1.4.0", "2.0.0", UpdateServiceError.Cancelled));
        await vm.DownloadUpdateAsync();
        Assert.Equal(UpdateUiStatus.Available, vm.UpdateStatus);
        Assert.False(vm.HasUpdateError);
        Assert.True(vm.CanDownloadUpdate);
        Assert.True(vm.ShowDownloadUpdate);
    }

    [Fact]
    public async Task DisposeDuringDownload_CancelsToken_DisposesService_AndIgnoresLateCompletion()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        SettingsViewModel vm = Create(update, loc);
        await vm.CheckForUpdatesAsync();

        update.OnStage = async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return StageResult(UpdateUiStageStatus.Staged);
        };
        Task downloadTask = vm.DownloadUpdateAsync();
        Assert.True(vm.IsUpdateBusy);
        Assert.False(update.LastStageToken.IsCancellationRequested);

        vm.Dispose();

        Assert.Equal(1, update.DisposeCalls);
        Assert.True(update.LastStageToken.IsCancellationRequested);
        await downloadTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(vm.IsUpdateBusy);
        Assert.False(vm.CanCheckForUpdates);
        Assert.False(vm.CanDownloadUpdate);
        Assert.False(vm.CanCancelUpdate);
        Assert.False(vm.CheckForUpdatesCommand.CanExecute(null));
        Assert.NotEqual(UpdateUiStatus.Staged, vm.UpdateStatus);

        await vm.CheckForUpdatesAsync();
        await vm.DownloadUpdateAsync();
        Assert.Equal(1, update.CheckCalls);
        Assert.Equal(1, update.StageCalls);

        vm.Dispose();
        Assert.Equal(1, update.DisposeCalls);
    }

    [Fact]
    public async Task StagedPath_OpenFolder_UsesExactPath_AndFailureIsLocalizedWithoutLeakingIt()
    {
        LocalizationService loc = TestData.Loc("en-US");
        const string stagedPath = "C:\\staging\\example\\tsubasa-2.0.0.zip";
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        update.OnStage = (_, _) => Task.FromResult(
            StageResult(UpdateUiStageStatus.Staged, "1.4.0", "2.0.0", stagedPath: stagedPath));
        using SettingsViewModel vm = Create(update, loc);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        await vm.CheckForUpdatesAsync();
        Assert.False(vm.HasUpdateStagedPath);
        Assert.Equal(string.Empty, vm.UpdateStagedPath);
        Assert.False(vm.CanOpenUpdateFolder);
        vm.OpenUpdateFolder();
        Assert.Equal(0, update.OpenFolderCalls);

        await vm.DownloadUpdateAsync();
        Assert.Equal(UpdateUiStatus.Staged, vm.UpdateStatus);
        Assert.True(vm.HasUpdateStagedPath);
        Assert.Equal(stagedPath, vm.UpdateStagedPath);
        Assert.True(vm.CanOpenUpdateFolder);
        Assert.True(vm.OpenUpdateFolderCommand.CanExecute(null));

        update.OnOpenFolder = _ => false;
        vm.OpenUpdateFolderCommand.Execute(null);
        Assert.Equal(1, update.OpenFolderCalls);
        Assert.Equal(stagedPath, update.LastOpenFolderPath);
        Assert.Equal(UpdateUiStatus.Staged, vm.UpdateStatus);
        Assert.True(vm.HasUpdateStagedPath);
        Assert.Equal(stagedPath, vm.UpdateStagedPath);
        Assert.True(vm.HasUpdateFolderOpenError);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsUpdateFolderOpenError], vm.UpdateFolderOpenErrorText);
        Assert.DoesNotContain(stagedPath, vm.UpdateFolderOpenErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain("example", vm.UpdateFolderOpenErrorText, StringComparison.Ordinal);
        Assert.False(vm.HasUpdateError);
        Assert.True(vm.CanCheckForUpdates);
        Assert.Contains(nameof(SettingsViewModel.HasUpdateFolderOpenError), changed);
        Assert.Contains(nameof(SettingsViewModel.UpdateFolderOpenErrorText), changed);
        Assert.Contains(nameof(SettingsViewModel.UpdateStagedPath), changed);

        loc.SetLanguage("zh-Hans");
        Assert.True(vm.HasUpdateFolderOpenError);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsUpdateFolderOpenError], vm.UpdateFolderOpenErrorText);
        Assert.Equal(stagedPath, vm.UpdateStagedPath);

        update.OnOpenFolder = _ => throw new InvalidOperationException("launcher-detail " + stagedPath);
        vm.OpenUpdateFolder();
        Assert.Equal(2, update.OpenFolderCalls);
        Assert.True(vm.HasUpdateFolderOpenError);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsUpdateFolderOpenError], vm.UpdateFolderOpenErrorText);
        Assert.DoesNotContain("launcher-detail", vm.UpdateFolderOpenErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain(stagedPath, vm.UpdateFolderOpenErrorText, StringComparison.Ordinal);

        update.OnOpenFolder = _ => true;
        vm.OpenUpdateFolder();
        Assert.Equal(3, update.OpenFolderCalls);
        Assert.False(vm.HasUpdateFolderOpenError);
        Assert.Equal(string.Empty, vm.UpdateFolderOpenErrorText);
        Assert.Equal(UpdateUiStatus.Staged, vm.UpdateStatus);
        Assert.True(vm.HasUpdateStagedPath);
    }

    [Fact]
    public async Task StagedPath_ClearsWhenANewCheckStarts_AndOnErrorCancelDispose()
    {
        LocalizationService loc = TestData.Loc("en-US");
        const string stagedPath = "C:\\staging\\example\\tsubasa-2.0.0.zip";
        var update = new FakeUpdateService();
        update.OnStage = (_, _) => Task.FromResult(
            StageResult(UpdateUiStageStatus.Staged, "1.4.0", "2.0.0", stagedPath: stagedPath));
        using SettingsViewModel vm = Create(update, loc);

        async Task StageAsync()
        {
            update.OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0"));
            await vm.CheckForUpdatesAsync();
            await vm.DownloadUpdateAsync();
            Assert.True(vm.HasUpdateStagedPath);
        }

        await StageAsync();
        update.OnOpenFolder = _ => false;
        vm.OpenUpdateFolder();
        Assert.True(vm.HasUpdateFolderOpenError);
        int openFolderCalls = update.OpenFolderCalls;
        var checkGate = new TaskCompletionSource<UpdateCheckInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        update.OnCheck = _ => checkGate.Task;
        Task checkTask = vm.CheckForUpdatesAsync();
        Assert.False(vm.HasUpdateStagedPath);
        Assert.False(vm.HasUpdateFolderOpenError);
        Assert.Equal(string.Empty, vm.UpdateFolderOpenErrorText);
        Assert.Equal(string.Empty, vm.UpdateStagedPath);
        Assert.False(vm.CanOpenUpdateFolder);
        Assert.False(vm.OpenUpdateFolderCommand.CanExecute(null));
        vm.OpenUpdateFolder();
        Assert.Equal(openFolderCalls, update.OpenFolderCalls);
        checkGate.SetResult(CheckResult(
            UpdateUiCheckStatus.Error, "1.4.0", latest: null, error: UpdateServiceError.NetworkError));
        await checkTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(UpdateUiStatus.Error, vm.UpdateStatus);
        Assert.False(vm.HasUpdateStagedPath);
        Assert.False(vm.HasUpdateFolderOpenError);

        await StageAsync();
        update.OnCheck = async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return CheckResult(UpdateUiCheckStatus.UpToDate);
        };
        Task cancelCheck = vm.CheckForUpdatesAsync();
        Assert.False(vm.HasUpdateStagedPath);
        vm.CancelUpdate();
        await cancelCheck.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(UpdateUiStatus.Idle, vm.UpdateStatus);
        Assert.False(vm.HasUpdateStagedPath);
        Assert.False(vm.CanOpenUpdateFolder);

        await StageAsync();
        Assert.True(vm.CanOpenUpdateFolder);
        update.OnOpenFolder = _ => false;
        vm.OpenUpdateFolder();
        Assert.True(vm.HasUpdateFolderOpenError);
        openFolderCalls = update.OpenFolderCalls;
        vm.Dispose();
        Assert.Equal(string.Empty, vm.UpdateStagedPath);
        Assert.False(vm.HasUpdateStagedPath);
        Assert.False(vm.HasUpdateFolderOpenError);
        Assert.Equal(string.Empty, vm.UpdateFolderOpenErrorText);
        Assert.False(vm.CanOpenUpdateFolder);
        Assert.False(vm.OpenUpdateFolderCommand.CanExecute(null));
        vm.OpenUpdateFolder();
        Assert.Equal(openFolderCalls, update.OpenFolderCalls);
        Assert.Equal(1, update.DisposeCalls);
    }

    [Theory]
    [InlineData(UpdateUiCheckStatus.UpToDate)]
    [InlineData(UpdateUiCheckStatus.NoReleaseForPlatform)]
    public async Task CheckResult_WithNullLatest_ClearsStaleVersion(UpdateUiCheckStatus nextStatus)
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        using SettingsViewModel vm = Create(update, loc);
        await vm.CheckForUpdatesAsync();
        Assert.Equal("2.0.0", vm.UpdateLatestVersionText);
        Assert.True(vm.HasUpdateLatestVersion);

        update.OnCheck = _ => Task.FromResult(CheckResult(nextStatus, "1.4.0", latest: null));
        await vm.CheckForUpdatesAsync();

        Assert.Equal(
            nextStatus == UpdateUiCheckStatus.UpToDate ? UpdateUiStatus.UpToDate : UpdateUiStatus.NoReleaseForPlatform,
            vm.UpdateStatus);
        Assert.Equal(string.Empty, vm.UpdateLatestVersionText);
        Assert.False(vm.HasUpdateLatestVersion);
        Assert.False(vm.ShowDownloadUpdate);
        Assert.False(vm.CanDownloadUpdate);
    }

    [Theory]
    [InlineData(UpdateUiStageStatus.UpToDate)]
    [InlineData(UpdateUiStageStatus.NoReleaseForPlatform)]
    public async Task StageResult_WithNullLatest_ClearsStaleVersion(UpdateUiStageStatus nextStatus)
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        update.OnStage = (_, _) => Task.FromResult(
            StageResult(nextStatus, "1.4.0", latest: null, stagedPath: "C:\\staging\\example\\stale.zip"));
        using SettingsViewModel vm = Create(update, loc);
        await vm.CheckForUpdatesAsync();
        Assert.Equal("2.0.0", vm.UpdateLatestVersionText);

        await vm.DownloadUpdateAsync();

        Assert.Equal(
            nextStatus == UpdateUiStageStatus.UpToDate ? UpdateUiStatus.UpToDate : UpdateUiStatus.NoReleaseForPlatform,
            vm.UpdateStatus);
        Assert.Equal(string.Empty, vm.UpdateLatestVersionText);
        Assert.False(vm.HasUpdateLatestVersion);
        Assert.False(vm.HasUpdateStagedPath);
        Assert.Equal(string.Empty, vm.UpdateStagedPath);
        Assert.False(vm.CanOpenUpdateFolder);
        Assert.False(vm.HasUpdateFolderOpenError);
    }

    [Fact]
    public async Task StageResult_StagedWithNullLatest_KeepsStagedVersion_AndShowsPath()
    {
        LocalizationService loc = TestData.Loc("en-US");
        const string stagedPath = "C:\\staging\\example\\tsubasa-2.0.0.zip";
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        update.OnStage = (_, _) => Task.FromResult(
            StageResult(UpdateUiStageStatus.Staged, "1.4.0", latest: null, stagedPath: stagedPath));
        using SettingsViewModel vm = Create(update, loc);
        await vm.CheckForUpdatesAsync();

        await vm.DownloadUpdateAsync();

        Assert.Equal(UpdateUiStatus.Staged, vm.UpdateStatus);
        Assert.Equal("2.0.0", vm.UpdateLatestVersionText);
        Assert.True(vm.HasUpdateLatestVersion);
        Assert.True(vm.HasUpdateStagedPath);
        Assert.Equal(stagedPath, vm.UpdateStagedPath);
        Assert.True(vm.CanOpenUpdateFolder);
    }

    [Fact]
    public async Task StageResult_StagedWithoutPath_HidesFolderAction()
    {
        LocalizationService loc = TestData.Loc("en-US");
        var update = new FakeUpdateService
        {
            OnCheck = _ => Task.FromResult(CheckResult(UpdateUiCheckStatus.Available, "1.4.0", "2.0.0")),
        };
        update.OnStage = (_, _) => Task.FromResult(
            StageResult(UpdateUiStageStatus.Staged, "1.4.0", "2.0.0", stagedPath: "  "));
        using SettingsViewModel vm = Create(update, loc);
        await vm.CheckForUpdatesAsync();

        await vm.DownloadUpdateAsync();

        Assert.Equal(UpdateUiStatus.Staged, vm.UpdateStatus);
        Assert.False(vm.HasUpdateStagedPath);
        Assert.Equal(string.Empty, vm.UpdateStagedPath);
        Assert.False(vm.CanOpenUpdateFolder);
        Assert.False(vm.OpenUpdateFolderCommand.CanExecute(null));
        Assert.False(vm.HasUpdateFolderOpenError);
        vm.OpenUpdateFolder();
        Assert.Equal(0, update.OpenFolderCalls);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(-1, 10, 0)]
    [InlineData(0, 10, 0)]
    [InlineData(5, 10, 50)]
    [InlineData(10, 10, 100)]
    [InlineData(15, 10, 100)]
    [InlineData(10, 0, 0)]
    public void DownloadProgressPercent_IsClamped(long received, long total, double expected)
    {
        Assert.Equal(expected, new UpdateDownloadProgressInfo(received, total).Percent, 3);
    }

    private static string ExpectedErrorKey(UpdateServiceError error) => error switch
    {
        UpdateServiceError.NotConfigured => LocKeys.SettingsUpdateErrorNotConfigured,
        UpdateServiceError.InvalidConfiguration => LocKeys.SettingsUpdateErrorInvalidConfiguration,
        UpdateServiceError.ChannelMismatch => LocKeys.SettingsUpdateErrorChannelMismatch,
        UpdateServiceError.ChannelRequiresFeed => LocKeys.SettingsUpdateErrorChannelRequiresFeed,
        UpdateServiceError.InvalidFeed => LocKeys.SettingsUpdateErrorInvalidFeed,
        UpdateServiceError.SignatureRejected => LocKeys.SettingsUpdateErrorSignatureRejected,
        UpdateServiceError.InsecureTransport => LocKeys.SettingsUpdateErrorInsecureTransport,
        UpdateServiceError.HttpError => LocKeys.SettingsUpdateErrorHttpError,
        UpdateServiceError.Timeout => LocKeys.SettingsUpdateErrorTimeout,
        UpdateServiceError.NetworkError => LocKeys.SettingsUpdateErrorNetworkError,
        UpdateServiceError.MinimumVersionNotMet => LocKeys.SettingsUpdateErrorMinimumVersionNotMet,
        UpdateServiceError.DownloadRejected => LocKeys.SettingsUpdateErrorDownloadRejected,
        UpdateServiceError.DownloadFailed => LocKeys.SettingsUpdateErrorDownloadFailed,
        UpdateServiceError.Cancelled => LocKeys.SettingsUpdateErrorCancelled,
        _ => LocKeys.SettingsUpdateErrorUnexpected,
    };
}

internal sealed class FakeUpdateService : IUpdateService
{
    public int CheckCalls { get; private set; }
    public int StageCalls { get; private set; }
    public int OpenFolderCalls { get; private set; }
    public int DisposeCalls { get; private set; }
    public CancellationToken LastCheckToken { get; private set; }
    public CancellationToken LastStageToken { get; private set; }
    public string? LastOpenFolderPath { get; private set; }
    public IProgress<UpdateDownloadProgressInfo>? LastProgress { get; private set; }
    public Func<CancellationToken, Task<UpdateCheckInfo>>? OnCheck { get; set; }
    public Func<IProgress<UpdateDownloadProgressInfo>?, CancellationToken, Task<UpdateStageInfo>>? OnStage { get; set; }
    public Func<string, bool>? OnOpenFolder { get; set; }

    public Task<UpdateCheckInfo> CheckAsync(CancellationToken cancellationToken)
    {
        CheckCalls++;
        LastCheckToken = cancellationToken;
        return OnCheck?.Invoke(cancellationToken)
            ?? Task.FromResult(new UpdateCheckInfo { Status = UpdateUiCheckStatus.UpToDate, CurrentVersion = "0.1.0", LatestVersion = "1.0.0" });
    }

    public Task<UpdateStageInfo> StageAsync(IProgress<UpdateDownloadProgressInfo>? progress, CancellationToken cancellationToken)
    {
        StageCalls++;
        LastStageToken = cancellationToken;
        LastProgress = progress;
        return OnStage?.Invoke(progress, cancellationToken)
            ?? Task.FromResult(new UpdateStageInfo { Status = UpdateUiStageStatus.Staged, CurrentVersion = "0.1.0", LatestVersion = "1.0.0" });
    }

    public bool OpenStagedUpdateFolder(string stagedAssetPath)
    {
        OpenFolderCalls++;
        LastOpenFolderPath = stagedAssetPath;
        return OnOpenFolder?.Invoke(stagedAssetPath) ?? true;
    }

    public void Dispose() => DisposeCalls++;
}

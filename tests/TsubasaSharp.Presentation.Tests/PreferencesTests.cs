using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class PreferencesTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private FileUiPreferencesStore Store => new(Path.Combine(_dir.Path, "shell-theme.txt"), Path.Combine(_dir.Path, "shell-language.txt"));

    [Fact]
    public void FileStore_MissingFiles_ReturnDefaults()
    {
        UiPreferences loaded = Store.Load();
        Assert.Equal("zh-Hans", loaded.Language);
        Assert.Equal(ThemePreference.Light, loaded.Theme);
    }

    [Fact]
    public void FileStore_SavesLegacyThemeNameAndLanguage_AndRoundTrips()
    {
        FileUiPreferencesStore store = Store;
        store.Save(new UiPreferences("en-US", ThemePreference.Dark));

        Assert.Equal("Dark", File.ReadAllText(store.ThemeFilePath));
        Assert.Equal("en-US", File.ReadAllText(store.LanguageFilePath));
        UiPreferences loaded = store.Load();
        Assert.Equal("en-US", loaded.Language);
        Assert.Equal(ThemePreference.Dark, loaded.Theme);
    }

    [Fact]
    public void FileStore_ReadsLegacyThemeTokens_IncludingCaseInsensitiveSystem()
    {
        File.WriteAllText(Path.Combine(_dir.Path, "shell-theme.txt"), " system \r\n");
        File.WriteAllText(Path.Combine(_dir.Path, "shell-language.txt"), "EN");
        UiPreferences loaded = Store.Load();
        Assert.Equal(ThemePreference.System, loaded.Theme);
        Assert.Equal("en-US", loaded.Language);
    }

    [Fact]
    public void FileStore_InvalidOrOversizedFiles_FallBackToDefaults()
    {
        File.WriteAllText(Path.Combine(_dir.Path, "shell-theme.txt"), "neon");
        File.WriteAllText(Path.Combine(_dir.Path, "shell-language.txt"), "fr-FR");
        UiPreferences loaded = Store.Load();
        Assert.Equal("zh-Hans", loaded.Language);
        Assert.Equal(ThemePreference.Light, loaded.Theme);

        File.WriteAllText(Path.Combine(_dir.Path, "shell-theme.txt"), new string('x', 1000));
        Assert.Equal(ThemePreference.Light, Store.Load().Theme);
    }

    [Fact]
    public void FileStore_SaveRejectsUnsupportedValues()
    {
        FileUiPreferencesStore store = Store;
        Assert.Throws<ArgumentException>(() => store.Save(new UiPreferences("fr-FR", ThemePreference.Light)));
        Assert.Throws<ArgumentException>(() => store.Save(new UiPreferences("en-US", (ThemePreference)99)));
        Assert.False(File.Exists(store.ThemeFilePath));
    }

    [Theory]
    [InlineData(ThemePreference.Light, "Light")]
    [InlineData(ThemePreference.Dark, "Dark")]
    [InlineData(ThemePreference.System, "System")]
    public void ThemeTokens_RoundTrip(ThemePreference preference, string token)
    {
        Assert.Equal(token, ThemeTokens.ToToken(preference));
        Assert.True(ThemeTokens.TryParse(token, out ThemePreference parsed));
        Assert.Equal(preference, parsed);
    }

    private static (SettingsViewModel Vm, InMemoryPreferences Store, FakeSession Session, FakeProxyService Proxy, LocalizationService Loc) Create(
        UiPreferences? initial = null, bool withProxy = true)
    {
        var loc = new LocalizationService();
        var store = new InMemoryPreferences { Value = initial ?? UiPreferences.Default };
        var session = new FakeSession();
        var proxy = new FakeProxyService();
        var vm = new SettingsViewModel(loc, store, withProxy ? proxy : null, session, new AppInfo("0.1.0", ".NET 11", "Avalonia 12", "Windows"));
        return (vm, store, session, proxy, loc);
    }

    [Fact]
    public void Settings_InitializesFromPersistedLanguageAndTheme()
    {
        (SettingsViewModel vm, InMemoryPreferences store, _, _, _) = Create(new UiPreferences("en-US", ThemePreference.Dark));
        Assert.Equal(ThemePreference.Dark, vm.SelectedTheme);
        Assert.Equal(ThemePreference.Dark, vm.SelectedThemeOption.Preference);
        Assert.Equal("0.1.0", vm.AppVersion);
        Assert.Equal(".NET 11", vm.AppRuntime);
        Assert.Equal("Avalonia 12", vm.AppUiFramework);
        Assert.Equal("Windows", vm.AppPlatform);
        Assert.Equal(0, store.SaveCalls);
    }

    [Fact]
    public void Settings_SelectTheme_PersistsAndRaisesThemeChangedOnce()
    {
        (SettingsViewModel vm, InMemoryPreferences store, _, _, LocalizationService loc) = Create();
        int themeChanges = 0;
        vm.ThemeChanged += (_, _) => themeChanges++;
        var props = new List<string?>();
        vm.PropertyChanged += (_, e) => props.Add(e.PropertyName);

        vm.SelectTheme(ThemePreference.Dark);

        Assert.Equal(ThemePreference.Dark, vm.SelectedTheme);
        Assert.Same(vm.ThemeOptions.Single(o => o.Preference == ThemePreference.Dark), vm.SelectedThemeOption);
        Assert.Equal(1, themeChanges);
        Assert.Equal(1, store.SaveCalls);
        Assert.Equal(new UiPreferences("zh-Hans", ThemePreference.Dark), store.Value);
        Assert.Contains(nameof(SettingsViewModel.SelectedTheme), props);

        vm.SelectTheme(ThemePreference.Dark);
        Assert.Equal(1, themeChanges);
        Assert.Equal(1, store.SaveCalls);
    }

    [Fact]
    public void Settings_SelectedThemeOption_SetterDelegates()
    {
        (SettingsViewModel vm, InMemoryPreferences store, _, _, _) = Create();
        vm.SelectedThemeOption = vm.ThemeOptions.Single(o => o.Preference == ThemePreference.System);
        Assert.Equal(ThemePreference.System, vm.SelectedTheme);
        Assert.Equal(ThemePreference.System, store.Value.Theme);
    }

    [Fact]
    public async Task Settings_SelectLanguage_SwitchesLocalizedStringsAndPersists()
    {
        (SettingsViewModel vm, InMemoryPreferences store, _, _, LocalizationService loc) = Create();
        await vm.InitializeAsync();
        Assert.Equal("zh-Hans", loc.CurrentLanguage);
        string chinese = vm.ProxyStatusLabel;
        vm.SelectTheme(ThemePreference.Dark);

        vm.SelectLanguage("en-US");

        Assert.Equal("en-US", loc.CurrentLanguage);
        Assert.Equal("en-US", vm.SelectedLanguageOption.Code);
        Assert.NotEqual(chinese, vm.ProxyStatusLabel);
        Assert.Equal("Disabled", vm.ProxyStatusLabel);
        Assert.Equal(new UiPreferences("en-US", ThemePreference.Dark), store.Value);
        Assert.Equal("Light", vm.ThemeOptions[0].Label);
        Assert.Equal("Dark", vm.ThemeOptions[1].Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsThemeSystem], vm.ThemeOptions[2].Label);
    }

    [Fact]
    public void Settings_SelectedLanguageOption_SetterSwitchesLanguage()
    {
        (SettingsViewModel vm, InMemoryPreferences store, _, _, LocalizationService loc) = Create();
        vm.SelectedLanguageOption = LocalizationService.Locales.Single(l => l.Code == "en-US");
        Assert.Equal("en-US", loc.CurrentLanguage);
        Assert.Equal("en-US", store.Value.Language);
    }

    [Fact]
    public void Settings_InvalidOrUnchangedLanguage_IsIgnored()
    {
        (SettingsViewModel vm, InMemoryPreferences store, _, _, LocalizationService loc) = Create();
        vm.SelectLanguage("fr-FR");
        vm.SelectLanguage("zh-Hans");
        Assert.Equal("zh-Hans", loc.CurrentLanguage);
        Assert.Equal(0, store.SaveCalls);
    }

    [Fact]
    public void Settings_PreferencesSaveFailure_IsShownButDoesNotBlockLanguageSwitch()
    {
        (SettingsViewModel vm, InMemoryPreferences store, _, _, LocalizationService loc) = Create();
        store.SaveError = new IOException("disk full");
        int themeChanges = 0;
        vm.ThemeChanged += (_, _) => themeChanges++;

        vm.SelectTheme(ThemePreference.Dark);
        vm.SelectLanguage("en-US");

        Assert.Equal(ThemePreference.Dark, vm.SelectedTheme);
        Assert.Equal("en-US", loc.CurrentLanguage);
        Assert.Equal(1, themeChanges);
        Assert.True(vm.HasPreferencesError);
        Assert.Equal(loc[LocKeys.SettingsPreferencesSaveError], vm.PreferencesErrorText);
        Assert.Equal("disk full", vm.PreferencesErrorDetail);
        Assert.True(vm.HasPreferencesErrorDetail);

        store.SaveError = null;
        vm.SelectTheme(ThemePreference.Light);
        Assert.False(vm.HasPreferencesError);
        Assert.Equal("en-US", store.Value.Language);
        Assert.Equal(ThemePreference.Light, store.Value.Theme);
    }

    [Fact]
    public void Settings_PreferencesLoadFailure_FallsBackToDefaults()
    {
        var loc = new LocalizationService();
        var store = new InMemoryPreferences { LoadError = new IOException("no access") };
        var vm = new SettingsViewModel(loc, store, null, new FakeSession(), AppInfo.Unknown);
        Assert.Equal(ThemePreference.Light, vm.SelectedTheme);
        Assert.Equal("—", vm.AppVersion);
    }

    [Fact]
    public async Task Proxy_NoService_IsUnsupportedAndCannotToggle()
    {
        (SettingsViewModel vm, _, _, _, LocalizationService loc) = Create(withProxy: false);
        await vm.InitializeAsync();
        Assert.False(vm.HasProxyService);
        Assert.False(vm.IsProxySupported);
        Assert.Equal(SystemProxyStatus.Unsupported, vm.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyUnsupported], vm.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyNoService], vm.ProxyStatusDetail);
        Assert.False(vm.CanEnableProxy);
        Assert.False(vm.CanDisableProxy);
        Assert.False(vm.CanToggleProxy);
        Assert.False(vm.ToggleProxyCommand.CanExecute(null));
        await vm.ToggleProxyAsync();
        Assert.False(vm.IsProxyBusy);
    }

    [Fact]
    public async Task Proxy_UnsupportedPlatform_IsHonestAndNoToggle()
    {
        (SettingsViewModel vm, _, _, FakeProxyService proxy, LocalizationService loc) = Create();
        loc.SetLanguage("en-US");
        proxy.State = SystemProxyStateView.UnsupportedView with { BackendName = "none" };
        await vm.InitializeAsync();
        Assert.False(vm.IsProxySupported);
        Assert.Equal("Unsupported", vm.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyUnsupportedPlatform], vm.ProxyStatusDetail);
        Assert.False(vm.CanToggleProxy);
        Assert.Equal("none", vm.ProxyBackendText);
    }

    [Fact]
    public async Task Proxy_DisabledWithoutSession_NeedsConnectedEndpoint()
    {
        (SettingsViewModel vm, _, FakeSession _, FakeProxyService proxy, LocalizationService loc) = Create();
        loc.SetLanguage("en-US");
        await vm.InitializeAsync();
        Assert.True(vm.IsProxySupported);
        Assert.Equal("Disabled", vm.ProxyStatusLabel);
        Assert.False(vm.CanEnableProxy);
        Assert.True(vm.ShowProxyNeedsSession);
        Assert.True(vm.HasProxyStatusDetail);
        await vm.ToggleProxyAsync();
        Assert.Equal(0, proxy.EnableCalls);
        Assert.False(vm.IsProxyBusy);
    }

    [Fact]
    public async Task Proxy_EnableThenDisable_UsesLiveEndpointAndNeverSticksBusy()
    {
        (SettingsViewModel vm, _, FakeSession session, FakeProxyService proxy, LocalizationService loc) = Create();
        loc.SetLanguage("en-US");
        await vm.InitializeAsync();
        var profile = TestData.Profile();
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected, profile: profile, proxyHost: "::1", proxyPort: 1080));

        Assert.False(vm.ShowProxyNeedsSession);
        Assert.True(vm.CanEnableProxy);
        Assert.True(vm.ToggleProxyCommand.CanExecute(null));
        Assert.Equal("Enable system proxy", vm.ProxyActionLabel);

        await vm.ToggleProxyAsync();

        Assert.Equal(1, proxy.EnableCalls);
        Assert.Equal("::1", proxy.LastHost);
        Assert.Equal(1080, proxy.LastPort);
        Assert.Equal(SystemProxyStatus.Enabled, vm.ProxyStatus);
        Assert.True(vm.IsProxyEnabled);
        Assert.False(vm.IsProxyBusy);
        Assert.Equal("Enabled", vm.ProxyStatusLabel);
        Assert.Equal("[::1]:1080", vm.ProxyEndpointText);
        Assert.Equal("Test backend", vm.ProxyBackendText);
        Assert.True(vm.CanDisableProxy);
        Assert.False(vm.CanEnableProxy);
        Assert.Equal("Disable system proxy", vm.ProxyActionLabel);

        await vm.ToggleProxyAsync();

        Assert.Equal(1, proxy.DisableCalls);
        Assert.Equal(SystemProxyStatus.Disabled, vm.ProxyStatus);
        Assert.False(vm.IsProxyBusy);
        Assert.False(vm.IsProxyEnabled);
        Assert.True(vm.CanEnableProxy);
        Assert.Equal("Enable system proxy", vm.ProxyActionLabel);
    }

    [Fact]
    public async Task Proxy_EnableFailure_ShowsLocalizedFailureAndAllowsRetry()
    {
        (SettingsViewModel vm, _, FakeSession session, FakeProxyService proxy, LocalizationService loc) = Create();
        loc.SetLanguage("en-US");
        await vm.InitializeAsync();
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected, proxyHost: "127.0.0.1", proxyPort: 1080));
        proxy.State = new SystemProxyStateView { Status = SystemProxyStatus.Disabled, BackendName = "Test backend" };
        proxy.OnEnable = (_, _) => Task.FromResult(new SystemProxyStateView
        {
            Status = SystemProxyStatus.Error,
            Failure = SystemProxyFailure.ApplyFailed,
            Detail = "access denied",
            BackendName = "Test backend",
        });

        await vm.ToggleProxyAsync();

        Assert.Equal(SystemProxyStatus.Error, vm.ProxyStatus);
        Assert.Equal("Error", vm.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyErrorApplyFailed], vm.ProxyStatusDetail);
        Assert.True(vm.HasProxyStatusDetail);
        Assert.True(vm.HasProxyErrorDetail);
        Assert.Equal("access denied", vm.ProxyErrorDetail);
        Assert.False(vm.IsProxyBusy);
        Assert.False(vm.IsProxyEnabled);
        Assert.True(vm.CanEnableProxy);
        Assert.True(vm.ToggleProxyCommand.CanExecute(null));
        Assert.Equal("Enable system proxy", vm.ProxyActionLabel);
    }

    [Fact]
    public async Task Proxy_ExceptionFromService_IsCaughtAndClearsBusy()
    {
        (SettingsViewModel vm, _, FakeSession session, FakeProxyService proxy, LocalizationService loc) = Create();
        await vm.InitializeAsync();
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected, proxyHost: "127.0.0.1", proxyPort: 1080));
        proxy.EnableError = new InvalidOperationException("adapter exploded");

        await vm.ToggleProxyAsync();

        Assert.Equal(SystemProxyStatus.Error, vm.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyErrorUnknown], vm.ProxyStatusDetail);
        Assert.Equal("adapter exploded", vm.ProxyErrorDetail);
        Assert.False(vm.IsProxyBusy);
        Assert.True(vm.CanEnableProxy);
        Assert.True(vm.ToggleProxyCommand.CanExecute(null));
        Assert.Equal("zh-Hans", loc.CurrentLanguage);
    }

    [Fact]
    public async Task Proxy_CancelledOperation_KeepsPreviousStateAndClearsBusy()
    {
        (SettingsViewModel vm, _, FakeSession session, FakeProxyService proxy, _) = Create();
        await vm.InitializeAsync();
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected, proxyHost: "127.0.0.1", proxyPort: 1080));
        proxy.EnableError = new OperationCanceledException();

        await vm.ToggleProxyAsync();

        Assert.Equal(SystemProxyStatus.Disabled, vm.ProxyStatus);
        Assert.False(vm.IsProxyBusy);
        Assert.True(vm.CanEnableProxy);
    }

    [Fact]
    public async Task Proxy_BusyState_DisablesToggleUntilOperationCompletes()
    {
        (SettingsViewModel vm, _, FakeSession session, FakeProxyService proxy, LocalizationService loc) = Create();
        await vm.InitializeAsync();
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 1, state: ClientConnectionState.Connected, proxyHost: "127.0.0.1", proxyPort: 1080));
        var gate = new TaskCompletionSource<SystemProxyStateView>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.OnEnable = (_, _) => gate.Task;

        Task toggle = vm.ToggleProxyAsync();
        Assert.True(vm.IsProxyBusy);
        Assert.Equal(loc[LocKeys.SettingsProxyBusy], vm.ProxyStatusLabel);
        Assert.False(vm.CanToggleProxy);
        Assert.False(vm.ToggleProxyCommand.CanExecute(null));
        Assert.False(vm.RefreshProxyCommand.CanExecute(null));

        gate.SetResult(new SystemProxyStateView { Status = SystemProxyStatus.Enabled, BackendName = "Test backend", Host = "127.0.0.1", Port = 1080 });
        await toggle;
        Assert.False(vm.IsProxyBusy);
        Assert.True(vm.IsProxyEnabled);
    }

    [Fact]
    public async Task Proxy_EnabledWithNoSession_ExplainsSessionNeededToDisable()
    {
        (SettingsViewModel vm, _, _, FakeProxyService proxy, LocalizationService loc) = Create();
        proxy.State = new SystemProxyStateView { Status = SystemProxyStatus.Enabled, BackendName = "Test backend", Host = "127.0.0.1", Port = 1080 };
        await vm.InitializeAsync();
        Assert.True(vm.IsProxyEnabled);
        Assert.False(vm.ShowProxyNeedsSession);
        Assert.False(vm.CanEnableProxy);
        Assert.True(vm.CanDisableProxy);
        Assert.Equal(loc[LocKeys.SettingsProxyEnabledNoSession], vm.ProxyStatusDetail);
    }

    [Fact]
    public async Task Proxy_RefreshPicksUpExternalStateAndRecoveryNotice()
    {
        (SettingsViewModel vm, _, _, FakeProxyService proxy, LocalizationService loc) = Create();
        await vm.InitializeAsync();
        Assert.Equal(1, proxy.GetStatusCalls);
        proxy.State = new SystemProxyStateView
        {
            Status = SystemProxyStatus.Disabled,
            Failure = SystemProxyFailure.None,
            BackendName = "Test backend",
            Recovery = SystemProxyRecoveryNotice.Restored,
        };

        await vm.RefreshProxyStatusAsync();

        Assert.Equal(2, proxy.GetStatusCalls);
        Assert.True(vm.HasProxyNotice);
        Assert.Equal(loc[LocKeys.SettingsProxyRecoveryRestored], vm.ProxyNoticeText);
        Assert.Equal("Test backend", vm.ProxyBackendText);
        Assert.True(vm.HasProxyBackend);
    }

    [Fact]
    public async Task Proxy_GetStatusFailure_BecomesLocalizedErrorState()
    {
        (SettingsViewModel vm, _, _, FakeProxyService proxy, LocalizationService loc) = Create();
        proxy.GetStatusError = new IOException("settings store locked");
        await vm.InitializeAsync();
        Assert.Equal(SystemProxyStatus.Error, vm.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyErrorUnknown], vm.ProxyStatusDetail);
        Assert.Equal("settings store locked", vm.ProxyErrorDetail);
        Assert.False(vm.IsProxyBusy);
        Assert.False(vm.CanEnableProxy);
        Assert.False(vm.CanToggleProxy);
        Assert.Equal(loc[LocKeys.SettingsProxyError], vm.ProxyStatusLabel);
    }

    [Fact]
    public void Settings_DisposeStopsListeningToSessionAndLanguage()
    {
        (SettingsViewModel vm, _, FakeSession session, _, LocalizationService loc) = Create();
        int changes = 0;
        vm.PropertyChanged += (_, _) => changes++;
        vm.Dispose();
        int before = changes;
        session.SetSnapshot(FakeSession.MakeSnapshot(revision: 3, state: ClientConnectionState.Connected, proxyHost: "127.0.0.1", proxyPort: 1080));
        loc.SetLanguage("en-US");
        Assert.Equal(before, changes);
    }
}


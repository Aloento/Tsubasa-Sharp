using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ShellTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly ClientProfileCatalog _catalog;
    private readonly HookedProfileCatalog _hooked;
    private readonly FakeSession _session = new();
    private readonly FakeProxyService _proxy = new();
    private readonly InMemoryPreferences _prefs = new();
    private readonly LocalizationService _loc = new();
    private readonly ShellViewModel _shell;

    public ShellTests()
    {
        _catalog = new ClientProfileCatalog(Path.Combine(_dir.Path, "profiles"));
        _hooked = new HookedProfileCatalog(new ProfileCatalogService(_catalog));
        _prefs.Value = new UiPreferences("en-US", ThemePreference.Dark);
        _loc.SetLanguage(_prefs.Value.Language);
        _shell = new ShellViewModel(_loc, _session, _hooked, null, _proxy, _prefs, new AppInfo("0.1.0", ".NET 11", "Avalonia", "Test"));
    }

    public void Dispose()
    {
        _shell.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public void Constructor_StartsOnDashboardWithFiveLocalizedNavigationItems()
    {
        Assert.Equal(ShellPage.Dashboard, _shell.CurrentPage);
        Assert.Same(_shell.Dashboard, _shell.CurrentPageViewModel);
        Assert.Equal(LocalizationCatalog.English[LocKeys.PageDashboardTitle], _shell.PageTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.PageDashboardSubtitle], _shell.PageSubtitle);
        Assert.Equal(5, _shell.NavigationItems.Count);
        Assert.Equal(new[] { ShellPage.Dashboard, ShellPage.Nodes, ShellPage.Connections, ShellPage.Logs, ShellPage.Settings }, _shell.NavigationItems.Select(i => i.Page).ToArray());
        Assert.Equal(new[] { "Dashboard", "Nodes & profiles", "Connections", "Logs", "Settings" }, _shell.NavigationItems.Select(i => i.Label).ToArray());
        Assert.Equal(new[] { true, false, false, false, false }, _shell.NavigationItems.Select(i => i.IsSelected).ToArray());
        Assert.Same(_loc, _shell.Localization);
    }

    [Fact]
    public void Navigate_UpdatesCurrentPageViewModelSelectionTitleAndSubtitle()
    {
        var expectations = new (ShellPage Page, object Vm, string Title, string Subtitle)[]
        {
            (ShellPage.Nodes, _shell.Nodes, LocKeys.PageNodesTitle, LocKeys.PageNodesSubtitle),
            (ShellPage.Connections, _shell.Connections, LocKeys.PageConnectionsTitle, LocKeys.PageConnectionsSubtitle),
            (ShellPage.Logs, _shell.Logs, LocKeys.PageLogsTitle, LocKeys.PageLogsSubtitle),
            (ShellPage.Settings, _shell.Settings, LocKeys.PageSettingsTitle, LocKeys.PageSettingsSubtitle),
        };
        var props = new List<string?>();
        _shell.PropertyChanged += (_, e) => props.Add(e.PropertyName);

        foreach ((ShellPage page, object vm, string titleKey, string subtitleKey) in expectations)
        {
            _shell.Navigate(page);
            Assert.Equal(page, _shell.CurrentPage);
            Assert.Same(vm, _shell.CurrentPageViewModel);
            Assert.Equal(LocalizationCatalog.English[titleKey], _shell.PageTitle);
            Assert.Equal(LocalizationCatalog.English[subtitleKey], _shell.PageSubtitle);
            Assert.True(_shell.NavigationItems.Single(i => i.Page == page).IsSelected);
            Assert.Equal(1, _shell.NavigationItems.Count(i => i.IsSelected));
            Assert.Contains(nameof(ShellViewModel.CurrentPage), props);
            Assert.Contains(nameof(ShellViewModel.CurrentPageViewModel), props);
            Assert.Contains(nameof(ShellViewModel.PageTitle), props);
            Assert.Contains(nameof(ShellViewModel.PageSubtitle), props);
        }
    }

    [Fact]
    public void Navigate_SamePageOrUnknownPage_DoesNothing()
    {
        int changes = 0;
        _shell.PropertyChanged += (_, _) => changes++;
        _shell.Navigate(ShellPage.Dashboard);
        _shell.Navigate((ShellPage)99);
        _shell.Navigate((ShellPage)(-1));
        Assert.Equal(0, changes);
        Assert.Equal(ShellPage.Dashboard, _shell.CurrentPage);
        Assert.True(_shell.NavigationItems[0].IsSelected);
    }

    [Fact]
    public void NavigationItems_SelectCommandDrivesNavigation()
    {
        NavigationItemViewModel logs = _shell.NavigationItems.Single(i => i.Page == ShellPage.Logs);
        logs.SelectCommand.Execute(null);
        Assert.Equal(ShellPage.Logs, _shell.CurrentPage);
        Assert.True(logs.IsSelected);
        Assert.False(_shell.NavigationItems[0].IsSelected);
    }

    [Fact]
    public void Navigate_ToSettings_RefreshesProxyStatus()
    {
        Assert.Equal(0, _proxy.GetStatusCalls);
        _shell.Navigate(ShellPage.Settings);
        Assert.True(_proxy.GetStatusCalls >= 1);
        Assert.Equal(SystemProxyStatus.Disabled, _shell.Settings.ProxyStatus);
    }

    [Fact]
    public void LanguageSwitch_UpdatesNavigationTitlesAndNestedViewModels()
    {
        _shell.Navigate(ShellPage.Nodes);
        Assert.Equal("Nodes & profiles", _shell.PageTitle);

        _loc.SetLanguage("zh-Hans");

        Assert.Equal("节点与档案", _shell.NavigationItems[1].Label);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.PageNodesTitle], _shell.PageTitle);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.PageNodesSubtitle], _shell.PageSubtitle);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.DashboardStateDisconnected], _shell.Dashboard.StateLabel);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.NodesProbe], _shell.Nodes.ProbeLabel);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.LogsLevelAll], _shell.Logs.LevelOptions[0].Label);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsThemeDark], _shell.Settings.ThemeOptions[1].Label);
    }

    [Fact]
    public void ThemeChanged_IsRelayedFromSettings()
    {
        int changes = 0;
        _shell.ThemeChanged += (_, _) => changes++;
        Assert.Equal(ThemePreference.Dark, _shell.Settings.SelectedTheme);

        _shell.Settings.SelectTheme(ThemePreference.Light);
        Assert.Equal(1, changes);
        _shell.Settings.SelectTheme(ThemePreference.Light);
        Assert.Equal(1, changes);
        _shell.Settings.SelectTheme(ThemePreference.System);
        Assert.Equal(2, changes);
        Assert.Equal(ThemePreference.System, _prefs.Value.Theme);
    }

    [Fact]
    public async Task InitializeAsync_LoadsProfilesAndProxyStatus()
    {
        await _catalog.SaveAsync("work", TestData.Profile(name: "Work"));
        await _catalog.SetActiveIdAsync("work");

        await _shell.InitializeAsync();

        Assert.Equal(1, _proxy.GetStatusCalls);
        Assert.Single(_shell.Nodes.Profiles);
        Assert.Equal("work", _shell.Nodes.ActiveId);
        Assert.Equal("Work", _shell.Nodes.ActiveProfile!.Name);
        Assert.True(_shell.Dashboard.HasActiveProfile);
        Assert.Equal("Work", _shell.Dashboard.ActiveProfileName);
        Assert.Equal("127.0.0.1:443", _shell.Dashboard.ActiveProfileEndpoint);
        Assert.False(_shell.Nodes.HasLoadError);
        Assert.True(_shell.Settings.HasProxyService);
        Assert.Equal(SystemProxyStatus.Disabled, _shell.Settings.ProxyStatus);
    }

    [Fact]
    public async Task InitializeAsync_ContinuesWhenCatalogFailsAndProxyUnsupported()
    {
        _hooked.LoadError = new IOException("no profile directory");
        _proxy.State = SystemProxyStateView.UnsupportedView;

        await _shell.InitializeAsync();

        Assert.True(_shell.Nodes.HasLoadError);
        Assert.Equal(_loc[LocKeys.NodesLoadError], _shell.Nodes.LoadErrorText);
        Assert.Equal(SystemProxyStatus.Unsupported, _shell.Settings.ProxyStatus);
        Assert.Equal(1, _proxy.GetStatusCalls);
    }

    [Fact]
    public void Dispose_StopsListeningToLanguageAndTheme()
    {
        int shellChanges = 0;
        int themeChanges = 0;
        _shell.PropertyChanged += (_, _) => shellChanges++;
        _shell.ThemeChanged += (_, _) => themeChanges++;
        _shell.Dispose();

        int afterDispose = shellChanges;
        _loc.SetLanguage("zh-Hans");
        _shell.Settings.SelectTheme(ThemePreference.Light);

        Assert.Equal(afterDispose, shellChanges);
        Assert.Equal(0, themeChanges);
        _shell.Dispose();
    }
}


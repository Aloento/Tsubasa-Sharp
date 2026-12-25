using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation;

public enum ShellPage
{
    Dashboard = 0,
    Nodes = 1,
    Connections = 2,
    Logs = 3,
    Settings = 4,
}

/// <summary>One entry in the sidebar or bottom navigation. Labels follow the current language.</summary>
public sealed class NavigationItemViewModel : ObservableObject
{
    private readonly LocalizationService _loc;
    private bool _isSelected;

    public NavigationItemViewModel(LocalizationService loc, ShellPage page, Action<ShellPage> navigate)
    {
        _loc = loc;
        Page = page;
        SelectCommand = new RelayCommand(() => navigate(page));
    }

    public ShellPage Page { get; }
    public string Label => _loc[LabelKey(Page)];
    public RelayCommand SelectCommand { get; }

    public bool IsSelected
    {
        get => _isSelected;
        internal set => SetProperty(ref _isSelected, value);
    }

    internal static string LabelKey(ShellPage page) => page switch
    {
        ShellPage.Nodes => LocKeys.NavNodes,
        ShellPage.Connections => LocKeys.NavConnections,
        ShellPage.Logs => LocKeys.NavLogs,
        ShellPage.Settings => LocKeys.NavSettings,
        _ => LocKeys.NavDashboard,
    };

    internal void RefreshLocalized() => RaisePropertyChanged(nameof(Label));
}

/// <summary>Composes the five page view models, owns navigation, and relays theme changes to the shell.</summary>
public sealed class ShellViewModel : ObservableObject, IDisposable
{
    private readonly LocalizationService _loc;
    private ShellPage _currentPage = ShellPage.Dashboard;
    private bool _initializing;
    private bool _disposed;

    public ShellViewModel(
        LocalizationService loc,
        IClientSessionService session,
        IProfileCatalog catalog,
        NodeLatencyProbe? probe,
        ISystemProxyService? systemProxy,
        IUiPreferencesStore preferences,
        AppInfo appInfo,
        TimeSpan? latencyTimeout = null,
        ProfilePasswordStore? passwords = null,
        IUpdateService? updateService = null)
    {
        ArgumentNullException.ThrowIfNull(loc);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(appInfo);
        _loc = loc;
        Passwords = passwords ?? new ProfilePasswordStore();

        Settings = new SettingsViewModel(loc, preferences, systemProxy, session, appInfo, updateService: updateService);
        Nodes = new ProfilesViewModel(catalog, loc, probe, latencyTimeout, Passwords);
        ShareImport = new ShareImportViewModel(catalog, loc, Passwords, OnShareImportedAsync);
        Dashboard = new DashboardViewModel(session, loc, Nodes, Passwords);
        Dashboard.SetFirstRunReady(false);
        Connections = new ConnectionsViewModel(session, loc);
        Logs = new LogsViewModel(session, loc);

        NavigationItems =
        [
            new(loc, ShellPage.Dashboard, Navigate),
            new(loc, ShellPage.Nodes, Navigate),
            new(loc, ShellPage.Connections, Navigate),
            new(loc, ShellPage.Logs, Navigate),
            new(loc, ShellPage.Settings, Navigate),
        ];

        _loc.LanguageChanged += OnLanguageChanged;
        Settings.ThemeChanged += OnThemeChanged;
        ApplySelection();
    }

    public LocalizationService Localization => _loc;
    /// <summary>Process-local password cache shared by the dashboard, profiles page, and controller.</summary>
    public ProfilePasswordStore Passwords { get; }
    /// <summary>Share URI/file import state and the latest localized import outcome.</summary>
    public ShareImportViewModel ShareImport { get; }
    public DashboardViewModel Dashboard { get; }
    public ProfilesViewModel Nodes { get; }
    public ConnectionsViewModel Connections { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }
    public IReadOnlyList<NavigationItemViewModel> NavigationItems { get; }

    public ShellPage CurrentPage => _currentPage;
    public object CurrentPageViewModel => _currentPage switch
    {
        ShellPage.Nodes => Nodes,
        ShellPage.Connections => Connections,
        ShellPage.Logs => Logs,
        ShellPage.Settings => Settings,
        _ => Dashboard,
    };

    public string PageTitle => _loc[TitleKey(_currentPage)];
    public string PageSubtitle => _loc[SubtitleKey(_currentPage)];

    /// <summary>Raised after the settings view model selects a new theme preference.</summary>
    public event EventHandler? ThemeChanged;

    /// <summary>Navigates to one of the five pages and keeps both navigation surfaces in sync.</summary>
    public void Navigate(ShellPage page)
    {
        if (!Enum.IsDefined(page) || page == _currentPage)
            return;
        _currentPage = page;
        ApplySelection();
        RaisePropertyChanged(nameof(CurrentPage));
        RaisePropertyChanged(nameof(CurrentPageViewModel));
        RaisePropertyChanged(nameof(PageTitle));
        RaisePropertyChanged(nameof(PageSubtitle));
        if (page == ShellPage.Settings)
            _ = Settings.RefreshProxyStatusAsync();
    }

    /// <summary>
    /// First-run manual setup handoff: opens the profile list and starts the new-profile editor without
    /// touching an editor that already contains unsaved input. Never starts a session or selects a profile.
    /// </summary>
    public void BeginFirstRunProfileSetup()
    {
        if (!Dashboard.IsFirstRunReady)
            return;
        Navigate(ShellPage.Nodes);
        if (Nodes.IsEditorOpen || Nodes.IsLoading || Nodes.IsSaving)
            return;
        Nodes.BeginCreate();
    }

    /// <summary>Loads profiles and system proxy status. Individual failures stay inside their pages.</summary>
    public async Task InitializeAsync()
    {
        if (_initializing)
            return;
        _initializing = true;
        try
        {
            await Nodes.LoadAsync().ConfigureAwait(true);
            await Settings.InitializeAsync().ConfigureAwait(true);
        }
        finally
        {
            _initializing = false;
            Dashboard.SetFirstRunReady(true);
        }
    }

    private void ApplySelection()
    {
        foreach (NavigationItemViewModel item in NavigationItems)
            item.IsSelected = item.Page == _currentPage;
    }

    private async Task OnShareImportedAsync(string id)
    {
        await Nodes.LoadAsync().ConfigureAwait(true);
        Nodes.SelectProfileById(id);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (NavigationItemViewModel item in NavigationItems)
            item.RefreshLocalized();
        RaiseAllPropertiesChanged();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ThemeChanged?.Invoke(this, EventArgs.Empty);

    private static string TitleKey(ShellPage page) => page switch
    {
        ShellPage.Nodes => LocKeys.PageNodesTitle,
        ShellPage.Connections => LocKeys.PageConnectionsTitle,
        ShellPage.Logs => LocKeys.PageLogsTitle,
        ShellPage.Settings => LocKeys.PageSettingsTitle,
        _ => LocKeys.PageDashboardTitle,
    };

    private static string SubtitleKey(ShellPage page) => page switch
    {
        ShellPage.Nodes => LocKeys.PageNodesSubtitle,
        ShellPage.Connections => LocKeys.PageConnectionsSubtitle,
        ShellPage.Logs => LocKeys.PageLogsSubtitle,
        ShellPage.Settings => LocKeys.PageSettingsSubtitle,
        _ => LocKeys.PageDashboardSubtitle,
    };

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _loc.LanguageChanged -= OnLanguageChanged;
        Settings.ThemeChanged -= OnThemeChanged;
        Dashboard.Dispose();
        Nodes.Dispose();
        ShareImport.Dispose();
        Connections.Dispose();
        Logs.Dispose();
        Settings.Dispose();
    }
}

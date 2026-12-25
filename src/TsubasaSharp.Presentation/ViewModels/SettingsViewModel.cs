using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation;

/// <summary>Static app/version facts supplied by the platform shell (all values are data, not UI copy).</summary>
public sealed record AppInfo(string Version, string Runtime, string UiFramework, string Platform)
{
    public static AppInfo Unknown { get; } = new("—", "—", "—", "—");
}

/// <summary>One theme choice in the settings combo box.</summary>
public sealed class ThemeOptionViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public ThemeOptionViewModel(LocalizationService loc, ThemePreference preference)
    {
        _loc = loc;
        Preference = preference;
    }

    public ThemePreference Preference { get; }

    public string Label => _loc[Preference switch
    {
        ThemePreference.Dark => LocKeys.SettingsThemeDark,
        ThemePreference.System => LocKeys.SettingsThemeSystem,
        _ => LocKeys.SettingsThemeLight,
    }];

    internal void RefreshLocalized() => RaisePropertyChanged(nameof(Label));
    public override string ToString() => Label;
}

/// <summary>Settings page: language, theme, system proxy control, and app information.</summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly LocalizationService _loc;
    private readonly IUiPreferencesStore _preferences;
    private readonly ISystemProxyService? _proxy;
    private readonly IClientSessionService _session;
    private readonly AppInfo _appInfo;

    private ThemePreference _theme;
    private LocaleOption _selectedLanguageOption;
    private ThemeOptionViewModel _selectedThemeOption;
    private SystemProxyStateView _proxyState = SystemProxyStateView.UnsupportedView;
    private bool _proxyBusy;
    private string? _preferencesErrorKey;
    private string? _preferencesErrorDetail;
    private bool _disposed;

    public SettingsViewModel(
        LocalizationService loc,
        IUiPreferencesStore preferences,
        ISystemProxyService? proxy,
        IClientSessionService session,
        AppInfo appInfo)
    {
        ArgumentNullException.ThrowIfNull(loc);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(appInfo);
        _loc = loc;
        _preferences = preferences;
        _proxy = proxy;
        _session = session;
        _appInfo = appInfo;

        UiPreferences loaded;
        try
        {
            loaded = preferences.Load();
        }
        catch (Exception)
        {
            // A broken preferences file/store must never prevent the shell from opening.
            loaded = UiPreferences.Default;
        }

        _theme = Enum.IsDefined(loaded.Theme) ? loaded.Theme : ThemePreference.Light;
        ThemeOptions =
        [
            new(loc, ThemePreference.Light),
            new(loc, ThemePreference.Dark),
            new(loc, ThemePreference.System),
        ];
        _selectedThemeOption = ThemeOptions.First(o => o.Preference == _theme);
        _selectedLanguageOption = LocalizationService.Locales.FirstOrDefault(l => l.Code == _loc.CurrentLanguage) ?? LocalizationService.Locales[0];

        ToggleProxyCommand = new AsyncRelayCommand(ToggleProxyAsync, () => CanToggleProxy);
        RefreshProxyCommand = new AsyncRelayCommand(RefreshProxyStatusAsync, () => _proxy is not null && !_proxyBusy);

        _session.Changed += OnSessionChanged;
        _loc.LanguageChanged += OnLanguageChanged;
    }

    public IReadOnlyList<LocaleOption> LanguageOptions => LocalizationService.Locales;
    public IReadOnlyList<ThemeOptionViewModel> ThemeOptions { get; }

    public AsyncRelayCommand ToggleProxyCommand { get; }
    public AsyncRelayCommand RefreshProxyCommand { get; }

    public LocaleOption SelectedLanguageOption
    {
        get => _selectedLanguageOption;
        set
        {
            if (value is null || string.Equals(_selectedLanguageOption.Code, value.Code, StringComparison.Ordinal))
                return;
            SelectLanguage(value.Code);
        }
    }

    public ThemeOptionViewModel SelectedThemeOption
    {
        get => _selectedThemeOption;
        set
        {
            if (value is null)
                return;
            SelectTheme(value.Preference);
        }
    }

    public ThemePreference SelectedTheme => _theme;

    public bool HasPreferencesError => _preferencesErrorKey is not null;
    public string PreferencesErrorText => _preferencesErrorKey is null ? string.Empty : _loc[_preferencesErrorKey];
    public string PreferencesErrorDetail => _preferencesErrorDetail ?? string.Empty;
    public bool HasPreferencesErrorDetail => !string.IsNullOrEmpty(_preferencesErrorDetail);

    public event EventHandler? ThemeChanged;

    /// <summary>Switches the UI language at runtime and persists the choice. Persistence failures are non-fatal.</summary>
    public void SelectLanguage(string code)
    {
        if (!LocalizationService.TryNormalizeLanguage(code, out string normalized))
            return;
        if (string.Equals(normalized, _loc.CurrentLanguage, StringComparison.Ordinal))
            return;
        _loc.SetLanguage(normalized);
        PersistPreferences();
        RaiseAllPropertiesChanged();
    }

    /// <summary>Applies and persists a theme choice, then notifies the shell to switch the visual theme.</summary>
    public void SelectTheme(ThemePreference preference)
    {
        if (!Enum.IsDefined(preference))
            return;
        bool changed = _theme != preference;
        _theme = preference;
        _selectedThemeOption = ThemeOptions.First(o => o.Preference == preference);
        RaisePropertyChanged(nameof(SelectedTheme));
        RaisePropertyChanged(nameof(SelectedThemeOption));
        if (!changed)
            return;
        PersistPreferences();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PersistPreferences()
    {
        try
        {
            _preferences.Save(new UiPreferences(_loc.CurrentLanguage, _theme));
            _preferencesErrorKey = null;
            _preferencesErrorDetail = null;
        }
        catch (Exception ex)
        {
            _preferencesErrorKey = LocKeys.SettingsPreferencesSaveError;
            _preferencesErrorDetail = ex.Message;
        }

        RaisePropertyChanged(nameof(HasPreferencesError));
        RaisePropertyChanged(nameof(PreferencesErrorText));
        RaisePropertyChanged(nameof(PreferencesErrorDetail));
        RaisePropertyChanged(nameof(HasPreferencesErrorDetail));
    }

    // ---- System proxy ----

    public bool HasProxyService => _proxy is not null;
    public SystemProxyStatus ProxyStatus => _proxyState.Status;
    public bool IsProxyEnabled => _proxyState.Status == SystemProxyStatus.Enabled;
    public bool IsProxySupported => _proxy is not null && _proxyState.Status != SystemProxyStatus.Unsupported;
    public bool IsProxyBusy => _proxyBusy;

    public string ProxyStatusLabel => _loc[_proxyBusy ? LocKeys.SettingsProxyBusy : _proxyState.Status switch
    {
        SystemProxyStatus.Enabled => LocKeys.SettingsProxyEnabled,
        SystemProxyStatus.Unsupported => LocKeys.SettingsProxyUnsupported,
        SystemProxyStatus.Error => LocKeys.SettingsProxyError,
        _ => LocKeys.SettingsProxyDisabled,
    }];

    public string ProxyActionLabel => _loc[IsProxyEnabled ? LocKeys.SettingsProxyDisable : LocKeys.SettingsProxyEnable];

    /// <summary>True only when a connected session has published a local proxy endpoint.</summary>
    public bool HasSessionEndpoint => TryGetSessionEndpoint(out _, out _);

    public bool CanEnableProxy => _proxy is not null && IsProxySupported && !_proxyBusy && !IsProxyEnabled && HasSessionEndpoint;
    public bool CanDisableProxy => _proxy is not null && IsProxySupported && !_proxyBusy && IsProxyEnabled;
    public bool CanToggleProxy => CanEnableProxy || CanDisableProxy;
    public bool ShowProxyNeedsSession => _proxy is not null && IsProxySupported && !IsProxyEnabled && !HasSessionEndpoint;

    private string ComputeProxyStatusDetail()
    {
        if (_proxy is null)
            return _loc[LocKeys.SettingsProxyNoService];
        if (_proxyState.Status == SystemProxyStatus.Unsupported)
            return _loc[LocKeys.SettingsProxyUnsupportedPlatform];
        if (_proxyState.Failure != SystemProxyFailure.None)
            return _loc[DisplayText.ProxyFailureKey(_proxyState.Failure)];
        if (_proxyState.Status == SystemProxyStatus.Error)
            return _loc[DisplayText.ProxyFailureKey(SystemProxyFailure.Unknown)];
        if (_proxyState.Status == SystemProxyStatus.Enabled && !HasSessionEndpoint)
            return _loc[LocKeys.SettingsProxyEnabledNoSession];
        if (!HasSessionEndpoint)
            return _loc[LocKeys.SettingsProxyNeedsSession];
        return string.Empty;
    }

    public string ProxyStatusDetail => ComputeProxyStatusDetail();
    public bool HasProxyStatusDetail => ProxyStatusDetail.Length > 0;
    public bool HasProxyErrorDetail => _proxyState.Failure != SystemProxyFailure.None && !string.IsNullOrEmpty(_proxyState.Detail);
    public string ProxyErrorDetail => _proxyState.Failure == SystemProxyFailure.None ? string.Empty : _proxyState.Detail ?? string.Empty;

    public string ProxyEndpointText => _proxyState.EndpointText ?? "—";
    public bool HasProxyEndpoint => _proxyState.EndpointText is not null;
    public string ProxyBackendText => _proxyState.BackendName ?? string.Empty;
    public bool HasProxyBackend => !string.IsNullOrEmpty(_proxyState.BackendName);

    public bool HasProxyNotice => _proxyState.Recovery != SystemProxyRecoveryNotice.None;
    public string ProxyNoticeText => _proxyState.Recovery switch
    {
        SystemProxyRecoveryNotice.Restored => _loc[LocKeys.SettingsProxyRecoveryRestored],
        SystemProxyRecoveryNotice.SkippedUserModified => _loc[LocKeys.SettingsProxyRecoverySkipped],
        _ => string.Empty,
    };

    public string AppVersion => _appInfo.Version;
    public string AppRuntime => _appInfo.Runtime;
    public string AppUiFramework => _appInfo.UiFramework;
    public string AppPlatform => _appInfo.Platform;

    public Task InitializeAsync() => RefreshProxyStatusAsync();

    /// <summary>Reads the system proxy status (the adapter performs startup recovery on first use).</summary>
    public async Task RefreshProxyStatusAsync()
    {
        if (_proxy is null || _proxyBusy)
            return;
        SetProxyBusy(true);
        try
        {
            SystemProxyStateView state = await _proxy.GetStatusAsync().ConfigureAwait(true);
            _proxyState = state ?? SystemProxyStateView.UnsupportedView;
        }
        catch (Exception ex)
        {
            _proxyState = new SystemProxyStateView
            {
                Status = SystemProxyStatus.Error,
                Failure = SystemProxyFailure.Unknown,
                Detail = ex.Message,
                BackendName = _proxyState.BackendName,
            };
        }
        finally
        {
            SetProxyBusy(false);
            RaiseAllPropertiesChanged();
        }
    }

    /// <summary>Enables or disables the system proxy. The busy flag is always released, even on failure.</summary>
    public async Task ToggleProxyAsync()
    {
        if (_proxy is null || _proxyBusy)
            return;
        if (IsProxyEnabled)
        {
            await SetProxyEnabledAsync(false).ConfigureAwait(true);
        }
        else
        {
            await SetProxyEnabledAsync(true).ConfigureAwait(true);
        }
    }

    public async Task SetProxyEnabledAsync(bool enabled)
    {
        if (_proxy is null || _proxyBusy)
            return;
        if (!_proxyState.IsSupported && enabled)
            return;
        string host = string.Empty;
        int port = 0;
        if (enabled && !TryGetSessionEndpoint(out host, out port))
        {
            RaiseAllPropertiesChanged();
            return;
        }

        SetProxyBusy(true);
        try
        {
            SystemProxyStateView state = enabled
                ? await _proxy.EnableAsync(host, port).ConfigureAwait(true)
                : await _proxy.DisableAsync().ConfigureAwait(true);
            _proxyState = state ?? SystemProxyStateView.UnsupportedView;
        }
        catch (OperationCanceledException)
        {
            // Keep the previous confirmed state; the toggle is not left busy.
        }
        catch (Exception ex)
        {
            _proxyState = new SystemProxyStateView
            {
                Status = SystemProxyStatus.Error,
                Failure = SystemProxyFailure.Unknown,
                Detail = ex.Message,
                BackendName = _proxyState.BackendName,
            };
        }
        finally
        {
            SetProxyBusy(false);
            RaiseAllPropertiesChanged();
        }
    }

    private bool TryGetSessionEndpoint(out string host, out int port)
    {
        ClientSessionSnapshot snapshot = _session.Snapshot;
        if (!string.IsNullOrEmpty(snapshot.ProxyHost) && snapshot.ProxyPort is > 0)
        {
            host = snapshot.ProxyHost;
            port = snapshot.ProxyPort.Value;
            return true;
        }
        host = string.Empty;
        port = 0;
        return false;
    }

    private void SetProxyBusy(bool value)
    {
        if (_proxyBusy == value)
            return;
        _proxyBusy = value;
        RaisePropertyChanged(nameof(IsProxyBusy));
        RaisePropertyChanged(nameof(ProxyStatusLabel));
        RaisePropertyChanged(nameof(CanEnableProxy));
        RaisePropertyChanged(nameof(CanDisableProxy));
        RaisePropertyChanged(nameof(CanToggleProxy));
        ToggleProxyCommand.NotifyCanExecuteChanged();
        RefreshProxyCommand.NotifyCanExecuteChanged();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        RaisePropertyChanged(nameof(HasSessionEndpoint));
        RaisePropertyChanged(nameof(CanEnableProxy));
        RaisePropertyChanged(nameof(CanToggleProxy));
        RaisePropertyChanged(nameof(ShowProxyNeedsSession));
        RaisePropertyChanged(nameof(ProxyStatusDetail));
        RaisePropertyChanged(nameof(HasProxyStatusDetail));
        ToggleProxyCommand.NotifyCanExecuteChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _selectedLanguageOption = LocalizationService.Locales.FirstOrDefault(l => l.Code == _loc.CurrentLanguage) ?? LocalizationService.Locales[0];
        foreach (ThemeOptionViewModel option in ThemeOptions)
            option.RefreshLocalized();
        RaiseAllPropertiesChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _loc.LanguageChanged -= OnLanguageChanged;
    }
}

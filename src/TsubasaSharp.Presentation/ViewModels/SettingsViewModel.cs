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
    private readonly ISystemProxySessionControl? _sessionControl;
    private readonly ICaptureModeSessionControl? _captureControl;
    private readonly AppInfo _appInfo;

    private ThemePreference _theme;
    private LocaleOption _selectedLanguageOption;
    private ThemeOptionViewModel _selectedThemeOption;
    private SystemProxyStateView _proxyState = SystemProxyStateView.UnsupportedView;
    private bool _proxyBusy;
    private SystemProxyCaptureFailure _controlFailure = SystemProxyCaptureFailure.None;
    private string? _controlError;
    private string? _preferencesErrorKey;
    private string? _preferencesErrorDetail;
    private bool _disposed;

    public SettingsViewModel(
        LocalizationService loc,
        IUiPreferencesStore preferences,
        ISystemProxyService? proxy,
        IClientSessionService session,
        AppInfo appInfo,
        ISystemProxySessionControl? sessionControl = null)
    {
        ArgumentNullException.ThrowIfNull(loc);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(appInfo);
        _loc = loc;
        _preferences = preferences;
        _proxy = proxy;
        _session = session;
        _sessionControl = sessionControl ?? session as ISystemProxySessionControl;
        _captureControl = session as ICaptureModeSessionControl;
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
        RefreshProxyCommand = new AsyncRelayCommand(RefreshProxyStatusAsync, () => _proxy is not null && !_proxyBusy && !IsProxyTransitioning && !IsSessionTransitioning);
        SelectTunCommand = new AsyncRelayCommand(() => SelectCaptureModeAsync(ClientCaptureMode.Tun), () => CanChangeCaptureMode);
        SelectSystemProxyCommand = new AsyncRelayCommand(() => SelectCaptureModeAsync(ClientCaptureMode.SystemProxy), () => CanChangeCaptureMode);
        SelectNoCaptureCommand = new AsyncRelayCommand(() => SelectCaptureModeAsync(ClientCaptureMode.None), () => CanChangeCaptureMode);
        SaveCaptureOptionsCommand = new AsyncRelayCommand(SaveCaptureOptionsAsync, () => CanChangeCaptureOptions);
        ElevationCommand = new AsyncRelayCommand(RequestElevationAsync, () => CanRequestElevation);

        if (_captureControl is not null)
        {
            CapturePreferences capture = _captureControl.Preferences;
            _useManagedNetstack = capture.UseManagedNetstack;
            _enableIpv6 = capture.EnableIpv6;
            _rulesPath = capture.RulesPath;
            _dnsServers = capture.DnsServers;
        }

        _session.Changed += OnSessionChanged;
        _loc.LanguageChanged += OnLanguageChanged;
    }

    public IReadOnlyList<LocaleOption> LanguageOptions => LocalizationService.Locales;
    public IReadOnlyList<ThemeOptionViewModel> ThemeOptions { get; }

    public AsyncRelayCommand ToggleProxyCommand { get; }
    public AsyncRelayCommand RefreshProxyCommand { get; }
    public AsyncRelayCommand SelectTunCommand { get; }
    public AsyncRelayCommand SelectSystemProxyCommand { get; }
    public AsyncRelayCommand SelectNoCaptureCommand { get; }
    public AsyncRelayCommand SaveCaptureOptionsCommand { get; }
    public AsyncRelayCommand ElevationCommand { get; }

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


    // ---- Capture method (TUN by default) ----

    private bool _captureBusy;
    private string? _captureError;
    private string? _elevationError;
    private bool _captureSaved;
    private bool _useManagedNetstack;
    private bool _enableIpv6;
    private string _rulesPath = string.Empty;
    private string _dnsServers = string.Empty;

    public bool HasCaptureControl => _captureControl is not null;
    public bool IsCaptureTun => _captureControl?.Preferences.Mode == ClientCaptureMode.Tun;
    public bool IsCaptureSystemProxy => _captureControl?.Preferences.Mode == ClientCaptureMode.SystemProxy;
    public bool IsCaptureNone => _captureControl?.Preferences.Mode == ClientCaptureMode.None;
    public bool IsCaptureTunSelected => HasCaptureControl && IsCaptureTun;
    public bool IsElevated => _captureControl?.IsElevated ?? false;
    public bool NeedsElevation => IsCaptureTunSelected && !IsElevated;
    public bool HasElevationError => !string.IsNullOrEmpty(_elevationError);
    public string ElevationErrorText => _elevationError ?? string.Empty;
    public bool IsCaptureBusy => _captureBusy;
    public bool HasCaptureError => !string.IsNullOrEmpty(_captureError);
    public string CaptureErrorText => _captureError ?? string.Empty;
    public bool CaptureSaved => _captureSaved;

    public bool UseManagedNetstack
    {
        get => _useManagedNetstack;
        set
        {
            if (_useManagedNetstack == value) return;
            _useManagedNetstack = value;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public bool EnableIpv6
    {
        get => _enableIpv6;
        set
        {
            if (_enableIpv6 == value) return;
            _enableIpv6 = value;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public string RulesPath
    {
        get => _rulesPath;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_rulesPath, next, StringComparison.Ordinal)) return;
            _rulesPath = next;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public string DnsServers
    {
        get => _dnsServers;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_dnsServers, next, StringComparison.Ordinal)) return;
            _dnsServers = next;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public bool CanChangeCaptureMode => _captureControl is not null && !_captureBusy && !IsCaptureLive;
    public bool CanChangeCaptureOptions => CanChangeCaptureMode && IsCaptureTun;
    public bool CanRequestElevation => HasCaptureControl && NeedsElevation && !_captureBusy;
    private bool IsCaptureLive => _session.Snapshot.State is ClientConnectionState.Connecting or ClientConnectionState.Connected;

    /// <summary>Selects TUN, system proxy, or no capture and persists the choice.</summary>
    public async Task<bool> SelectCaptureModeAsync(ClientCaptureMode mode)
    {
        if (_captureControl is null || _captureBusy || !CanChangeCaptureMode)
            return false;
        _captureBusy = true;
        _captureError = null;
        _elevationError = null;
        _captureSaved = false;
        NotifyCapture();
        try
        {
            ClientCaptureControlResult result = await _captureControl.SetCaptureModeAsync(mode).ConfigureAwait(true);
            if (!result.Succeeded)
                _captureError = result.ErrorMessage ?? _loc[LocKeys.SettingsCaptureErrorTitle];
            return result.Succeeded;
        }
        catch (Exception ex)
        {
            _captureError = ex.Message;
            return false;
        }
        finally
        {
            _captureBusy = false;
            NotifyCapture();
        }
    }

    /// <summary>Persists the TUN options shown in the capture card.</summary>
    public async Task<bool> SaveCaptureOptionsAsync()
    {
        if (_captureControl is null || _captureBusy || !CanChangeCaptureOptions)
            return false;
        _captureBusy = true;
        _captureError = null;
        _captureSaved = false;
        NotifyCapture();
        try
        {
            CapturePreferences next = _captureControl.Preferences with
            {
                UseManagedNetstack = _useManagedNetstack,
                EnableIpv6 = _enableIpv6,
                RulesPath = _rulesPath.Trim(),
                DnsServers = _dnsServers.Trim(),
            };
            ClientCaptureControlResult result = await _captureControl.UpdateCapturePreferencesAsync(next).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _captureError = result.ErrorMessage ?? _loc[LocKeys.SettingsCaptureErrorTitle];
                return false;
            }
            _captureSaved = true;
            return true;
        }
        catch (Exception ex)
        {
            _captureError = ex.Message;
            return false;
        }
        finally
        {
            _captureBusy = false;
            NotifyCapture();
        }
    }

    /// <summary>Asks the platform for an elevated instance (UAC / pkexec / osascript).</summary>
    public async Task<bool> RequestElevationAsync()
    {
        if (_captureControl is null)
            return false;
        _elevationError = null;
        RaisePropertyChanged(nameof(HasElevationError));
        RaisePropertyChanged(nameof(ElevationErrorText));
        try
        {
            ElevationRequestResult result = await _captureControl.RequestElevationAsync().ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _elevationError = string.IsNullOrEmpty(result.ErrorMessage)
                    ? _loc[LocKeys.SettingsCaptureElevationButton]
                    : result.ErrorMessage;
                RaisePropertyChanged(nameof(HasElevationError));
                RaisePropertyChanged(nameof(ElevationErrorText));
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _elevationError = ex.Message;
            RaisePropertyChanged(nameof(HasElevationError));
            RaisePropertyChanged(nameof(ElevationErrorText));
            return false;
        }
    }

    private void NotifyCapture()
    {
        RaiseAllPropertiesChanged();
        SelectTunCommand.NotifyCanExecuteChanged();
        SelectSystemProxyCommand.NotifyCanExecuteChanged();
        SelectNoCaptureCommand.NotifyCanExecuteChanged();
        SaveCaptureOptionsCommand.NotifyCanExecuteChanged();
        ElevationCommand.NotifyCanExecuteChanged();
    }

    // ---- System proxy ----

    private bool UsesCoordinator => _sessionControl is not null;

    public bool HasProxyService => _proxy is not null;
    public SystemProxyStatus ProxyStatus => !UsesCoordinator
        ? _proxyState.Status
        : _proxy is null || !_sessionControl!.IsSystemProxySupported
            ? SystemProxyStatus.Unsupported
            : ComputeCoordinatorProxyStatus();

    private SystemProxyStatus ComputeCoordinatorProxyStatus()
    {
        ClientSessionSnapshot snapshot = _session.Snapshot;
        if (snapshot.CaptureState == ClientCaptureState.Failed)
            return SystemProxyStatus.Error;
        if (snapshot.Lifecycle == ClientLifecycleState.Error && snapshot.CaptureState != ClientCaptureState.Inactive)
            return SystemProxyStatus.Error;
        if (_controlFailure is not SystemProxyCaptureFailure.None and not SystemProxyCaptureFailure.Unsupported)
            return SystemProxyStatus.Error;
        if (snapshot.CaptureState is ClientCaptureState.Applying or ClientCaptureState.Restoring or ClientCaptureState.Active)
            return SystemProxyStatus.Enabled;
        if (snapshot.CaptureMode == ClientCaptureMode.SystemProxy)
            return SystemProxyStatus.Armed;
        return SystemProxyStatus.Disabled;
    }

    public bool IsProxyEnabled => !UsesCoordinator
        ? _proxyState.Status == SystemProxyStatus.Enabled
        : _session.Snapshot.CaptureMode == ClientCaptureMode.SystemProxy ||
          _session.Snapshot.CaptureState is ClientCaptureState.Applying or ClientCaptureState.Active or ClientCaptureState.Restoring;

    public bool IsProxySupported => _proxy is not null &&
        (UsesCoordinator ? _sessionControl!.IsSystemProxySupported : _proxyState.Status != SystemProxyStatus.Unsupported);

    public bool IsProxyBusy => _proxyBusy;
    private bool IsProxyTransitioning => UsesCoordinator &&
        _session.Snapshot.CaptureState is ClientCaptureState.Applying or ClientCaptureState.Restoring;
    private bool IsSessionTransitioning => UsesCoordinator &&
        _session.Snapshot.Lifecycle is ClientLifecycleState.Starting or ClientLifecycleState.Stopping or ClientLifecycleState.SwitchingCarrier;
    public bool IsProxyWorking => _proxyBusy || IsProxyTransitioning;

    public string ProxyStatusLabel => _loc[_proxyBusy || IsProxyTransitioning ? LocKeys.SettingsProxyBusy : ProxyStatus switch
    {
        SystemProxyStatus.Enabled => UsesCoordinator && _session.Snapshot.Lifecycle != ClientLifecycleState.Running
            ? LocKeys.SettingsProxyAppliedUnprotected
            : LocKeys.SettingsProxyEnabled,
        SystemProxyStatus.Armed => LocKeys.SettingsProxyArmed,
        SystemProxyStatus.Unsupported => LocKeys.SettingsProxyUnsupported,
        SystemProxyStatus.Error => LocKeys.SettingsProxyError,
        _ => LocKeys.SettingsProxyDisabled,
    }];

    public string ProxyActionLabel => _loc[IsProxyEnabled ? LocKeys.SettingsProxyDisable : LocKeys.SettingsProxyEnable];

    /// <summary>True only when a connected session has published a local proxy endpoint.</summary>
    public bool HasSessionEndpoint => TryGetSessionEndpoint(out _, out _);

    public bool CanEnableProxy => _proxy is not null && IsProxySupported && !_proxyBusy && !IsProxyTransitioning && !IsSessionTransitioning &&
        !IsProxyEnabled && (UsesCoordinator || HasSessionEndpoint);
    public bool CanDisableProxy => _proxy is not null && IsProxySupported && !_proxyBusy && !IsProxyTransitioning && !IsSessionTransitioning && IsProxyEnabled;
    public bool CanToggleProxy => CanEnableProxy || CanDisableProxy;
    public bool ShowProxyNeedsSession => !UsesCoordinator && _proxy is not null && IsProxySupported && !IsProxyEnabled && !HasSessionEndpoint;

    private string ComputeProxyStatusDetail()
    {
        if (_proxy is null)
            return _loc[LocKeys.SettingsProxyNoService];
        if (ProxyStatus == SystemProxyStatus.Unsupported)
            return _loc[LocKeys.SettingsProxyUnsupportedPlatform];
        if (UsesCoordinator)
        {
            if (_proxyBusy)
                return string.Empty;
            ClientSessionSnapshot snapshot = _session.Snapshot;
            if (ProxyStatus == SystemProxyStatus.Error)
                return _controlError ?? snapshot.CaptureError ?? snapshot.ErrorMessage ?? string.Empty;
            if (snapshot.CaptureState == ClientCaptureState.Active && snapshot.Lifecycle != ClientLifecycleState.Running)
                return _loc[LocKeys.SettingsProxyActiveNotProtected];
            if (ProxyStatus == SystemProxyStatus.Armed)
                return _loc[LocKeys.SettingsProxyArmedDetail];
            return string.Empty;
        }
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
    public bool HasProxyErrorDetail => UsesCoordinator
        ? ProxyStatus == SystemProxyStatus.Error && !string.IsNullOrEmpty(CoordinatorErrorDetail)
        : _proxyState.Failure != SystemProxyFailure.None && !string.IsNullOrEmpty(_proxyState.Detail);
    public string ProxyErrorDetail => UsesCoordinator
        ? (HasProxyErrorDetail ? CoordinatorErrorDetail! : string.Empty)
        : _proxyState.Failure == SystemProxyFailure.None ? string.Empty : _proxyState.Detail ?? string.Empty;
    private string? CoordinatorErrorDetail => _controlError ?? _session.Snapshot.CaptureError ?? _session.Snapshot.ErrorMessage;
    private string? CurrentProxyEndpoint
    {
        get
        {
            if (UsesCoordinator &&
                _session.Snapshot.CaptureState is (ClientCaptureState.Active or ClientCaptureState.Applying) &&
                _session.Snapshot.ProxyHost is { Length: > 0 } host &&
                _session.Snapshot.ProxyPort is { } port && port > 0)
            {
                return DisplayFormat.Endpoint(host, port);
            }

            return _proxyState.EndpointText;
        }
    }
    public string ProxyScopeNotice => _loc[LocKeys.SettingsProxyScopeNotice];

    public string ProxyEndpointText => CurrentProxyEndpoint ?? "—";
    public bool HasProxyEndpoint => CurrentProxyEndpoint is not null;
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
            if (UsesCoordinator && _session.Snapshot.CaptureState != ClientCaptureState.Failed &&
                _controlFailure == SystemProxyCaptureFailure.Unknown)
            {
                _controlFailure = SystemProxyCaptureFailure.None;
                _controlError = null;
            }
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
            if (UsesCoordinator)
            {
                _controlFailure = SystemProxyCaptureFailure.Unknown;
                _controlError = ex.Message;
            }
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
        if (UsesCoordinator)
        {
            if (enabled && !IsProxySupported)
                return;
            SetProxyBusy(true);
            try
            {
                ClientCaptureControlResult result = await _sessionControl!.SetSystemProxyEnabledAsync(enabled).ConfigureAwait(true);
                _controlFailure = result.Succeeded
                    ? SystemProxyCaptureFailure.None
                    : result.Failure == SystemProxyCaptureFailure.None
                        ? SystemProxyCaptureFailure.Unknown
                        : result.Failure;
                _controlError = result.Succeeded
                    ? null
                    : result.ErrorMessage ?? _session.Snapshot.CaptureError ?? _session.Snapshot.ErrorMessage;
            }
            catch (OperationCanceledException)
            {
                // The coordinator has already restored capture and stopped the engine before throwing.
                _controlFailure = SystemProxyCaptureFailure.None;
                _controlError = null;
            }
            catch (Exception ex)
            {
                _controlFailure = SystemProxyCaptureFailure.Unknown;
                _controlError = ex.Message;
            }
            finally
            {
                SetProxyBusy(false);
                RaiseAllPropertiesChanged();
            }

            return;
        }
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
        RaisePropertyChanged(nameof(IsProxyWorking));
        RaisePropertyChanged(nameof(ProxyStatusLabel));
        RaisePropertyChanged(nameof(CanEnableProxy));
        RaisePropertyChanged(nameof(CanDisableProxy));
        RaisePropertyChanged(nameof(CanToggleProxy));
        ToggleProxyCommand.NotifyCanExecuteChanged();
        RefreshProxyCommand.NotifyCanExecuteChanged();
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        ClientSessionSnapshot snapshot = _session.Snapshot;
        if (UsesCoordinator && !_proxyBusy && snapshot.Lifecycle != ClientLifecycleState.Error && snapshot.CaptureState != ClientCaptureState.Failed)
        {
            _controlFailure = SystemProxyCaptureFailure.None;
            _controlError = null;
        }

        RaisePropertyChanged(nameof(IsProxyEnabled));
        RaisePropertyChanged(nameof(IsProxySupported));
        RaisePropertyChanged(nameof(ProxyStatus));
        RaisePropertyChanged(nameof(ProxyStatusLabel));
        RaisePropertyChanged(nameof(ProxyActionLabel));
        RaisePropertyChanged(nameof(HasSessionEndpoint));
        RaisePropertyChanged(nameof(CanEnableProxy));
        RaisePropertyChanged(nameof(CanDisableProxy));
        RaisePropertyChanged(nameof(CanToggleProxy));
        RaisePropertyChanged(nameof(ShowProxyNeedsSession));
        RaisePropertyChanged(nameof(ProxyStatusDetail));
        RaisePropertyChanged(nameof(HasProxyStatusDetail));
        RaisePropertyChanged(nameof(HasProxyErrorDetail));
        RaisePropertyChanged(nameof(ProxyErrorDetail));
        RaisePropertyChanged(nameof(ProxyEndpointText));
        RaisePropertyChanged(nameof(HasProxyEndpoint));
        RaisePropertyChanged(nameof(IsProxyWorking));
        ToggleProxyCommand.NotifyCanExecuteChanged();
        RefreshProxyCommand.NotifyCanExecuteChanged();
        NotifyCapture();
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

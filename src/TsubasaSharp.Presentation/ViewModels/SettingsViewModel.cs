using System.Globalization;
using System.Runtime.CompilerServices;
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

/// <summary>One DNS transport choice for the TUN capture settings card.</summary>
public sealed class DnsProtocolOptionViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public DnsProtocolOptionViewModel(LocalizationService loc, CaptureDnsProtocol protocol)
    {
        _loc = loc;
        Protocol = protocol;
    }

    public CaptureDnsProtocol Protocol { get; }

    public string Label => _loc[Protocol switch
    {
        CaptureDnsProtocol.Doh => LocKeys.SettingsCaptureDnsProtocolDoh,
        CaptureDnsProtocol.Dot => LocKeys.SettingsCaptureDnsProtocolDot,
        CaptureDnsProtocol.Tcp => LocKeys.SettingsCaptureDnsTransportTcp,
        _ => LocKeys.SettingsCaptureDnsProtocolUdp,
    }];

    internal void RefreshLocalized() => RaisePropertyChanged(nameof(Label));
    public override string ToString() => Label;
}

/// <summary>UI state of the user-triggered update action on the settings page.</summary>
public enum UpdateUiStatus
{
    Idle,
    Checking,
    UpToDate,
    Available,
    NoReleaseForPlatform,
    Downloading,
    Staged,
    Error,
}

/// <summary>Settings page: language, theme, update staging, system proxy control, and app information.</summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly LocalizationService _loc;
    private readonly IUiPreferencesStore _preferences;
    private readonly ISystemProxyService? _proxy;
    private readonly IClientSessionService _session;
    private readonly ISystemProxySessionControl? _sessionControl;
    private readonly ICaptureModeSessionControl? _captureControl;
    private readonly AppInfo _appInfo;
    private readonly IUpdateService? _updateService;

    private ThemePreference _theme;
    private LocaleOption _selectedLanguageOption;
    private ThemeOptionViewModel _selectedThemeOption;
    private SystemProxyStateView _proxyState = SystemProxyStateView.UnsupportedView;
    private bool _proxyBusy;
    private SystemProxyCaptureFailure _controlFailure = SystemProxyCaptureFailure.None;
    private string? _controlError;
    private string? _preferencesErrorKey;
    private string? _preferencesErrorDetail;
    private UpdateUiStatus _updateStatus = UpdateUiStatus.Idle;
    private UpdateServiceError _updateError = UpdateServiceError.None;
    private string _updateCurrentVersion = string.Empty;
    private string? _updateLatestVersion;
    private string? _updateStagedPath;
    private bool _updateFolderOpenError;
    private int _updateDownloadPercent;
    private bool _updateBusy;
    private CancellationTokenSource? _updateCts;
    private bool _disposed;

    public SettingsViewModel(
        LocalizationService loc,
        IUiPreferencesStore preferences,
        ISystemProxyService? proxy,
        IClientSessionService session,
        AppInfo appInfo,
        ISystemProxySessionControl? sessionControl = null,
        IUpdateService? updateService = null)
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
        _updateService = updateService;
        _updateCurrentVersion = appInfo.Version;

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
        DnsProtocolOptions =
        [
            new(loc, CaptureDnsProtocol.Udp),
            new(loc, CaptureDnsProtocol.Doh),
            new(loc, CaptureDnsProtocol.Dot),
            new(loc, CaptureDnsProtocol.Tcp),
        ];
        _selectedDnsProtocolOption = DnsProtocolOptions[0];

        ToggleProxyCommand = new AsyncRelayCommand(ToggleProxyAsync, () => CanToggleProxy);
        RefreshProxyCommand = new AsyncRelayCommand(RefreshProxyStatusAsync, () => _proxy is not null && !_proxyBusy && !IsProxyTransitioning && !IsSessionTransitioning);
        SelectTunCommand = new AsyncRelayCommand(() => SelectCaptureModeAsync(ClientCaptureMode.Tun), () => CanChangeCaptureMode && IsTunAvailable);
        SelectSystemProxyCommand = new AsyncRelayCommand(() => SelectCaptureModeAsync(ClientCaptureMode.SystemProxy), () => CanChangeCaptureMode);
        SelectNoCaptureCommand = new AsyncRelayCommand(() => SelectCaptureModeAsync(ClientCaptureMode.None), () => CanChangeCaptureMode);
        SaveCaptureOptionsCommand = new AsyncRelayCommand(SaveCaptureOptionsAsync, () => CanChangeCaptureOptions);
        ToggleCaptureAdvancedCommand = new RelayCommand(ToggleCaptureAdvanced, () => HasCaptureControl && IsCaptureTun);
        ElevationCommand = new AsyncRelayCommand(RequestElevationAsync, () => CanRequestElevation);

        if (_captureControl is not null)
        {
            CapturePreferences capture = _captureControl.Preferences;
            _useManagedNetstack = capture.UseManagedNetstack;
            _enableIpv6 = capture.EnableIpv6;
            _rulesPath = capture.RulesPath;
            _dnsServers = capture.DnsServers;
            _dnsProtocol = Enum.IsDefined(capture.DnsProtocol) ? capture.DnsProtocol : CaptureDnsProtocol.Udp;
            _dohUrl = capture.DohUrl ?? string.Empty;
            _dotHost = capture.DotHost ?? string.Empty;
            _dnsBootstrap = capture.DnsBootstrap ?? string.Empty;
            _dnsServerName = capture.DnsServerName ?? string.Empty;
            _createWintunAdapter = capture.CreateWintunAdapter;
            _ruleManifestPath = capture.RuleManifestPath ?? string.Empty;
            _dotPortText = capture.DotPort is int dotPort ? dotPort.ToString(CultureInfo.InvariantCulture) : string.Empty;
            _relayIp = capture.RelayIp ?? string.Empty;
            _mtuText = (capture.Mtu is >= TunOptionValidation.MinimumMtu and <= TunOptionValidation.MaximumMtu
                ? capture.Mtu : TunOptionValidation.DefaultMtu).ToString(CultureInfo.InvariantCulture);
            _interfaceName = string.IsNullOrWhiteSpace(capture.InterfaceName) ? TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform) : capture.InterfaceName;
            _systemDnsServers = capture.SystemDnsServers ?? string.Empty;
            _useResolvconfBackend = capture.LinuxDnsBackend == TunLinuxDnsBackend.Resolvconf;
            _journalPath = capture.JournalPath ?? string.Empty;
            _wintunDllPath = capture.WintunDllPath ?? string.Empty;
            _selectedDnsProtocolOption = DnsProtocolOptions.First(o => o.Protocol == _dnsProtocol);
            _isCaptureAdvancedOpen = HasInvalidStoredCapturePreferences;
        }

        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync, () => CanCheckForUpdates);
        DownloadUpdateCommand = new AsyncRelayCommand(DownloadUpdateAsync, () => CanDownloadUpdate);
        CancelUpdateCommand = new RelayCommand(CancelUpdate, () => CanCancelUpdate);
        OpenUpdateFolderCommand = new RelayCommand(OpenUpdateFolder, () => CanOpenUpdateFolder);

        _session.Changed += OnSessionChanged;
        _loc.LanguageChanged += OnLanguageChanged;
    }

    public IReadOnlyList<LocaleOption> LanguageOptions => LocalizationService.Locales;
    public IReadOnlyList<ThemeOptionViewModel> ThemeOptions { get; }
    public IReadOnlyList<DnsProtocolOptionViewModel> DnsProtocolOptions { get; }

    public AsyncRelayCommand ToggleProxyCommand { get; }
    public AsyncRelayCommand RefreshProxyCommand { get; }
    public AsyncRelayCommand SelectTunCommand { get; }
    public AsyncRelayCommand SelectSystemProxyCommand { get; }
    public AsyncRelayCommand SelectNoCaptureCommand { get; }
    public AsyncRelayCommand SaveCaptureOptionsCommand { get; }
    public RelayCommand ToggleCaptureAdvancedCommand { get; }
    public AsyncRelayCommand ElevationCommand { get; }
    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public AsyncRelayCommand DownloadUpdateCommand { get; }
    public RelayCommand CancelUpdateCommand { get; }
    public RelayCommand OpenUpdateFolderCommand { get; }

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
    private CaptureDnsProtocol _dnsProtocol = CaptureDnsProtocol.Udp;
    private string _dohUrl = string.Empty;
    private string _dotHost = string.Empty;
    private string _dnsBootstrap = string.Empty;
    private string _dnsServerName = string.Empty;
    private bool _createWintunAdapter;
    private string _ruleManifestPath = string.Empty;
    private string _dotPortText = string.Empty;
    private string _relayIp = string.Empty;
    private string _mtuText = TunOptionValidation.DefaultMtu.ToString(CultureInfo.InvariantCulture);
    private string _interfaceName = TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform);
    private string _systemDnsServers = string.Empty;
    private bool _useResolvconfBackend;
    private string _journalPath = string.Empty;
    private string _wintunDllPath = string.Empty;
    private DnsProtocolOptionViewModel _selectedDnsProtocolOption;
    private bool _isCaptureAdvancedOpen;

    public bool HasCaptureControl => _captureControl is not null;
    /// <summary>Whether this desktop platform has a TUN host (Windows, Linux and macOS).</summary>
    public bool IsTunAvailable => _captureControl?.IsTunSupported ?? false;
    public bool IsCaptureTun => _captureControl?.Preferences.Mode == ClientCaptureMode.Tun;
    public bool IsCaptureSystemProxy => _captureControl?.Preferences.Mode == ClientCaptureMode.SystemProxy;
    public bool IsCaptureNone => _captureControl?.Preferences.Mode == ClientCaptureMode.None;
    public bool IsCaptureTunSelected => HasCaptureControl && IsCaptureTun;
    public bool IsElevated => _captureControl?.IsElevated ?? false;
    /// <summary>An existing capture.json was unreadable or invalid; saving valid options replaces it and clears this state.</summary>
    public bool HasInvalidStoredCapturePreferences => _captureControl?.HasInvalidStoredPreferences ?? false;
    public bool NeedsElevation => IsCaptureTunSelected && !IsElevated && !HasInvalidStoredCapturePreferences;
    public bool HasElevationError => !string.IsNullOrEmpty(_elevationError);
    public string ElevationErrorText => _elevationError ?? string.Empty;
    public bool IsCaptureBusy => _captureBusy;
    public bool HasCaptureError => !string.IsNullOrEmpty(_captureError);
    public string CaptureErrorText => _captureError ?? string.Empty;
    public bool CaptureSaved => _captureSaved;
    /// <summary>Optional TUN tuning stays collapsed until requested, or immediately when stored options need review.</summary>
    public bool IsCaptureAdvancedOpen => _isCaptureAdvancedOpen;
    public string CaptureAdvancedToggleLabel => _loc[_isCaptureAdvancedOpen ? LocKeys.SettingsCaptureAdvancedHide : LocKeys.SettingsCaptureAdvancedShow];
    public string CaptureAdvancedHint => _loc[LocKeys.SettingsCaptureAdvancedHint];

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

    /// <summary>Selected TUN DNS transport; mirrored as an enum property and as a selector option.</summary>
    public CaptureDnsProtocol DnsProtocol
    {
        get => _dnsProtocol;
        set => SetDnsProtocol(value);
    }

    /// <summary>Alias for <see cref="DnsProtocol"/> used by tests and imperative callers.</summary>
    public CaptureDnsProtocol SelectedDnsProtocol
    {
        get => _dnsProtocol;
        set => SetDnsProtocol(value);
    }

    public DnsProtocolOptionViewModel SelectedDnsProtocolOption
    {
        get => _selectedDnsProtocolOption;
        set
        {
            if (value is not null) SetDnsProtocol(value.Protocol);
        }
    }

    public bool IsDnsProtocolUdp => _dnsProtocol == CaptureDnsProtocol.Udp;
    public bool IsDnsProtocolDoh => _dnsProtocol == CaptureDnsProtocol.Doh;
    public bool IsDnsProtocolDot => _dnsProtocol == CaptureDnsProtocol.Dot;
    public bool IsDnsProtocolTcp => _dnsProtocol == CaptureDnsProtocol.Tcp;
    /// <summary>Plain UDP and plain TCP accept a comma-separated DNS server list; encrypted modes use their own endpoint fields.</summary>
    public bool ShowDnsServers => IsDnsProtocolUdp || IsDnsProtocolTcp;
    public bool ShowDohUrl => IsDnsProtocolDoh;
    public bool ShowDotHost => IsDnsProtocolDot;
    public bool ShowDotPort => IsDnsProtocolDot;
    public bool ShowEncryptedDnsOptions => IsDnsProtocolDoh || IsDnsProtocolDot;
    /// <summary>Linux-only controls are hidden elsewhere; values remain persisted so all heads share one XAML.</summary>
    public bool IsLinuxHost => OperatingSystem.IsLinux();
    public bool IsWindowsHost => OperatingSystem.IsWindows();

    public string DohUrl
    {
        get => _dohUrl;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_dohUrl, next, StringComparison.Ordinal)) return;
            _dohUrl = next;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public string DotHost
    {
        get => _dotHost;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_dotHost, next, StringComparison.Ordinal)) return;
            _dotHost = next;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public string DnsBootstrap
    {
        get => _dnsBootstrap;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_dnsBootstrap, next, StringComparison.Ordinal)) return;
            _dnsBootstrap = next;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public string DnsServerName
    {
        get => _dnsServerName;
        set
        {
            string next = value ?? string.Empty;
            if (string.Equals(_dnsServerName, next, StringComparison.Ordinal)) return;
            _dnsServerName = next;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public bool IsWintunAdapterOptionAvailable => IsTunAvailable && OperatingSystem.IsWindows();

    public bool CreateWintunAdapter
    {
        get => _createWintunAdapter;
        set
        {
            if (_createWintunAdapter == value) return;
            _createWintunAdapter = value;
            _captureSaved = false;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CaptureSaved));
        }
    }

    public string RuleManifestPath { get => _ruleManifestPath; set => SetCaptureField(ref _ruleManifestPath, value ?? string.Empty); }
    public string DotPortText { get => _dotPortText; set => SetCaptureField(ref _dotPortText, value ?? string.Empty); }
    public string RelayIp { get => _relayIp; set => SetCaptureField(ref _relayIp, value ?? string.Empty); }
    public string MtuText { get => _mtuText; set => SetCaptureField(ref _mtuText, value ?? string.Empty); }
    public string InterfaceName { get => _interfaceName; set => SetCaptureField(ref _interfaceName, value ?? string.Empty); }
    public string SystemDnsServers { get => _systemDnsServers; set => SetCaptureField(ref _systemDnsServers, value ?? string.Empty); }
    public bool UseResolvconfBackend { get => _useResolvconfBackend; set => SetCaptureField(ref _useResolvconfBackend, value); }
    public string JournalPath { get => _journalPath; set => SetCaptureField(ref _journalPath, value ?? string.Empty); }
    public string WintunDllPath { get => _wintunDllPath; set => SetCaptureField(ref _wintunDllPath, value ?? string.Empty); }

    private bool SetCaptureField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName)) return false;
        _captureSaved = false;
        RaisePropertyChanged(nameof(CaptureSaved));
        return true;
    }

    private void SetDnsProtocol(CaptureDnsProtocol protocol)
    {
        if (!Enum.IsDefined(protocol) || _dnsProtocol == protocol) return;
        _dnsProtocol = protocol;
        _selectedDnsProtocolOption = DnsProtocolOptions.First(o => o.Protocol == protocol);
        _captureSaved = false;
        RaisePropertyChanged(nameof(DnsProtocol));
        RaisePropertyChanged(nameof(SelectedDnsProtocol));
        RaisePropertyChanged(nameof(SelectedDnsProtocolOption));
        RaisePropertyChanged(nameof(IsDnsProtocolUdp));
        RaisePropertyChanged(nameof(IsDnsProtocolDoh));
        RaisePropertyChanged(nameof(IsDnsProtocolDot));
        RaisePropertyChanged(nameof(IsDnsProtocolTcp));
        RaisePropertyChanged(nameof(ShowDnsServers));
        RaisePropertyChanged(nameof(ShowDohUrl));
        RaisePropertyChanged(nameof(ShowDotHost));
        RaisePropertyChanged(nameof(ShowDotPort));
        RaisePropertyChanged(nameof(ShowEncryptedDnsOptions));
        RaisePropertyChanged(nameof(CaptureSaved));
    }

    public bool CanChangeCaptureMode => _captureControl is not null && !_captureBusy && !IsCaptureLive;
    public bool CanChangeCaptureOptions => CanChangeCaptureMode && IsCaptureTun;
    public bool CanRequestElevation => HasCaptureControl && NeedsElevation && !_captureBusy;
    private bool IsCaptureLive => _session.Snapshot.State is ClientConnectionState.Connecting or ClientConnectionState.Connected;

    /// <summary>Expands or collapses optional TUN settings without changing any draft value.</summary>
    public void ToggleCaptureAdvanced()
    {
        if (_captureControl is null || !IsCaptureTun)
            return;
        _isCaptureAdvancedOpen = !_isCaptureAdvancedOpen;
        RaisePropertyChanged(nameof(IsCaptureAdvancedOpen));
        RaisePropertyChanged(nameof(CaptureAdvancedToggleLabel));
    }

    /// <summary>Selects TUN, system proxy, or no capture and persists the choice.</summary>
    public async Task<bool> SelectCaptureModeAsync(ClientCaptureMode mode)
    {
        if (_captureControl is null || _captureBusy || !CanChangeCaptureMode)
            return false;
        if (mode == ClientCaptureMode.Tun && !IsTunAvailable)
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
                DnsProtocol = _dnsProtocol,
                DohUrl = _dohUrl.Trim(),
                DotHost = _dotHost.Trim(),
                DotPort = ParseSelectedDotPort(),
                DnsBootstrap = _dnsBootstrap.Trim(),
                DnsServerName = _dnsServerName.Trim(),
                CreateWintunAdapter = _createWintunAdapter,
                RuleManifestPath = _ruleManifestPath.Trim(),
                RelayIp = _relayIp.Trim(),
                Mtu = TunOptionValidation.ParseMtu(_mtuText),
                InterfaceName = _interfaceName.Trim(),
                SystemDnsServers = _systemDnsServers.Trim(),
                LinuxDnsBackend = IsLinuxHost && _useResolvconfBackend ? TunLinuxDnsBackend.Resolvconf : TunLinuxDnsBackend.Resolvectl,
                JournalPath = _journalPath.Trim(),
                WintunDllPath = _wintunDllPath.Trim(),
            };
            CapturePreferences normalized;
            try
            {
                normalized = next.Normalize();
            }
            catch (ArgumentException ex) when (ex.ParamName is nameof(CapturePreferences.DohUrl) or nameof(CapturePreferences.DotHost) or nameof(CapturePreferences.DnsBootstrap) or nameof(CapturePreferences.DnsServerName))
            {
                _captureError = _loc[LocKeys.SettingsCaptureDnsInvalid];
                return false;
            }
            catch (ArgumentException ex)
            {
                _captureError = ex.Message;
                return false;
            }
            ClientCaptureControlResult result = await _captureControl.UpdateCapturePreferencesAsync(normalized).ConfigureAwait(true);
            if (!result.Succeeded)
            {
                _captureError = result.ErrorMessage ?? _loc[LocKeys.SettingsCaptureErrorTitle];
                return false;
            }
            // Reflect the normalized values that were actually persisted (trimmed fields and
            // comma-separated bootstrap addresses and platform-specific interface names) without
            // marking the form dirty. Read the persisted copy: the service may have applied a
            // platform mapping such as the legacy macOS tsubasa0 -> utun migration.
            CapturePreferences persisted = _captureControl.Preferences;
            _useManagedNetstack = persisted.UseManagedNetstack;
            _enableIpv6 = persisted.EnableIpv6;
            _rulesPath = persisted.RulesPath;
            _dnsServers = persisted.DnsServers;
            _dnsProtocol = persisted.DnsProtocol;
            _dohUrl = persisted.DohUrl;
            _dotHost = persisted.DotHost;
            _dnsBootstrap = persisted.DnsBootstrap;
            _dnsServerName = persisted.DnsServerName;
            _createWintunAdapter = persisted.CreateWintunAdapter;
            _ruleManifestPath = persisted.RuleManifestPath;
            _dotPortText = persisted.DotPort is int normalizedPort ? normalizedPort.ToString(CultureInfo.InvariantCulture) : string.Empty;
            _relayIp = persisted.RelayIp;
            _mtuText = persisted.Mtu.ToString(CultureInfo.InvariantCulture);
            _interfaceName = persisted.InterfaceName;
            _systemDnsServers = persisted.SystemDnsServers;
            _useResolvconfBackend = persisted.LinuxDnsBackend == TunLinuxDnsBackend.Resolvconf;
            _journalPath = persisted.JournalPath;
            _wintunDllPath = persisted.WintunDllPath;
            _selectedDnsProtocolOption = DnsProtocolOptions.First(o => o.Protocol == _dnsProtocol);
            _captureSaved = true;
            return true;
        }
        catch (ArgumentException ex)
        {
            _captureError = ex.Message;
            return false;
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

    /// <summary>Only the visible DoT port is validated strictly; an invalid draft is dropped while another transport is selected.</summary>
    private int? ParseSelectedDotPort()
    {
        if (IsDnsProtocolDot) return TunOptionValidation.ParseDotPort(_dotPortText);
        string trimmed = _dotPortText.Trim();
        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535
            ? port
            : null;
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
                    ? _loc[LocKeys.SettingsCaptureElevationErrorTitle]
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
        ToggleCaptureAdvancedCommand.NotifyCanExecuteChanged();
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

    // ---- Updates (user initiated only; staging never installs) ----

    public bool HasUpdateService => _updateService is not null;
    public UpdateUiStatus UpdateStatus => _updateStatus;
    public bool IsUpdateBusy => _updateBusy;
    public bool IsUpdateChecking => _updateBusy && _updateStatus == UpdateUiStatus.Checking;
    public bool IsUpdateDownloading => _updateBusy && _updateStatus == UpdateUiStatus.Downloading;
    public int UpdateDownloadPercent => _updateDownloadPercent;

    public string UpdateStatusTitle => _updateStatus switch
    {
        UpdateUiStatus.Idle => _loc[LocKeys.SettingsUpdateStatusIdle],
        UpdateUiStatus.Checking => _loc[LocKeys.SettingsUpdateStatusChecking],
        UpdateUiStatus.UpToDate => _loc[LocKeys.SettingsUpdateStatusUpToDate],
        UpdateUiStatus.Available => _loc[LocKeys.SettingsUpdateStatusAvailable],
        UpdateUiStatus.NoReleaseForPlatform => _loc[LocKeys.SettingsUpdateStatusNoRelease],
        UpdateUiStatus.Downloading => _loc.Format(LocKeys.SettingsUpdateStatusDownloading, _updateDownloadPercent),
        UpdateUiStatus.Staged => _loc[LocKeys.SettingsUpdateStatusStaged],
        _ => _loc[LocKeys.SettingsUpdateStatusError],
    };

    public string UpdateStatusDetail => _updateStatus switch
    {
        UpdateUiStatus.Idle => _loc[LocKeys.SettingsUpdateDetailIdle],
        UpdateUiStatus.UpToDate => _loc[LocKeys.SettingsUpdateDetailUpToDate],
        UpdateUiStatus.Available => _loc[LocKeys.SettingsUpdateDetailAvailable],
        UpdateUiStatus.NoReleaseForPlatform => _loc[LocKeys.SettingsUpdateDetailNoRelease],
        UpdateUiStatus.Staged => _loc[LocKeys.SettingsUpdateDetailStaged],
        _ => string.Empty,
    };

    public bool HasUpdateDetail => UpdateStatusDetail.Length > 0;
    public bool HasUpdateError => _updateStatus == UpdateUiStatus.Error;
    public string UpdateErrorText => HasUpdateError ? _loc[UpdateErrorKey(_updateError)] : string.Empty;
    public string UpdateCurrentVersionText => _updateCurrentVersion;
    public string UpdateLatestVersionText => _updateLatestVersion ?? string.Empty;
    public bool HasUpdateLatestVersion => !string.IsNullOrEmpty(_updateLatestVersion);
    public string UpdateStagedPath => _updateStagedPath ?? string.Empty;
    public bool HasUpdateStagedPath => _updateStatus == UpdateUiStatus.Staged && !string.IsNullOrEmpty(_updateStagedPath);
    public bool HasUpdateFolderOpenError => HasUpdateStagedPath && _updateFolderOpenError;
    public string UpdateFolderOpenErrorText => HasUpdateFolderOpenError ? _loc[LocKeys.SettingsUpdateFolderOpenError] : string.Empty;
    public bool ShowDownloadUpdate => _updateService is not null &&
        _updateStatus is UpdateUiStatus.Available or UpdateUiStatus.Downloading;
    public bool CanCheckForUpdates => _updateService is not null && !_updateBusy && !_disposed;
    public bool CanDownloadUpdate => _updateService is not null && !_updateBusy && !_disposed &&
        _updateStatus == UpdateUiStatus.Available;
    public bool CanCancelUpdate => !_disposed && _updateBusy;
    public bool CanOpenUpdateFolder => _updateService is not null && !_updateBusy && !_disposed &&
        _updateStatus == UpdateUiStatus.Staged && !string.IsNullOrEmpty(_updateStagedPath);

    /// <summary>Checks the signed feed only when invoked by the user. Never starts from initialization.</summary>
    public async Task CheckForUpdatesAsync()
    {
        IUpdateService? service = _updateService;
        if (service is null || _disposed || _updateBusy)
            return;

        CancellationTokenSource cts = BeginUpdateOperation(UpdateUiStatus.Checking, clearLatestVersion: true);
        try
        {
            UpdateCheckInfo result = await service.CheckAsync(cts.Token).ConfigureAwait(true);
            if (!IsCurrentUpdateOperation(cts))
                return;
            ApplyCheckResult(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (IsCurrentUpdateOperation(cts))
                ApplyCheckCancelled();
        }
        catch (Exception)
        {
            if (IsCurrentUpdateOperation(cts))
                ApplyUpdateError(UpdateServiceError.Unexpected);
        }
        finally
        {
            EndUpdateOperation(cts);
        }
    }

    /// <summary>Downloads and verifies/stages an update, only while an Available result is shown.</summary>
    public async Task DownloadUpdateAsync()
    {
        IUpdateService? service = _updateService;
        if (service is null || _disposed || _updateBusy || _updateStatus != UpdateUiStatus.Available)
            return;

        CancellationTokenSource cts = BeginUpdateOperation(UpdateUiStatus.Downloading, clearLatestVersion: false);
        try
        {
            var progress = new InlineUpdateProgress(value => OnUpdateProgress(cts, value));
            UpdateStageInfo result = await service.StageAsync(progress, cts.Token).ConfigureAwait(true);
            if (!IsCurrentUpdateOperation(cts))
                return;
            if (result.Status == UpdateUiStageStatus.Error && result.Error == UpdateServiceError.Cancelled)
                ApplyDownloadCancelled();
            else
                ApplyStageResult(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (IsCurrentUpdateOperation(cts))
                ApplyDownloadCancelled();
        }
        catch (Exception)
        {
            if (IsCurrentUpdateOperation(cts))
                ApplyUpdateError(UpdateServiceError.Unexpected);
        }
        finally
        {
            EndUpdateOperation(cts);
        }
    }

    /// <summary>Requests cancellation of the current check or staging operation; state settles when it returns.</summary>
    public void CancelUpdate()
    {
        try
        {
            _updateCts?.Cancel();
        }
        catch (Exception)
        {
            // Cancellation is best-effort; the operation still owns its own completion state.
        }
    }

    /// <summary>Opens only the folder of the currently displayed verified staged archive; never runs its contents.</summary>
    public void OpenUpdateFolder()
    {
        IUpdateService? service = _updateService;
        string? stagedPath = _updateStagedPath;
        if (service is null || _disposed || _updateBusy || _updateStatus != UpdateUiStatus.Staged ||
            string.IsNullOrEmpty(stagedPath))
            return;

        bool opened;
        try
        {
            opened = service.OpenStagedUpdateFolder(stagedPath);
        }
        catch (Exception)
        {
            opened = false;
        }
        if (_disposed || _updateStatus != UpdateUiStatus.Staged ||
            !string.Equals(stagedPath, _updateStagedPath, StringComparison.Ordinal))
            return;

        _updateFolderOpenError = !opened;
        RaisePropertyChanged(nameof(HasUpdateFolderOpenError));
        RaisePropertyChanged(nameof(UpdateFolderOpenErrorText));
    }

    private CancellationTokenSource BeginUpdateOperation(UpdateUiStatus status, bool clearLatestVersion)
    {
        var cts = new CancellationTokenSource();
        _updateCts = cts;
        _updateStatus = status;
        _updateBusy = true;
        _updateError = UpdateServiceError.None;
        _updateDownloadPercent = 0;
        _updateStagedPath = null;
        _updateFolderOpenError = false;
        if (clearLatestVersion)
            _updateLatestVersion = null;
        RaiseUpdateStateChanged();
        return cts;
    }

    private void EndUpdateOperation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_updateCts, cts))
        {
            _updateCts = null;
            _updateBusy = false;
            if (!_disposed)
            {
                if (_updateStatus is UpdateUiStatus.Checking or UpdateUiStatus.Downloading)
                    ApplyUpdateError(UpdateServiceError.Unexpected);
                RaiseUpdateStateChanged();
            }
        }

        cts.Dispose();
    }

    private bool IsCurrentUpdateOperation(CancellationTokenSource cts) =>
        !_disposed && ReferenceEquals(_updateCts, cts);

    private void OnUpdateProgress(CancellationTokenSource cts, UpdateDownloadProgressInfo progress)
    {
        if (!IsCurrentUpdateOperation(cts) || _updateStatus != UpdateUiStatus.Downloading)
            return;
        int percent = (int)Math.Clamp(Math.Floor(progress.Percent), 0, 100);
        if (percent == _updateDownloadPercent)
            return;
        _updateDownloadPercent = percent;
        RaisePropertyChanged(nameof(UpdateDownloadPercent));
        RaisePropertyChanged(nameof(UpdateStatusTitle));
    }

    private void ApplyCheckResult(UpdateCheckInfo result)
    {
        if (!string.IsNullOrWhiteSpace(result.CurrentVersion))
            _updateCurrentVersion = result.CurrentVersion;
        if (!Enum.IsDefined(result.Status))
        {
            ApplyUpdateError(UpdateServiceError.Unexpected);
            return;
        }

        switch (result.Status)
        {
            case UpdateUiCheckStatus.UpToDate:
                _updateStatus = UpdateUiStatus.UpToDate;
                break;
            case UpdateUiCheckStatus.Available:
                _updateStatus = UpdateUiStatus.Available;
                break;
            case UpdateUiCheckStatus.NoReleaseForPlatform:
                _updateStatus = UpdateUiStatus.NoReleaseForPlatform;
                break;
            default:
                ApplyUpdateError(result.Error);
                return;
        }

        _updateError = UpdateServiceError.None;
        _updateLatestVersion = result.LatestVersion;
        _updateStagedPath = null;
        _updateFolderOpenError = false;
        _updateDownloadPercent = 0;
    }

    private void ApplyStageResult(UpdateStageInfo result)
    {
        if (!string.IsNullOrWhiteSpace(result.CurrentVersion))
            _updateCurrentVersion = result.CurrentVersion;
        if (!Enum.IsDefined(result.Status))
        {
            ApplyUpdateError(UpdateServiceError.Unexpected);
            return;
        }

        switch (result.Status)
        {
            case UpdateUiStageStatus.Staged:
                _updateStatus = UpdateUiStatus.Staged;
                _updateDownloadPercent = 100;
                _updateStagedPath = string.IsNullOrWhiteSpace(result.StagedPath) ? null : result.StagedPath;
                if (!string.IsNullOrEmpty(result.LatestVersion))
                    _updateLatestVersion = result.LatestVersion;
                break;
            case UpdateUiStageStatus.UpToDate:
                _updateStatus = UpdateUiStatus.UpToDate;
                _updateDownloadPercent = 0;
                _updateStagedPath = null;
                _updateLatestVersion = result.LatestVersion;
                break;
            case UpdateUiStageStatus.NoReleaseForPlatform:
                _updateStatus = UpdateUiStatus.NoReleaseForPlatform;
                _updateDownloadPercent = 0;
                _updateStagedPath = null;
                _updateLatestVersion = result.LatestVersion;
                break;
            default:
                ApplyUpdateError(result.Error);
                return;
        }

        _updateError = UpdateServiceError.None;
        _updateFolderOpenError = false;
    }

    private void ApplyCheckCancelled()
    {
        _updateStatus = UpdateUiStatus.Idle;
        _updateError = UpdateServiceError.None;
        _updateLatestVersion = null;
        _updateStagedPath = null;
        _updateFolderOpenError = false;
        _updateDownloadPercent = 0;
    }

    private void ApplyDownloadCancelled()
    {
        _updateStatus = UpdateUiStatus.Available;
        _updateError = UpdateServiceError.None;
        _updateStagedPath = null;
        _updateFolderOpenError = false;
        _updateDownloadPercent = 0;
    }

    private void ApplyUpdateError(UpdateServiceError error)
    {
        _updateStatus = UpdateUiStatus.Error;
        _updateError = error == UpdateServiceError.None || !Enum.IsDefined(error)
            ? UpdateServiceError.Unexpected
            : error;
        _updateLatestVersion = null;
        _updateStagedPath = null;
        _updateFolderOpenError = false;
        _updateDownloadPercent = 0;
    }

    private static string UpdateErrorKey(UpdateServiceError error) => error switch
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

    private void RaiseUpdateStateChanged()
    {
        RaisePropertyChanged(nameof(UpdateStatus));
        RaisePropertyChanged(nameof(UpdateStatusTitle));
        RaisePropertyChanged(nameof(UpdateStatusDetail));
        RaisePropertyChanged(nameof(HasUpdateDetail));
        RaisePropertyChanged(nameof(HasUpdateError));
        RaisePropertyChanged(nameof(UpdateErrorText));
        RaisePropertyChanged(nameof(UpdateCurrentVersionText));
        RaisePropertyChanged(nameof(UpdateLatestVersionText));
        RaisePropertyChanged(nameof(HasUpdateLatestVersion));
        RaisePropertyChanged(nameof(UpdateStagedPath));
        RaisePropertyChanged(nameof(HasUpdateStagedPath));
        RaisePropertyChanged(nameof(HasUpdateFolderOpenError));
        RaisePropertyChanged(nameof(UpdateFolderOpenErrorText));
        RaisePropertyChanged(nameof(UpdateDownloadPercent));
        RaisePropertyChanged(nameof(IsUpdateBusy));
        RaisePropertyChanged(nameof(IsUpdateChecking));
        RaisePropertyChanged(nameof(IsUpdateDownloading));
        RaisePropertyChanged(nameof(ShowDownloadUpdate));
        RaisePropertyChanged(nameof(CanCheckForUpdates));
        RaisePropertyChanged(nameof(CanDownloadUpdate));
        RaisePropertyChanged(nameof(CanCancelUpdate));
        RaisePropertyChanged(nameof(CanOpenUpdateFolder));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        DownloadUpdateCommand.NotifyCanExecuteChanged();
        CancelUpdateCommand.NotifyCanExecuteChanged();
        OpenUpdateFolderCommand.NotifyCanExecuteChanged();
    }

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
        foreach (DnsProtocolOptionViewModel option in DnsProtocolOptions)
            option.RefreshLocalized();
        RaiseAllPropertiesChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _updateStagedPath = null;
        _updateFolderOpenError = false;
        try
        {
            // Do not dispose the token source here: the in-flight operation disposes it in its own finally.
            _updateCts?.Cancel();
        }
        catch (Exception)
        {
            // The service is still disposed below even if cancellation observers fail.
        }
        _session.Changed -= OnSessionChanged;
        _loc.LanguageChanged -= OnLanguageChanged;
        try
        {
            _updateService?.Dispose();
        }
        catch (Exception)
        {
            // Teardown is best-effort and must not prevent the rest of the shell from closing.
        }
    }

    private sealed class InlineUpdateProgress(Action<UpdateDownloadProgressInfo> report) : IProgress<UpdateDownloadProgressInfo>
    {
        public void Report(UpdateDownloadProgressInfo value) => report(value);
    }
}

using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using TsubasaSharp.Share;

namespace TsubasaSharp.Presentation;

/// <summary>Supplies the currently selected catalog profile to the dashboard.</summary>
public interface IActiveProfileSource
{
    ClientProfile? ActiveProfile { get; }
    string? ActiveId => null;
    event EventHandler? ActiveProfileChanged;
}

/// <summary>Dashboard state: session chip, active profile, endpoint, totals, and start/stop orchestration.</summary>
public sealed class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly IClientSessionService _session;
    private readonly LocalizationService _loc;
    private readonly IActiveProfileSource _profiles;
    private ClientSessionSnapshot _snapshot;
    private bool _starting;
    private bool _stopping;
    private string? _actionErrorKey;
    private string? _actionErrorDetail;
    private string? _copyResultKey;
    private string? _shareCopyResultKey;
    private readonly ProfilePasswordStore? _passwords;
    private bool _passwordPromptOpen;
    private string _passwordInput = string.Empty;
    private bool _pendingStartAfterPassword;
    private string? _passwordPromptMessageKey;
    private string? _passwordPromptErrorKey;
    private bool _firstRunReady = true;
    private string? _elevationError;
    private bool _disposed;

    public DashboardViewModel(IClientSessionService session, LocalizationService loc, IActiveProfileSource profiles, ProfilePasswordStore? passwords = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(loc);
        ArgumentNullException.ThrowIfNull(profiles);
        _session = session;
        _loc = loc;
        _profiles = profiles;
        _passwords = passwords;
        _snapshot = session.Snapshot;

        StartCommand = new AsyncRelayCommand(StartAsync, CanStart);
        StopCommand = new AsyncRelayCommand(StopAsync, CanStop);
        RequestElevationCommand = new AsyncRelayCommand(RequestElevationAsync, () => NeedsElevation);
        OpenPasswordPromptCommand = new RelayCommand(OpenPasswordPrompt, () => !IsBusy && HasActiveProfile);
        CancelPasswordPromptCommand = new RelayCommand(CancelPasswordPrompt);
        SubmitPasswordCommand = new AsyncRelayCommand(SubmitPasswordAsync, () => _passwordPromptOpen && !IsBusy);

        _session.Changed += OnSessionChanged;
        _profiles.ActiveProfileChanged += OnActiveProfileChanged;
        _loc.LanguageChanged += OnLanguageChanged;
        if (_passwords is not null)
            _passwords.Changed += OnPasswordsChanged;
    }

    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand RequestElevationCommand { get; }
    public RelayCommand OpenPasswordPromptCommand { get; }
    public RelayCommand CancelPasswordPromptCommand { get; }
    public AsyncRelayCommand SubmitPasswordCommand { get; }

    public ClientConnectionState State => _snapshot.State;
    public ClientLifecycleState Lifecycle => _snapshot.Lifecycle;
    public ClientCaptureState CaptureState => _snapshot.CaptureState;
    public ClientCaptureMode CaptureMode => _snapshot.CaptureMode;
    public ClientSessionHealth Health => _snapshot.Health;
    public string StateLabel => _loc[DisplayText.StateKey(Lifecycle)];
    public string StateHint => _loc[DisplayText.StateHintKey(Lifecycle)];

    /// <summary>Legacy name retained for older bindings; lifecycle-based aliases below are preferred.</summary>
    public bool IsDisconnected => Lifecycle == ClientLifecycleState.Stopped;
    public bool IsConnecting => Lifecycle == ClientLifecycleState.Starting;
    public bool IsError => Lifecycle == ClientLifecycleState.Error;
    public bool IsStopped => Lifecycle == ClientLifecycleState.Stopped;
    public bool IsStartingState => Lifecycle == ClientLifecycleState.Starting;
    public bool IsEngineReady => Lifecycle == ClientLifecycleState.EngineReady;
    public bool IsRunning => Lifecycle == ClientLifecycleState.Running;
    public bool IsSwitchingCarrier => Lifecycle == ClientLifecycleState.SwitchingCarrier;
    public bool IsStoppingState => Lifecycle == ClientLifecycleState.Stopping;

    /// <summary>True only for a fully captured, healthy session; engine-ready alone is never "connected" here.</summary>
    public bool IsConnected => IsProtected;
    public bool IsProtected => _snapshot.IsProtected;
    public bool IsLocalOnly => _snapshot.IsLocalOnly;
    public bool IsDegraded => Lifecycle == ClientLifecycleState.Degraded;
    public bool IsBlocked => Lifecycle == ClientLifecycleState.Blocked;

    public bool IsStarting => _starting;
    public bool IsStopping => _stopping;
    public bool IsBusy => _starting || _stopping;
    public string StartLabel => _loc[_starting ? LocKeys.DashboardStarting : LocKeys.DashboardStart];
    public string StopLabel => _loc[_stopping ? LocKeys.DashboardStopping : LocKeys.DashboardStop];

    public bool HasActiveProfile => _profiles.ActiveProfile is not null;
    public string ActiveProfileName => _profiles.ActiveProfile?.Name ?? _loc[LocKeys.DashboardNoActiveProfile];
    public string ActiveProfileEndpoint => _profiles.ActiveProfile is { } profile ? DisplayFormat.Endpoint(profile.ServerHost, profile.ServerPort) : string.Empty;
    public string ActiveProfileSummary => _profiles.ActiveProfile is { } profile ? DisplayText.ProfileSummary(_loc, profile) : string.Empty;
    public string ActiveProfileHint => _loc[LocKeys.DashboardNoActiveProfileHint];

    public bool HasEndpoint => _snapshot.ProxyHost is not null && _snapshot.ProxyPort is not null;
    public string EndpointText => HasEndpoint
        ? DisplayFormat.Endpoint(_snapshot.ProxyHost!, _snapshot.ProxyPort!.Value)
        : _loc[LocKeys.DashboardNoEndpoint];
    public string CopyFeedback => _copyResultKey is null ? string.Empty : _loc[_copyResultKey];
    public bool HasCopyFeedback => _copyResultKey is not null;

    /// <summary>
    /// True only after the shell has finished its initial profile load and there is still no active profile.
    /// Directly constructed dashboard tests keep the historical ready-by-default state until the shell gates them.
    /// </summary>
    public bool ShowFirstRunImport => _firstRunReady && !HasActiveProfile;

    internal bool IsFirstRunReady => _firstRunReady;

    /// <summary>Shell-owned loading gate; hides onboarding actions until the first catalog load has settled.</summary>
    internal void SetFirstRunReady(bool ready)
    {
        if (_firstRunReady == ready)
            return;
        _firstRunReady = ready;
        RaisePropertyChanged(nameof(ShowFirstRunImport));
    }

    /// <summary>True only when the active profile plus this run's in-memory password can be encoded as a share URI.</summary>
    public bool CanExportShare => _profiles.ActiveProfile is not null && _passwords is not null
        && _passwords.Has(ActiveProfileKey) && BuildShareUri() is not null;
    public string ExportShareHint
    {
        get
        {
            if (_profiles.ActiveProfile is null || _passwords is null || !_passwords.Has(ActiveProfileKey))
                return _loc[LocKeys.DashboardShareExportHintNoPassword];
            return CanExportShare
                ? _loc[LocKeys.DashboardShareExportHintSet]
                : _loc[LocKeys.DashboardShareExportHintInvalid];
        }
    }
    public string ShareCopyFeedback => _shareCopyResultKey is null ? string.Empty : _loc[_shareCopyResultKey];
    public bool HasShareCopyFeedback => _shareCopyResultKey is not null;

    public string ActiveConnectionsText => DisplayFormat.Count(_snapshot.ActiveConnections);
    public string TotalConnectionsText => DisplayFormat.Count(_snapshot.TotalConnections);
    public string BytesUpText => DisplayFormat.Bytes(_snapshot.BytesUp);
    public string BytesDownText => DisplayFormat.Bytes(_snapshot.BytesDown);
    public string ConnectedSinceText => DisplayFormat.Timestamp(_snapshot.ConnectedSince);

    /// <summary>True when a mobile Layer 3 TUN adapter publishes local interface and counter facts.</summary>
    public bool HasTunnelStatus => _snapshot.TunnelStatus is not null;

    /// <summary>Local Layer 3 TUN interface and counter facts, or null for proxy-based sessions.</summary>
    public ClientTunnelStatus? TunnelStatus => _snapshot.TunnelStatus;

    public string TunnelIpv4Text => _snapshot.TunnelStatus is { } tunnel
        ? tunnel.Ipv4Address + "/" + tunnel.Ipv4PrefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : string.Empty;

    public string TunnelIpv6Text
    {
        get
        {
            if (_snapshot.TunnelStatus is not { } tunnel)
                return string.Empty;
            if (tunnel.Ipv6Active && tunnel.Ipv6Address is { Length: > 0 } address)
                return address + "/" + tunnel.Ipv6PrefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture) + " · " + _loc[LocKeys.DashboardTunnelIpv6Enabled];
            return _loc[LocKeys.DashboardTunnelIpv6Disabled];
        }
    }

    public string TunnelMtuText => _snapshot.TunnelStatus is { } tunnel ? DisplayFormat.Count(tunnel.Mtu) : string.Empty;
    public string TunnelPacketsToTunnelText => _snapshot.TunnelStatus is { } tunnel ? DisplayFormat.Count(tunnel.PacketsToTunnel) : string.Empty;
    public string TunnelPacketsFromTunnelText => _snapshot.TunnelStatus is { } tunnel ? DisplayFormat.Count(tunnel.PacketsFromTunnel) : string.Empty;
    public string TunnelBytesToTunnelText => _snapshot.TunnelStatus is { } tunnel ? DisplayFormat.Bytes(tunnel.BytesToTunnel) : string.Empty;
    public string TunnelBytesFromTunnelText => _snapshot.TunnelStatus is { } tunnel ? DisplayFormat.Bytes(tunnel.BytesFromTunnel) : string.Empty;
    public string TunnelLocalDropsText => _snapshot.TunnelStatus is { } tunnel ? DisplayFormat.Count(tunnel.LocalDrops) : string.Empty;

    public bool HasSessionError => Lifecycle == ClientLifecycleState.Error && !string.IsNullOrWhiteSpace(_snapshot.ErrorMessage);
    public string SessionErrorText => _snapshot.ErrorMessage ?? string.Empty;
    /// <summary>TUN is selected but the process is not elevated; the dashboard offers to restart elevated.</summary>
    public bool NeedsElevation => _session is ICaptureModeSessionControl { IsElevated: false, IsTunSupported: true, HasInvalidStoredPreferences: false } control &&
        control.Preferences.Mode == ClientCaptureMode.Tun;
    public bool HasElevationError => !string.IsNullOrEmpty(_elevationError);
    public string ElevationErrorText => _elevationError ?? string.Empty;

    public async Task RequestElevationAsync()
    {
        if (_session is not ICaptureModeSessionControl control)
            return;
        _elevationError = null;
        RaisePropertyChanged(nameof(HasElevationError));
        RaisePropertyChanged(nameof(ElevationErrorText));
        try
        {
            ElevationRequestResult result = await control.RequestElevationAsync().ConfigureAwait(true);
            if (!result.Succeeded)
                _elevationError = string.IsNullOrEmpty(result.ErrorMessage)
                    ? _loc[LocKeys.SettingsCaptureElevationErrorTitle]
                    : result.ErrorMessage;
        }
        catch (Exception ex)
        {
            _elevationError = ex.Message;
        }
        RaisePropertyChanged(nameof(HasElevationError));
        RaisePropertyChanged(nameof(ElevationErrorText));
    }

    public bool HasActionError => _actionErrorKey is not null;
    public string ActionErrorText => _actionErrorKey is null ? string.Empty : _loc[_actionErrorKey];
    public string ActionErrorDetail => _actionErrorDetail ?? string.Empty;
    public bool HasActionErrorDetail => !string.IsNullOrEmpty(_actionErrorDetail);

    private string? ActiveProfileKey => _profiles.ActiveId ?? _passwords?.FindProfileId(_profiles.ActiveProfile);

    /// <summary>Localized password availability for the active profile; never contains the secret.</summary>
    public string PasswordStatusText
    {
        get
        {
            PasswordSource source = _passwords?.GetPasswordSource(ActiveProfileKey, _profiles.ActiveProfile) ?? PasswordSource.None;
            return _loc[source switch
            {
                PasswordSource.InMemory => LocKeys.DashboardPasswordStatusSet,
                PasswordSource.Environment => LocKeys.DashboardPasswordStatusEnvironment,
                _ => LocKeys.DashboardPasswordStatusMissing,
            }];
        }
    }

    public string PasswordActionLabel => _loc[(_passwords?.Has(ActiveProfileKey) ?? false) ? LocKeys.DashboardPasswordActionChange : LocKeys.DashboardPasswordActionSet];
    public string PasswordHint => _loc[LocKeys.DashboardPasswordHint];
    public bool IsPasswordPromptOpen => _passwordPromptOpen;
    public bool HasPasswordPromptMessage => _passwordPromptMessageKey is not null;
    public string PasswordPromptMessage => _passwordPromptMessageKey is null ? string.Empty : _loc[_passwordPromptMessageKey];
    public bool HasPasswordError => _passwordPromptErrorKey is not null;
    public string PasswordErrorText => _passwordPromptErrorKey is null ? string.Empty : _loc[_passwordPromptErrorKey];
    public string PasswordSubmitLabel => _loc[_pendingStartAfterPassword ? LocKeys.DashboardPasswordSaveAndStart : LocKeys.DashboardPasswordSave];

    /// <summary>Bound to the masked password box. Never trimmed, cleared after use, and never written to disk.</summary>
    public string PasswordInput
    {
        get => _passwordInput;
        set => SetProperty(ref _passwordInput, value ?? string.Empty);
    }

    private bool CanStart() => !IsBusy && _profiles.ActiveProfile is not null
        && Lifecycle is ClientLifecycleState.Stopped or ClientLifecycleState.Error;

    private bool CanStop() => !IsBusy
        && Lifecycle != ClientLifecycleState.Stopped;

    /// <summary>Starts the session with the active catalog profile. Every failure is surfaced, never thrown.</summary>
    public async Task StartAsync()
    {
        if (IsBusy)
            return;
        ClearActionError();
        if (_profiles.ActiveProfile is not { } profile)
        {
            SetActionError(LocKeys.DashboardErrorNoProfile, null);
            return;
        }

        if (_passwords is not null && !_passwords.HasAvailablePassword(ActiveProfileKey, profile))
        {
            _pendingStartAfterPassword = true;
            _passwordPromptErrorKey = null;
            _passwordPromptMessageKey = LocKeys.DashboardPasswordRequired;
            _passwordPromptOpen = true;
            RaisePasswordState();
            return;
        }

        SetStarting(true);
        try
        {
            ClientSessionSnapshot result = await _session.StartAsync(profile).ConfigureAwait(true);
            ApplySnapshot(result);
            if (result.Lifecycle == ClientLifecycleState.Error)
                SetActionError(LocKeys.DashboardErrorStartGeneric, result.ErrorMessage);
        }
        catch (ClientSessionConflictException ex)
        {
            SetActionError(LocKeys.DashboardErrorConflict, ex.Message);
            ApplySnapshot(_session.Snapshot);
        }
        catch (ClientProfileValidationException ex)
        {
            SetActionError(LocKeys.DashboardErrorProfileInvalid, ex.Message);
        }
        catch (ClientCliNotFoundException ex)
        {
            SetActionError(LocKeys.DashboardErrorCliMissing, ex.Message);
        }
        catch (ObjectDisposedException ex)
        {
            SetActionError(LocKeys.DashboardErrorDisposed, ex.Message);
        }
        catch (OperationCanceledException)
        {
            ApplySnapshot(_session.Snapshot);
        }
        catch (Exception ex)
        {
            SetActionError(LocKeys.DashboardErrorStartGeneric, ex.Message);
            ApplySnapshot(_session.Snapshot);
        }
        finally
        {
            SetStarting(false);
        }
    }

    /// <summary>Stops the session. Idempotent at the controller, and never throws into the UI.</summary>
    public async Task StopAsync()
    {
        if (IsBusy)
            return;
        ClearActionError();
        SetStopping(true);
        try
        {
            ClientSessionSnapshot result = await _session.StopAsync().ConfigureAwait(true);
            ApplySnapshot(result);
        }
        catch (OperationCanceledException)
        {
            ApplySnapshot(_session.Snapshot);
        }
        catch (Exception ex)
        {
            SetActionError(LocKeys.DashboardErrorStopGeneric, ex.Message);
            ApplySnapshot(_session.Snapshot);
        }
        finally
        {
            SetStopping(false);
        }
    }

    /// <summary>Called by the view after it attempts to write the endpoint to the clipboard.</summary>
    public void ReportCopyResult(bool copied)
    {
        _copyResultKey = copied ? LocKeys.DashboardCopySuccess : LocKeys.DashboardCopyFailure;
        RaisePropertyChanged(nameof(CopyFeedback));
        RaisePropertyChanged(nameof(HasCopyFeedback));
    }

    public void ClearCopyFeedback()
    {
        if (_copyResultKey is null)
            return;
        _copyResultKey = null;
        RaisePropertyChanged(nameof(CopyFeedback));
        RaisePropertyChanged(nameof(HasCopyFeedback));
    }

    /// <summary>
    /// Builds a share URI for the active profile using only this run's in-memory password (never the
    /// environment variable). Returns null when there is no active profile, no in-memory password, or
    /// the data cannot be represented by the v1 share format. The result is a secret and is never logged.
    /// </summary>
    public string? BuildShareUri()
    {
        if (_profiles.ActiveProfile is not { } profile || _passwords is null)
            return null;
        string? password = _passwords.Get(ActiveProfileKey);
        if (string.IsNullOrEmpty(password))
            return null;
        try
        {
            return ShareUriCodec.Encode(ShareProfileMapping.FromClientProfile(profile, password));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Called by the view after it attempts to write the generated share URI to the clipboard.</summary>
    public void ReportShareCopyResult(bool copied)
    {
        _shareCopyResultKey = copied ? LocKeys.DashboardShareCopySuccess : LocKeys.DashboardShareCopyFailure;
        RaisePropertyChanged(nameof(ShareCopyFeedback));
        RaisePropertyChanged(nameof(HasShareCopyFeedback));
    }

    public void ClearShareCopyFeedback()
    {
        if (_shareCopyResultKey is null)
            return;
        _shareCopyResultKey = null;
        RaisePropertyChanged(nameof(ShareCopyFeedback));
        RaisePropertyChanged(nameof(HasShareCopyFeedback));
    }

    /// <summary>Opens the masked password prompt without starting the session.</summary>
    public void OpenPasswordPrompt()
    {
        if (IsBusy || _profiles.ActiveProfile is null)
            return;
        _pendingStartAfterPassword = false;
        _passwordPromptMessageKey = null;
        _passwordPromptErrorKey = null;
        _passwordInput = string.Empty;
        _passwordPromptOpen = true;
        RaisePasswordState(includeInput: true);
    }

    public void CancelPasswordPrompt()
    {
        if (!_passwordPromptOpen)
            return;
        ClosePasswordPrompt();
    }

    /// <summary>Stores the entered password in process memory and optionally starts the pending session.</summary>
    public async Task SubmitPasswordAsync()
    {
        if (IsBusy || !_passwordPromptOpen)
            return;
        if (_profiles.ActiveProfile is not { } profile || ActiveProfileKey is not { Length: > 0 } profileId || _passwords is null)
        {
            ClosePasswordPrompt();
            SetActionError(LocKeys.DashboardErrorNoProfile, null);
            return;
        }

        if (_passwordInput.Length == 0)
        {
            _passwordPromptErrorKey = LocKeys.DashboardPasswordEmpty;
            RaisePasswordState();
            return;
        }

        bool startNow = _pendingStartAfterPassword;
        _passwords.Set(profileId, _passwordInput);
        ClosePasswordPrompt();
        if (startNow)
            await StartAsync().ConfigureAwait(true);
    }

    private void ClosePasswordPrompt()
    {
        _passwordPromptOpen = false;
        _pendingStartAfterPassword = false;
        _passwordPromptMessageKey = null;
        _passwordPromptErrorKey = null;
        _passwordInput = string.Empty;
        RaisePasswordState(includeInput: true);
    }

    private void RaisePasswordState(bool includeInput = false)
    {
        RaisePropertyChanged(nameof(PasswordStatusText));
        RaisePropertyChanged(nameof(PasswordActionLabel));
        RaisePropertyChanged(nameof(IsPasswordPromptOpen));
        RaisePropertyChanged(nameof(HasPasswordPromptMessage));
        RaisePropertyChanged(nameof(PasswordPromptMessage));
        RaisePropertyChanged(nameof(HasPasswordError));
        RaisePropertyChanged(nameof(PasswordErrorText));
        RaisePropertyChanged(nameof(PasswordSubmitLabel));
        if (includeInput)
            RaisePropertyChanged(nameof(PasswordInput));
        OpenPasswordPromptCommand.NotifyCanExecuteChanged();
        CancelPasswordPromptCommand.NotifyCanExecuteChanged();
        SubmitPasswordCommand.NotifyCanExecuteChanged();
    }

    private void OnPasswordsChanged(object? sender, EventArgs e)
    {
        ClearShareCopyFeedback();
        RaiseShareExportState();
        RaisePropertyChanged(nameof(PasswordStatusText));
        RaisePropertyChanged(nameof(PasswordActionLabel));
    }

    private void RaiseShareExportState()
    {
        RaisePropertyChanged(nameof(CanExportShare));
        RaisePropertyChanged(nameof(ExportShareHint));
    }

    private void SetStarting(bool value)
    {
        if (_starting == value)
            return;
        _starting = value;
        RaisePropertyChanged(nameof(IsStarting));
        RaisePropertyChanged(nameof(StartLabel));
        OnBusyChanged();
    }

    private void SetStopping(bool value)
    {
        if (_stopping == value)
            return;
        _stopping = value;
        RaisePropertyChanged(nameof(IsStopping));
        RaisePropertyChanged(nameof(StopLabel));
        OnBusyChanged();
    }

    private void OnBusyChanged()
    {
        RaisePropertyChanged(nameof(IsBusy));
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        OpenPasswordPromptCommand.NotifyCanExecuteChanged();
        SubmitPasswordCommand.NotifyCanExecuteChanged();
    }

    private void SetActionError(string key, string? detail)
    {
        _actionErrorKey = key;
        _actionErrorDetail = detail;
        RaisePropertyChanged(nameof(HasActionError));
        RaisePropertyChanged(nameof(ActionErrorText));
        RaisePropertyChanged(nameof(ActionErrorDetail));
        RaisePropertyChanged(nameof(HasActionErrorDetail));
    }

    private void ClearActionError()
    {
        if (_actionErrorKey is null && _actionErrorDetail is null)
            return;
        _actionErrorKey = null;
        _actionErrorDetail = null;
        RaisePropertyChanged(nameof(HasActionError));
        RaisePropertyChanged(nameof(ActionErrorText));
        RaisePropertyChanged(nameof(ActionErrorDetail));
        RaisePropertyChanged(nameof(HasActionErrorDetail));
    }

    private void OnSessionChanged(object? sender, EventArgs e) => ApplySnapshot(_session.Snapshot);

    private void OnActiveProfileChanged(object? sender, EventArgs e)
    {
        if (_passwordPromptOpen)
            ClosePasswordPrompt();
        ClearShareCopyFeedback();
        RaiseShareExportState();
        RaisePropertyChanged(nameof(HasActiveProfile));
        RaisePropertyChanged(nameof(ShowFirstRunImport));
        RaisePropertyChanged(nameof(ActiveProfileName));
        RaisePropertyChanged(nameof(ActiveProfileEndpoint));
        RaisePropertyChanged(nameof(ActiveProfileSummary));
        RaisePasswordState();
        StartCommand.NotifyCanExecuteChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RaiseAllPropertiesChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    private void ApplySnapshot(ClientSessionSnapshot snapshot)
    {
        if (snapshot.Revision < _snapshot.Revision)
            return;
        _snapshot = snapshot;
        RaiseAllPropertiesChanged();
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        RequestElevationCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _profiles.ActiveProfileChanged -= OnActiveProfileChanged;
        _loc.LanguageChanged -= OnLanguageChanged;
        if (_passwords is not null)
            _passwords.Changed -= OnPasswordsChanged;
    }
}

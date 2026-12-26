using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
#if IOS
using TsubasaSharp.App.Avalonia.Platforms.iOS;
#endif

namespace TsubasaSharp.Presentation;

/// <summary>One selectable obfuscation prefix.</summary>
public sealed class ObfsOptionViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public ObfsOptionViewModel(LocalizationService loc, ObfsPrefix value)
    {
        _loc = loc;
        Value = value;
    }

    public ObfsPrefix Value { get; }
    public string Label => _loc[DisplayText.ObfsKey(Value)];
    internal void RefreshLocalized() => RaisePropertyChanged(nameof(Label));
    public override string ToString() => Label;
}

/// <summary>One selectable relay carrier policy in the profile editor.</summary>
public sealed class CarrierOptionViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public CarrierOptionViewModel(LocalizationService loc, CarrierSelectionMode value)
    {
        _loc = loc;
        Value = value;
    }

    public CarrierSelectionMode Value { get; }
    public string Label => _loc[DisplayText.CarrierKey(Value)];
    internal void RefreshLocalized() => RaisePropertyChanged(nameof(Label));
    public override string ToString() => Label;
}

/// <summary>One named starting setup in the new-profile editor.</summary>
public sealed class PresetOptionViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public PresetOptionViewModel(LocalizationService loc, ClientPreset value)
    {
        _loc = loc;
        Value = value;
    }

    public ClientPreset Value { get; }
    public string Label => _loc[DisplayText.PresetLabelKey(Value)];
    public string Hint => _loc[DisplayText.PresetHintKey(Value)];
    internal void RefreshLocalized()
    {
        RaisePropertyChanged(nameof(Label));
        RaisePropertyChanged(nameof(Hint));
    }
    public override string ToString() => Label;
}

/// <summary>Validated catalog entry shown in the profile list and details panel.</summary>
public sealed class ProfileItemViewModel : ObservableObject
{
    private readonly ProfilesViewModel _owner;
    private readonly LocalizationService _loc;
    private bool _isActive;
    private NodeLatencyState? _latencyState;
    private TimeSpan? _latencyElapsed;

    internal ProfileItemViewModel(ProfilesViewModel owner, ClientProfileCatalogEntry entry, LocalizationService loc)
    {
        _owner = owner;
        _loc = loc;
        Id = entry.Id ?? string.Empty;
        Profile = entry.Profile ?? throw new ArgumentException("A valid entry must carry a profile.", nameof(entry));
    }

    public ClientProfile Profile { get; }
    public string Id { get; }
    public string Name => Profile.Name;
    public string Endpoint => DisplayFormat.Endpoint(Profile.ServerHost, Profile.ServerPort);
    public string Summary => DisplayText.ProfileSummary(_loc, Profile);
    public string PasswordEnvironmentVariable => Profile.PasswordEnvironmentVariable;
    /// <summary>Localized password availability; never contains the secret.</summary>
    public string PasswordStatusText => _owner.DescribePassword(Profile, Id);
    public string ActiveBadge => _loc[LocKeys.NodesActiveBadge];

    /// <summary>FEC generation and repair count rendered for the details panel.</summary>
    public string FecDetail => Profile.FecGeneration.ToString(CultureInfo.InvariantCulture) + " / " +
                               Profile.FecRepairs.ToString(CultureInfo.InvariantCulture);

    /// <summary>HARQ, reorder and obfs state in the same order as the details label.</summary>
    public string FlagsDetail => DisplayText.OnOff(_loc, Profile.Harq) + " / " + DisplayText.OnOff(_loc, Profile.Reorder) + " / " +
                                 DisplayText.ObfsLabel(_loc, Profile.ObfsPrefix);

    /// <summary>Localized relay carrier policy shown in the profile details panel.</summary>
    public string CarrierDetail => DisplayText.CarrierLabel(_loc, Profile.Carrier);

    public bool IsActive
    {
        get => _isActive;
        internal set => SetProperty(ref _isActive, value);
    }

    /// <summary>Localized last probe outcome; timeouts and failures never render as "0 ms".</summary>
    public string LatencyText => _latencyState switch
    {
        null => _loc[LocKeys.NodesLatencyNotTested],
        NodeLatencyState.Success => _loc.Format(LocKeys.NodesLatencySuccess, DisplayFormat.Milliseconds(_latencyElapsed ?? TimeSpan.Zero)),
        NodeLatencyState.Timeout => _loc.Format(LocKeys.NodesLatencyTimeout, DisplayFormat.Seconds(_owner.LatencyTimeout)),
        NodeLatencyState.Cancelled => _loc[LocKeys.NodesLatencyCancelled],
        _ => _loc[LocKeys.NodesLatencyFailed],
    };

    internal void SetLatencyResult(NodeLatencyState? state, TimeSpan? elapsed)
    {
        _latencyState = state;
        _latencyElapsed = elapsed;
        RaisePropertyChanged(nameof(LatencyText));
    }

    internal void RefreshLocalized() => RaiseAllPropertiesChanged();
    internal void RefreshPasswordStatus() => RaisePropertyChanged(nameof(PasswordStatusText));
}

/// <summary>An unreadable or invalid profile file, kept visible but never selectable.</summary>
public sealed class InvalidProfileItemViewModel
{
    public InvalidProfileItemViewModel(string fileName, string message)
    {
        FileName = fileName;
        Message = message;
    }

    public string FileName { get; }
    public string Message { get; }
}

/// <summary>
/// Nodes &amp; profiles page: loads the catalog, selects the active profile, edits and deletes
/// profiles with field-level validation, and optionally runs the bounded TCP latency probe.
/// </summary>
public sealed class ProfilesViewModel : ObservableObject, IActiveProfileSource, IDisposable
{
    private const int MaxHostLength = 253;

    private readonly IProfileCatalog _catalog;
    private readonly LocalizationService _loc;
    private readonly NodeLatencyProbe? _probe;
    private readonly TimeSpan _latencyTimeout;
    private readonly ProfilePasswordStore? _passwords;
    private readonly Action<string>? _profileSecretRemoved;
    private readonly List<ClientProfileCatalogEntry> _invalidEntries = new();

    private ProfileItemViewModel? _selectedProfile;
    private ClientProfile? _activeProfile;
    private string? _activeId;
    private ClientProfileActiveStatus _activeStatus = ClientProfileActiveStatus.None;
    private string? _activePointerMessage;
    private bool _isLoading;
    private bool _isSaving;
    private bool _isProbing;
    private bool _disposed;

    private string? _loadErrorKey;
    private string? _loadErrorDetail;
    private string? _activeErrorKey;
    private string? _activeErrorDetail;
    private string? _deleteErrorKey;
    private string? _deleteErrorDetail;
    private ProfileItemViewModel? _pendingDelete;

    private bool _editorOpen;
    private bool _editorIsNew;
    private string? _editingId;
    private string _editorId = string.Empty;
    private string _editorName = string.Empty;
    private string _editorServerHost = string.Empty;
    private string _editorServerPort = string.Empty;
    private string _editorPasswordEnv = string.Empty;
    private string _editorPassword = string.Empty;
    private string _editorFecGeneration = string.Empty;
    private string _editorFecRepairs = string.Empty;
    private bool _editorHarq;
    private bool _editorReorder;
    private bool _editorUpstreamStreams;
    private string? _editorLookName;
    private bool _isAdvancedEditorOpen;
    private PresetOptionViewModel _selectedPreset;
    private ObfsOptionViewModel _selectedObfs;
    private CarrierOptionViewModel _selectedCarrier;

    private string? _idErrorKey;
    private string? _nameErrorKey;
    private string? _hostErrorKey;
    private string? _portErrorKey;
    private string? _envErrorKey;
    private string? _fecGenErrorKey;
    private string? _fecRepErrorKey;
    private string? _lookNameErrorKey;
    private string? _editorGeneralKey;
    private string? _editorGeneralDetail;

    public ProfilesViewModel(
        IProfileCatalog catalog,
        LocalizationService loc,
        NodeLatencyProbe? probe = null,
        TimeSpan? latencyTimeout = null,
        ProfilePasswordStore? passwords = null,
        Action<string>? profileSecretRemoved = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(loc);
        _catalog = catalog;
        _loc = loc;
        _probe = probe;
        _passwords = passwords;
        _profileSecretRemoved = profileSecretRemoved;
#if IOS
        // The iOS head compiles this view model into the app assembly alongside the shared keychain store.
        // Defaulting here removes the saved extension password on profile deletion even when the head does
        // not pass an explicit callback; desktop and Android keep their platform-agnostic defaults.
        _profileSecretRemoved ??= IosTunnelSecretStore.Remove;
#endif
        _latencyTimeout = latencyTimeout ?? TimeSpan.FromSeconds(3);
        if (_latencyTimeout <= TimeSpan.Zero || _latencyTimeout > NodeLatencyProbe.MaxTimeout)
            throw new ArgumentOutOfRangeException(nameof(latencyTimeout), "Latency timeout must be positive and at most five minutes.");

        PresetOptions =
        [
            new(loc, ClientPreset.Recommended),
            new(loc, ClientPreset.UpstreamCompatible),
        ];
        _selectedPreset = PresetOptions[0];
        ObfsOptions =
        [
            new(loc, ObfsPrefix.Off),
            new(loc, ObfsPrefix.Tls),
            new(loc, ObfsPrefix.Random),
        ];
        _selectedObfs = ObfsOptions[0];
        CarrierOptions =
        [
            new(loc, CarrierSelectionMode.Auto),
            new(loc, CarrierSelectionMode.Udp),
            new(loc, CarrierSelectionMode.FakeTcp),
        ];
        _selectedCarrier = CarrierOptions[0];

        ReloadCommand = new AsyncRelayCommand(LoadAsync, () => !_isLoading && !_isSaving);
        BeginCreateCommand = new RelayCommand(BeginCreate, () => !_isSaving && !_isLoading);
        SetActiveCommand = new AsyncRelayCommand(() => SetActiveAsync(SelectedProfile), () => SelectedProfile is not null && !_isSaving && !_isLoading);
        EditSelectedCommand = new RelayCommand(BeginEditSelected, () => SelectedProfile is not null && !_isSaving && !_isLoading);
        DeleteSelectedCommand = new RelayCommand(RequestDeleteSelected, () => SelectedProfile is not null && !_isSaving && !_isLoading);
        ProbeSelectedCommand = new AsyncRelayCommand(ProbeSelectedAsync, () => SelectedProfile is not null && _probe is not null && !_isProbing);
        CancelEditorCommand = new RelayCommand(CancelEditor, () => _editorOpen && !_isSaving);
        SaveEditorCommand = new AsyncRelayCommand(SaveEditorAsync, () => _editorOpen && !_isSaving);
        ToggleAdvancedEditorCommand = new RelayCommand(ToggleAdvancedEditor, () => _editorOpen && !_isSaving);
        CancelDeleteCommand = new RelayCommand(CancelDelete, () => _pendingDelete is not null && !_isSaving);
        ConfirmDeleteCommand = new AsyncRelayCommand(ConfirmDeleteAsync, () => _pendingDelete is not null && !_isSaving);
        RetryLoadCommand = new AsyncRelayCommand(LoadAsync, () => !_isLoading && !_isSaving);
        Export = new ProfileExportViewModel(this, loc, passwords);

        _loc.LanguageChanged += OnLanguageChanged;
        if (_passwords is not null)
            _passwords.Changed += OnPasswordsChanged;
    }

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = new();
    public ObservableCollection<InvalidProfileItemViewModel> InvalidProfiles { get; } = new();
    public IReadOnlyList<PresetOptionViewModel> PresetOptions { get; }
    public IReadOnlyList<ObfsOptionViewModel> ObfsOptions { get; }
    public IReadOnlyList<CarrierOptionViewModel> CarrierOptions { get; }

    public AsyncRelayCommand ReloadCommand { get; }
    public RelayCommand BeginCreateCommand { get; }
    public AsyncRelayCommand SetActiveCommand { get; }
    public RelayCommand EditSelectedCommand { get; }
    public RelayCommand DeleteSelectedCommand { get; }
    public AsyncRelayCommand ProbeSelectedCommand { get; }
    public RelayCommand CancelEditorCommand { get; }
    public AsyncRelayCommand SaveEditorCommand { get; }
    public RelayCommand ToggleAdvancedEditorCommand { get; }
    public RelayCommand CancelDeleteCommand { get; }
    public AsyncRelayCommand ConfirmDeleteCommand { get; }
    public AsyncRelayCommand RetryLoadCommand { get; }
    /// <summary>Export/share panel for the selected profile; the view binds its overlay to this instance.</summary>
    public ProfileExportViewModel Export { get; }

    internal TimeSpan LatencyTimeout => _latencyTimeout;
    public string CatalogDirectory => _catalog.DirectoryPath;

    public ProfileItemViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (ReferenceEquals(_selectedProfile, value))
                return;
            _selectedProfile = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasSelectedProfile));
            NotifyCommands();
        }
    }

    public bool HasSelectedProfile => _selectedProfile is not null;
    public bool HasProfiles => Profiles.Count > 0;
    public bool ShowEmptyState => !_isLoading && Profiles.Count == 0;
    public bool HasInvalidProfiles => InvalidProfiles.Count > 0;
    public bool IsLoading => _isLoading;
    public bool IsSaving => _isSaving;
    public bool IsProbing => _isProbing;
    public bool IsBusy => _isLoading || _isSaving || _isProbing;

    public bool IsProbeAvailable => _probe is not null;
    public string ProbeLabel => _loc[_isProbing ? LocKeys.NodesProbing : LocKeys.NodesProbe];

    public ClientProfile? ActiveProfile => _activeProfile;
    public string? ActiveId => _activeId;
    public event EventHandler? ActiveProfileChanged;

    public bool HasActivePointerError => _activeStatus is ClientProfileActiveStatus.MissingProfile
        or ClientProfileActiveStatus.InvalidProfile or ClientProfileActiveStatus.InvalidActiveFile;
    public string ActivePointerErrorText => _activeStatus switch
    {
        ClientProfileActiveStatus.MissingProfile => _loc[LocKeys.NodesActiveMissing],
        ClientProfileActiveStatus.InvalidProfile => _loc[LocKeys.NodesActiveInvalid],
        ClientProfileActiveStatus.InvalidActiveFile => _loc[LocKeys.NodesActiveInvalidFile],
        _ => string.Empty,
    };
    public bool HasActivePointerErrorDetail => !string.IsNullOrEmpty(_activePointerMessage);
    public string ActivePointerErrorDetail => _activePointerMessage ?? string.Empty;

    public bool HasLoadError => _loadErrorKey is not null;
    public string LoadErrorText => _loadErrorKey is null ? string.Empty : _loc[_loadErrorKey];
    public string LoadErrorDetail => _loadErrorDetail ?? string.Empty;
    public bool HasLoadErrorDetail => !string.IsNullOrEmpty(_loadErrorDetail);

    public bool HasActiveError => _activeErrorKey is not null;
    public string ActiveErrorText => _activeErrorKey is null ? string.Empty : _loc[_activeErrorKey];
    public string ActiveErrorDetail => _activeErrorDetail ?? string.Empty;
    public bool HasActiveErrorDetail => !string.IsNullOrEmpty(_activeErrorDetail);

    public bool HasDeleteError => _deleteErrorKey is not null;
    public string DeleteErrorText => _deleteErrorKey is null ? string.Empty : _loc[_deleteErrorKey];
    public string DeleteErrorDetail => _deleteErrorDetail ?? string.Empty;
    public bool HasDeleteErrorDetail => !string.IsNullOrEmpty(_deleteErrorDetail);

    public bool HasPendingDelete => _pendingDelete is not null;
    public string PendingDeleteTitle => _loc[LocKeys.NodesDeleteConfirmTitle];
    public string PendingDeleteBody => _pendingDelete is null
        ? string.Empty
        : _loc.Format(LocKeys.NodesDeleteConfirmBody, _pendingDelete.Name);

    public bool IsEditorOpen => _editorOpen;
    public bool IsEditorNew => _editorIsNew;
    public bool IsEditorIdReadOnly => !_editorIsNew;
    /// <summary>The starting setup is shown only while creating a profile, never while editing an existing one.</summary>
    public bool ShowPresetSelector => _editorOpen && _editorIsNew;
    public bool IsPresetSelectorEnabled => ShowPresetSelector && !_isSaving;
    public string EditorTitle => _loc[_editorIsNew ? LocKeys.NodesEditorNewTitle : LocKeys.NodesEditorEditTitle];
    /// <summary>True when optional protocol settings are expanded. Basic connection fields are always visible.</summary>
    public bool IsAdvancedEditorOpen => _isAdvancedEditorOpen;
    public string AdvancedEditorToggleLabel => _loc[_isAdvancedEditorOpen ? LocKeys.NodesEditorAdvancedHide : LocKeys.NodesEditorAdvancedShow];
    public string AdvancedEditorHint => _loc[LocKeys.NodesEditorAdvancedHint];
    /// <summary>True when any draft value differs from the safe defaults or explicitly enables an optional protocol.</summary>
    public bool EditorUsesAdvancedOptions => _editorOpen && HasNonDefaultAdvancedOptions();

    public string EditorId { get => _editorId; set => SetProperty(ref _editorId, value ?? string.Empty); }
    public string EditorName { get => _editorName; set => SetProperty(ref _editorName, value ?? string.Empty); }
    public string EditorServerHost { get => _editorServerHost; set => SetProperty(ref _editorServerHost, value ?? string.Empty); }
    public string EditorServerPort { get => _editorServerPort; set => SetProperty(ref _editorServerPort, value ?? string.Empty); }
    public string EditorPasswordEnv { get => _editorPasswordEnv; set => SetProperty(ref _editorPasswordEnv, value ?? string.Empty); }
    /// <summary>Masked editor input held only for this session; cleared after a successful save.</summary>
    public string EditorPassword { get => _editorPassword; set => SetProperty(ref _editorPassword, value ?? string.Empty); }
    public bool EditorHasStoredPassword => _passwords is not null && !_editorIsNew && !string.IsNullOrEmpty(_editingId) && _passwords.Has(_editingId);
    public string EditorPasswordHint => _loc[EditorHasStoredPassword ? LocKeys.NodesEditorPasswordKeepHint : LocKeys.NodesEditorPasswordHint];
    public string EditorFecGeneration { get => _editorFecGeneration; set => SetProperty(ref _editorFecGeneration, value ?? string.Empty); }
    public string EditorFecRepairs { get => _editorFecRepairs; set => SetProperty(ref _editorFecRepairs, value ?? string.Empty); }
    public bool EditorHarq { get => _editorHarq; set => SetProperty(ref _editorHarq, value); }
    public bool EditorReorder { get => _editorReorder; set => SetProperty(ref _editorReorder, value); }
    /// <summary>Opt-in upstream reliable stream protocol; most servers keep this off.</summary>
    public bool EditorUpstreamStreams { get => _editorUpstreamStreams; set => SetProperty(ref _editorUpstreamStreams, value); }
    /// <summary>Optional QUIC look host name. Blank means the default v2 handshake.</summary>
    public string EditorLookName
    {
        get => _editorLookName ?? string.Empty;
        set
        {
            if (!SetProperty(ref _editorLookName, value ?? string.Empty))
                return;
            string trimmed = (_editorLookName ?? string.Empty).Trim();
            // Under the recommended starting setup a nonblank look name selects QUIC look instead
            // of TLS obfuscation. Manual obfuscation choices still win when selected afterwards.
            if (_editorOpen && _editorIsNew && _selectedPreset.Value == ClientPreset.Recommended
                && trimmed.Length > 0 && ClientProfile.IsValidLookName(trimmed)
                && (_selectedObfs?.Value ?? ObfsPrefix.Off) == ObfsPrefix.Tls)
            {
                _selectedObfs = ObfsOptions.Single(o => o.Value == ObfsPrefix.Off);
                RaisePropertyChanged(nameof(SelectedObfs));
            }
        }
    }

    /// <summary>
    /// Applies a named starting setup only when the user explicitly selects it for a new profile.
    /// Connection fields and unrelated optional settings stay in the draft; existing profiles ignore selection.
    /// </summary>
    public PresetOptionViewModel SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (value is null || ReferenceEquals(_selectedPreset, value))
                return;
            if (!IsPresetSelectorEnabled)
            {
                RaisePropertyChanged(nameof(SelectedPreset));
                return;
            }
            ApplyPreset(value.Value);
        }
    }

    public string SelectedPresetHint => _selectedPreset.Hint;

    public ObfsOptionViewModel SelectedObfs
    {
        get => _selectedObfs;
        set
        {
            if (value is null || ReferenceEquals(_selectedObfs, value))
                return;
            _selectedObfs = value;
            RaisePropertyChanged();
        }
    }

    public CarrierOptionViewModel SelectedCarrier
    {
        get => _selectedCarrier;
        set
        {
            if (value is null || ReferenceEquals(_selectedCarrier, value))
                return;
            _selectedCarrier = value;
            RaisePropertyChanged();
        }
    }

    public bool HasIdError => _idErrorKey is not null;
    public string IdErrorText => _idErrorKey is null ? string.Empty : _loc[_idErrorKey];
    public bool HasNameError => _nameErrorKey is not null;
    public string NameErrorText => _nameErrorKey is null ? string.Empty : _loc[_nameErrorKey];
    public bool HasServerHostError => _hostErrorKey is not null;
    public string ServerHostErrorText => _hostErrorKey is null ? string.Empty : _loc[_hostErrorKey];
    public bool HasServerPortError => _portErrorKey is not null;
    public string ServerPortErrorText => _portErrorKey is null ? string.Empty : _loc[_portErrorKey];
    public bool HasPasswordEnvError => _envErrorKey is not null;
    public string PasswordEnvErrorText => _envErrorKey is null ? string.Empty : _loc[_envErrorKey];
    public bool HasFecGenerationError => _fecGenErrorKey is not null;
    public string FecGenerationErrorText => _fecGenErrorKey is null ? string.Empty : _loc[_fecGenErrorKey];
    public bool HasFecRepairsError => _fecRepErrorKey is not null;
    public string FecRepairsErrorText => _fecRepErrorKey is null ? string.Empty : _loc[_fecRepErrorKey];
    public bool HasLookNameError => _lookNameErrorKey is not null;
    public string LookNameErrorText => _lookNameErrorKey is null ? string.Empty : _loc[_lookNameErrorKey];
    public bool HasEditorGeneralError => _editorGeneralKey is not null;
    public string EditorGeneralErrorText => _editorGeneralKey is null ? string.Empty : _loc[_editorGeneralKey];
    public string EditorGeneralErrorDetail => _editorGeneralDetail ?? string.Empty;
    public bool HasEditorGeneralErrorDetail => !string.IsNullOrEmpty(_editorGeneralDetail);

    /// <summary>Loads the catalog. All failures are shown in-page; nothing escapes to the UI loop.</summary>
    public async Task LoadAsync()
    {
        if (_isLoading || _isSaving)
            return;
        SetLoading(true);
        try
        {
            await LoadCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            SetLoading(false);
            RaiseAllPropertiesChanged();
            NotifyCommands();
        }
    }

    private async Task LoadCoreAsync()
    {
        try
        {
            ClientProfileCatalogSnapshot snapshot = await _catalog.LoadAsync().ConfigureAwait(true);
            _loadErrorKey = null;
            _loadErrorDetail = null;
            ApplySnapshot(snapshot);
        }
        catch (Exception ex)
        {
            _loadErrorKey = LocKeys.NodesLoadError;
            _loadErrorDetail = ex.Message;
            Profiles.Clear();
            InvalidProfiles.Clear();
            _invalidEntries.Clear();
            _activeStatus = ClientProfileActiveStatus.None;
            _activePointerMessage = null;
            _pendingDelete = null;
            SelectedProfile = null;
            SetActive(null, null);
        }
        finally
        {
            RaiseAllPropertiesChanged();
            NotifyCommands();
        }
    }

    private void ApplySnapshot(ClientProfileCatalogSnapshot snapshot)
    {
        string? preserveId = _selectedProfile?.Id;
        string? pendingDeleteId = _pendingDelete?.Id;
        _passwords?.BindProfiles(snapshot);
        Profiles.Clear();
        foreach (ClientProfileCatalogEntry entry in snapshot.ValidEntries)
            Profiles.Add(new ProfileItemViewModel(this, entry, _loc));

        _invalidEntries.Clear();
        _invalidEntries.AddRange(snapshot.InvalidEntries);
        RebuildInvalidProfiles();

        _activeStatus = snapshot.Active.Status;
        _activePointerMessage = snapshot.Active.Message;
        foreach (ProfileItemViewModel item in Profiles)
            item.IsActive = string.Equals(item.Id, snapshot.Active.Id, StringComparison.Ordinal);
        SetActive(snapshot.Active.IsActive ? snapshot.Active.Profile : null, snapshot.Active.Id);

        ProfileItemViewModel? previous = preserveId is not null ? Profiles.FirstOrDefault(p => p.Id == preserveId) : null;
        SelectedProfile = previous ?? Profiles.FirstOrDefault();
        _pendingDelete = pendingDeleteId is not null ? Profiles.FirstOrDefault(p => p.Id == pendingDeleteId) : null;
        if (_editorOpen && !_editorIsNew && _editingId is not null && Profiles.All(p => p.Id != _editingId))
        {
            _editorOpen = false;
            _editorPassword = string.Empty;
        }
    }

    private void SetActive(ClientProfile? profile, string? id)
    {
        _activeProfile = profile;
        _activeId = id;
        RaisePropertyChanged(nameof(ActiveProfile));
        RaisePropertyChanged(nameof(ActiveId));
        ActiveProfileChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildInvalidProfiles()
    {
        InvalidProfiles.Clear();
        foreach (ClientProfileCatalogEntry entry in _invalidEntries)
            InvalidProfiles.Add(new InvalidProfileItemViewModel(entry.FileName, _loc.Format(LocKeys.NodesInvalidEntry, entry.FileName)));
    }

    /// <summary>Makes <paramref name="item"/> the persisted active profile, then reloads the catalog.</summary>
    public async Task SetActiveAsync(ProfileItemViewModel? item)
    {
        if (item is null || _isSaving || _isLoading)
            return;
        _activeErrorKey = null;
        _activeErrorDetail = null;
        SetSaving(true);
        try
        {
            await _catalog.SetActiveIdAsync(item.Id).ConfigureAwait(true);
            await LoadCoreAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _activeErrorKey = LocKeys.NodesSetActiveError;
            _activeErrorDetail = ex.Message;
        }
        finally
        {
            SetSaving(false);
            RaiseAllPropertiesChanged();
            NotifyCommands();
        }
    }

    /// <summary>Selects a profile by catalog id after a reload, if it is present in the list.</summary>
    public void SelectProfileById(string id)
    {
        if (string.IsNullOrEmpty(id))
            return;
        SelectedProfile = Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal)) ?? SelectedProfile;
    }

    /// <summary>Opens the editor pre-filled with the candidate defaults for a new profile.</summary>
    public void BeginCreate()
    {
        if (_isSaving || _isLoading)
            return;
        ClearEditorErrors();
        _editorIsNew = true;
        _editingId = null;
        _editorId = string.Empty;
        ClientProfile defaults = ClientPresets.Create(
            ClientPreset.Recommended,
            ClientProfile.DefaultLossy.ServerHost,
            ClientProfile.DefaultLossy.ServerPort);
        _editorName = defaults.Name;
        _editorServerHost = defaults.ServerHost;
        _editorServerPort = defaults.ServerPort.ToString(CultureInfo.InvariantCulture);
        _editorPasswordEnv = defaults.PasswordEnvironmentVariable;
        _editorPassword = string.Empty;
        _editorFecGeneration = defaults.FecGeneration.ToString(CultureInfo.InvariantCulture);
        _editorFecRepairs = defaults.FecRepairs.ToString(CultureInfo.InvariantCulture);
        _editorHarq = defaults.Harq;
        _editorReorder = defaults.Reorder;
        _editorUpstreamStreams = defaults.UpstreamStreams;
        _editorLookName = defaults.LookName;
        _selectedPreset = PresetOptions.Single(o => o.Value == ClientPreset.Recommended);
        _selectedObfs = ObfsOptions.FirstOrDefault(o => o.Value == defaults.ObfsPrefix) ?? ObfsOptions[0];
        _selectedCarrier = CarrierOptions.FirstOrDefault(o => o.Value == defaults.Carrier) ?? CarrierOptions[0];
        _isAdvancedEditorOpen = false;
        _pendingDelete = null;
        _editorOpen = true;
        RaiseAllPropertiesChanged();
        NotifyCommands();
    }

    /// <summary>Opens the editor for the selected profile. The catalog id itself is immutable.</summary>
    public void BeginEditSelected()
    {
        if (_isSaving || _isLoading || _selectedProfile is not { } item)
            return;
        ClearEditorErrors();
        ClientProfile profile = item.Profile;
        _editorIsNew = false;
        _editingId = item.Id;
        _editorId = item.Id;
        _editorName = profile.Name;
        _editorServerHost = profile.ServerHost;
        _editorServerPort = profile.ServerPort.ToString(CultureInfo.InvariantCulture);
        _editorPasswordEnv = profile.PasswordEnvironmentVariable;
        _editorPassword = string.Empty;
        _editorFecGeneration = profile.FecGeneration.ToString(CultureInfo.InvariantCulture);
        _editorFecRepairs = profile.FecRepairs.ToString(CultureInfo.InvariantCulture);
        _editorHarq = profile.Harq;
        _editorReorder = profile.Reorder;
        _editorUpstreamStreams = profile.UpstreamStreams;
        _editorLookName = profile.LookName;
        _selectedPreset = PresetOptions.Single(o => o.Value == ClientPreset.Recommended);
        _selectedObfs = ObfsOptions.FirstOrDefault(o => o.Value == profile.ObfsPrefix) ?? ObfsOptions[0];
        _selectedCarrier = CarrierOptions.FirstOrDefault(o => o.Value == profile.Carrier) ?? CarrierOptions[0];
        // Show optional settings immediately when the profile already relies on them, so an edit
        // never looks like a plain connection while silently keeping a custom protocol setup.
        _isAdvancedEditorOpen = HasNonDefaultAdvancedOptions();
        _pendingDelete = null;
        _editorOpen = true;
        RaiseAllPropertiesChanged();
        NotifyCommands();
    }

    public void CancelEditor()
    {
        if (_isSaving || !_editorOpen)
            return;
        _editorOpen = false;
        _editorPassword = string.Empty;
        ClearEditorErrors();
        RaiseAllPropertiesChanged();
        NotifyCommands();
    }

    /// <summary>Shows or hides optional protocol settings without changing any draft value.</summary>
    public void ToggleAdvancedEditor()
    {
        if (!_editorOpen || _isSaving)
            return;
        SetAdvancedEditorOpen(!_isAdvancedEditorOpen);
    }

    private bool HasNonDefaultAdvancedOptions()
    {
        // Recommended is the baseline for newly created profiles. Editing a matching profile should
        // therefore stay compact; legacy or manually customised protocol settings remain visible.
        ClientPresetSettings defaults = ClientPresets.Resolve(ClientPreset.Recommended);
        return _editorPasswordEnv != ClientProfile.DefaultLossy.PasswordEnvironmentVariable
            || _editorFecGeneration != defaults.FecGeneration.ToString(CultureInfo.InvariantCulture)
            || _editorFecRepairs != defaults.FecRepairs.ToString(CultureInfo.InvariantCulture)
            || _editorHarq != defaults.Harq
            || _editorReorder != defaults.Reorder
            || _editorUpstreamStreams
            || !string.IsNullOrWhiteSpace(_editorLookName)
            || (_selectedObfs?.Value ?? ObfsPrefix.Off) != defaults.ObfsPrefix
            || (_selectedCarrier?.Value ?? CarrierSelectionMode.Auto) != defaults.Carrier;
    }

    /// <summary>Applies a preset's protocol settings to the open new-profile draft without saving it.</summary>
    private void ApplyPreset(ClientPreset preset)
    {
        if (!ShowPresetSelector || _isSaving)
            return;

        string lookName = (_editorLookName ?? string.Empty).Trim();
        bool keepLook = preset == ClientPreset.Recommended && lookName.Length > 0;
        ClientPresetSettings settings;
        string? lookErrorKey = null;
        if (keepLook && ClientProfile.IsValidLookName(lookName))
        {
            settings = ClientPresets.Resolve(preset, lookName: lookName);
        }
        else if (keepLook)
        {
            // Keep an invalid look name in the draft so the user can correct it. A nonblank look
            // still turns obfuscation off; the existing field validation explains what is wrong.
            settings = ClientPresets.Resolve(preset) with { ObfsPrefix = ObfsPrefix.Off };
            lookErrorKey = LocKeys.NodesErrorLookName;
        }
        else
        {
            // The upstream-compatible baseline has no QUIC look, so explicitly choosing it clears
            // the look host name along with switching to obfuscation Off.
            settings = ClientPresets.Resolve(preset);
        }

        _editorFecGeneration = settings.FecGeneration.ToString(CultureInfo.InvariantCulture);
        _editorFecRepairs = settings.FecRepairs.ToString(CultureInfo.InvariantCulture);
        _editorHarq = settings.Harq;
        _editorReorder = settings.Reorder;
        _selectedObfs = ObfsOptions.Single(o => o.Value == settings.ObfsPrefix);
        _selectedCarrier = CarrierOptions.Single(o => o.Value == settings.Carrier);
        _editorLookName = keepLook ? lookName : settings.LookName;
        _selectedPreset = PresetOptions.Single(o => o.Value == preset);
        _fecGenErrorKey = null;
        _fecRepErrorKey = null;
        _lookNameErrorKey = lookErrorKey;
        _editorGeneralKey = null;
        _editorGeneralDetail = null;
        if (lookErrorKey is not null)
            SetAdvancedEditorOpen(true);
        RaiseAllPropertiesChanged();
    }

    private void SetAdvancedEditorOpen(bool value)
    {
        if (_isAdvancedEditorOpen == value)
            return;
        _isAdvancedEditorOpen = value;
        RaisePropertyChanged(nameof(IsAdvancedEditorOpen));
        RaisePropertyChanged(nameof(AdvancedEditorToggleLabel));
        RaisePropertyChanged(nameof(EditorUsesAdvancedOptions));
        NotifyCommands();
    }

    /// <summary>Validates and saves the editor form. Persistence errors keep the form open.</summary>
    public async Task SaveEditorAsync()
    {
        if (!_editorOpen || _isSaving)
            return;
        ClearEditorErrors();
        string id = _editorIsNew
            ? (string.IsNullOrWhiteSpace(_editorId) ? Slugify(_editorName) : _editorId.Trim())
            : (_editingId ?? string.Empty);
        ClientProfile? profile = BuildValidatedProfile(id);
        if (profile is null)
        {
            if (HasIdError || HasPasswordEnvError || HasFecGenerationError || HasFecRepairsError
                || HasLookNameError || HasEditorGeneralError)
                SetAdvancedEditorOpen(true);
            RaiseAllPropertiesChanged();
            return;
        }

        SetSaving(true);
        try
        {
            if (_editorIsNew && await _catalog.ExistsAsync(id).ConfigureAwait(true))
            {
                _idErrorKey = LocKeys.NodesErrorIdExists;
                SetAdvancedEditorOpen(true);
                return;
            }

            await _catalog.SaveAsync(id, profile).ConfigureAwait(true);
            if (_passwords is not null && _editorPassword.Length > 0)
                _passwords.Set(id, _editorPassword);
            _editorPassword = string.Empty;
            RaisePropertyChanged(nameof(EditorPassword));
            bool autoActivate = _editorIsNew && _activeStatus == ClientProfileActiveStatus.None;
            if (autoActivate)
            {
                try
                {
                    await _catalog.SetActiveIdAsync(id).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    _activeErrorKey = LocKeys.NodesSetActiveError;
                    _activeErrorDetail = ex.Message;
                }
            }

            _editorOpen = false;
            _pendingDelete = null;
            await LoadCoreAsync().ConfigureAwait(true);
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == id) ?? SelectedProfile;
        }
        catch (ClientProfileCatalogException ex) when (ex.Error == ClientProfileCatalogError.InvalidProfile)
        {
            _editorGeneralKey = LocKeys.NodesErrorInvalidProfile;
            _editorGeneralDetail = ex.Message;
        }
        catch (ClientProfileValidationException ex)
        {
            _editorGeneralKey = LocKeys.NodesErrorInvalidProfile;
            _editorGeneralDetail = ex.Message;
        }
        catch (Exception ex)
        {
            _editorGeneralKey = LocKeys.NodesSaveError;
            _editorGeneralDetail = ex.Message;
        }
        finally
        {
            SetSaving(false);
            RaiseAllPropertiesChanged();
            NotifyCommands();
        }
    }

    private ClientProfile? BuildValidatedProfile(string id)
    {
        bool ok = true;
        if (!ClientProfileCatalog.IsValidId(id))
        {
            _idErrorKey = LocKeys.NodesErrorId;
            ok = false;
        }

        string name = _editorName.Trim();
        if (name.Length == 0 || name.Length > ClientProfile.MaxNameLength || name.Any(char.IsControl))
        {
            _nameErrorKey = LocKeys.NodesErrorName;
            ok = false;
        }

        string host = _editorServerHost.Trim();
        if (host.Length == 0 || host.Length > MaxHostLength || host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            _hostErrorKey = LocKeys.NodesErrorServerHost;
            ok = false;
        }

        bool portOk = int.TryParse(_editorServerPort.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            && port is >= ClientProfile.MinServerPort and <= ClientProfile.MaxServerPort;
        if (!portOk)
        {
            _portErrorKey = LocKeys.NodesErrorServerPort;
            ok = false;
        }

        string passwordEnv = _editorPasswordEnv.Trim();
        if (!IsValidEnvironmentVariable(passwordEnv))
        {
            _envErrorKey = LocKeys.NodesErrorPasswordEnv;
            ok = false;
        }

        bool genOk = int.TryParse(_editorFecGeneration.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int generation)
            && generation is >= ClientProfile.MinFecGeneration and <= ClientProfile.MaxFecGeneration;
        if (!genOk)
        {
            _fecGenErrorKey = LocKeys.NodesErrorFecGeneration;
            ok = false;
        }

        bool repairsOk = int.TryParse(_editorFecRepairs.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int repairs)
            && repairs is >= ClientProfile.MinFecRepairs and <= ClientProfile.MaxFecRepairs;
        if (!repairsOk)
        {
            _fecRepErrorKey = LocKeys.NodesErrorFecRepairs;
            ok = false;
        }
        else if (_editorHarq && repairs == 0)
        {
            _fecRepErrorKey = LocKeys.NodesErrorHarqNeedsRepairs;
            ok = false;
        }

        string lookName = (_editorLookName ?? string.Empty).Trim();
        bool hasLookName = lookName.Length > 0;
        if (hasLookName && !ClientProfile.IsValidLookName(lookName))
        {
            _lookNameErrorKey = LocKeys.NodesErrorLookName;
            ok = false;
        }
        else if (hasLookName && (_selectedObfs?.Value ?? ObfsPrefix.Off) != ObfsPrefix.Off)
        {
            _lookNameErrorKey = LocKeys.NodesErrorLookNameObfs;
            ok = false;
        }
        else if (hasLookName && (_selectedCarrier?.Value ?? CarrierSelectionMode.Auto) == CarrierSelectionMode.FakeTcp)
        {
            _lookNameErrorKey = LocKeys.NodesErrorLookNameCarrier;
            ok = false;
        }

        if (!ok)
            return null;

        var profile = new ClientProfile
        {
            Name = name,
            ServerHost = host,
            ServerPort = port,
            PasswordEnvironmentVariable = passwordEnv,
            FecGeneration = generation,
            FecRepairs = repairs,
            Harq = _editorHarq,
            Reorder = _editorReorder,
            ObfsPrefix = _selectedObfs?.Value ?? ObfsPrefix.Off,
            Carrier = _selectedCarrier?.Value ?? CarrierSelectionMode.Auto,
            UpstreamStreams = _editorUpstreamStreams,
            LookName = hasLookName ? lookName : null,
        };

        try
        {
            profile.Validate();
        }
        catch (ClientProfileValidationException)
        {
            _editorGeneralKey = LocKeys.NodesErrorGeneric;
            return null;
        }

        return profile;
    }

    private static bool IsValidEnvironmentVariable(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > ClientProfile.MaxEnvironmentVariableLength || value[0] is < 'A' or > 'Z')
            return false;
        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
                return false;
        }

        return true;
    }

    /// <summary>Suggests a catalog id from a display name; callers can still edit the id field.</summary>
    public static string Slugify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "profile";
        var builder = new StringBuilder();
        bool dashPending = false;
        foreach (char c in name.Trim().ToLowerInvariant())
        {
            bool simple = c is (>= 'a' and <= 'z') or (>= '0' and <= '9');
            if (!simple)
            {
                dashPending = true;
                continue;
            }

            if (dashPending && builder.Length > 0 && builder.Length < ClientProfileCatalog.MaxIdLength - 1)
                builder.Append('-');
            dashPending = false;
            if (builder.Length < ClientProfileCatalog.MaxIdLength)
                builder.Append(c);
        }

        string result = builder.ToString().Trim('-');
        if (result.Length == 0)
            result = "profile";
        if (!ClientProfileCatalog.IsValidId(result))
            result = "profile";
        return result;
    }

    private void ClearEditorErrors()
    {
        _idErrorKey = null;
        _nameErrorKey = null;
        _hostErrorKey = null;
        _portErrorKey = null;
        _envErrorKey = null;
        _fecGenErrorKey = null;
        _fecRepErrorKey = null;
        _lookNameErrorKey = null;
        _editorGeneralKey = null;
        _editorGeneralDetail = null;
    }

    public void RequestDeleteSelected()
    {
        if (_isSaving || _selectedProfile is not { } item)
            return;
        _pendingDelete = item;
        _deleteErrorKey = null;
        _deleteErrorDetail = null;
        RaisePropertyChanged(nameof(HasPendingDelete));
        RaisePropertyChanged(nameof(PendingDeleteTitle));
        RaisePropertyChanged(nameof(PendingDeleteBody));
        NotifyCommands();
    }

    public void CancelDelete()
    {
        if (_isSaving || _pendingDelete is null)
            return;
        _pendingDelete = null;
        RaisePropertyChanged(nameof(HasPendingDelete));
        RaisePropertyChanged(nameof(PendingDeleteTitle));
        RaisePropertyChanged(nameof(PendingDeleteBody));
        NotifyCommands();
    }

    /// <summary>Deletes the profile after the explicit two-step confirmation.</summary>
    public async Task ConfirmDeleteAsync()
    {
        if (_pendingDelete is not { } item || _isSaving)
            return;
        _deleteErrorKey = null;
        _deleteErrorDetail = null;
        SetSaving(true);
        try
        {
            await _catalog.DeleteAsync(item.Id).ConfigureAwait(true);
            _passwords?.Remove(item.Id);
            bool secretCleanupFailed = false;
            if (_profileSecretRemoved is not null)
            {
                try
                {
                    _profileSecretRemoved(item.Id);
                }
                catch (Exception)
                {
                    // The catalog entry is already gone. Keep removing it from the UI and memory, but
                    // surface a localized error; never echo an exception message from secret storage.
                    secretCleanupFailed = true;
                }
            }
            _pendingDelete = null;
            if (string.Equals(_selectedProfile?.Id, item.Id, StringComparison.Ordinal))
                SelectedProfile = null;
            if (string.Equals(_editingId, item.Id, StringComparison.Ordinal))
            {
                _editorOpen = false;
                _editorPassword = string.Empty;
            }
            await LoadCoreAsync().ConfigureAwait(true);
            if (secretCleanupFailed)
                _deleteErrorKey = LocKeys.NodesDeleteError;
        }
        catch (Exception ex)
        {
            _deleteErrorKey = LocKeys.NodesDeleteError;
            _deleteErrorDetail = ex.Message;
        }
        finally
        {
            SetSaving(false);
            RaiseAllPropertiesChanged();
            NotifyCommands();
        }
    }

    /// <summary>Runs the bounded direct TCP probe for the selected profile, if a probe is available.</summary>
    public async Task ProbeSelectedAsync()
    {
        if (_probe is null || _isProbing || _selectedProfile is not { } item)
            return;
        string probedId = item.Id;
        ClientProfile probedProfile = item.Profile;
        SetProbing(true);
        NodeLatencyResult result;
        try
        {
            result = await _probe.ProbeAsync(item.Profile, _latencyTimeout).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            result = new NodeLatencyResult { State = NodeLatencyState.Cancelled, Error = "Cancelled." };
        }
        catch (Exception ex)
        {
            result = new NodeLatencyResult { State = NodeLatencyState.Failed, Error = ex.Message };
        }
        finally
        {
            SetProbing(false);
        }

        // Reload or changing the active profile may have rebuilt the row while the probe was in flight.
        // Apply the result only to the current row for the same profile contents; never attach a stale
        // measurement to a deleted row or to a profile that was edited during the probe.
        ProfileItemViewModel? current = Profiles.FirstOrDefault(p => string.Equals(p.Id, probedId, StringComparison.Ordinal));
        if (current is not null && Equals(current.Profile, probedProfile))
            current.SetLatencyResult(result.State, result.State == NodeLatencyState.Success ? result.Elapsed : null);
        RaiseAllPropertiesChanged();
        NotifyCommands();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (ProfileItemViewModel item in Profiles)
        {
            item.RefreshLocalized();
            item.RefreshPasswordStatus();
        }
        foreach (ObfsOptionViewModel option in ObfsOptions)
            option.RefreshLocalized();
        foreach (CarrierOptionViewModel option in CarrierOptions)
            option.RefreshLocalized();
        foreach (PresetOptionViewModel option in PresetOptions)
            option.RefreshLocalized();
        RebuildInvalidProfiles();
        RaiseAllPropertiesChanged();
        NotifyCommands();
    }

    internal string DescribePassword(ClientProfile profile, string id)
    {
        PasswordSource source = _passwords?.GetPasswordSource(id, profile) ?? PasswordSource.None;
        return _loc[source switch
        {
            PasswordSource.InMemory => LocKeys.NodesPasswordStatusSet,
            PasswordSource.Environment => LocKeys.NodesPasswordStatusEnvironment,
            _ => LocKeys.NodesPasswordStatusMissing,
        }];
    }

    private void OnPasswordsChanged(object? sender, EventArgs e)
    {
        foreach (ProfileItemViewModel item in Profiles)
            item.RefreshPasswordStatus();
        RaisePropertyChanged(nameof(EditorHasStoredPassword));
        RaisePropertyChanged(nameof(EditorPasswordHint));
    }

    private void SetLoading(bool value)
    {
        if (_isLoading == value)
            return;
        _isLoading = value;
        RaisePropertyChanged(nameof(IsLoading));
        RaisePropertyChanged(nameof(IsBusy));
        RaisePropertyChanged(nameof(ShowEmptyState));
        NotifyCommands();
    }

    private void SetSaving(bool value)
    {
        if (_isSaving == value)
            return;
        _isSaving = value;
        RaisePropertyChanged(nameof(IsSaving));
        RaisePropertyChanged(nameof(IsBusy));
        RaisePropertyChanged(nameof(IsPresetSelectorEnabled));
        NotifyCommands();
    }

    private void SetProbing(bool value)
    {
        if (_isProbing == value)
            return;
        _isProbing = value;
        RaisePropertyChanged(nameof(IsProbing));
        RaisePropertyChanged(nameof(IsBusy));
        RaisePropertyChanged(nameof(ProbeLabel));
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        ReloadCommand.NotifyCanExecuteChanged();
        BeginCreateCommand.NotifyCanExecuteChanged();
        SetActiveCommand.NotifyCanExecuteChanged();
        EditSelectedCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        ProbeSelectedCommand.NotifyCanExecuteChanged();
        CancelEditorCommand.NotifyCanExecuteChanged();
        SaveEditorCommand.NotifyCanExecuteChanged();
        ToggleAdvancedEditorCommand.NotifyCanExecuteChanged();
        CancelDeleteCommand.NotifyCanExecuteChanged();
        ConfirmDeleteCommand.NotifyCanExecuteChanged();
        RetryLoadCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _loc.LanguageChanged -= OnLanguageChanged;
        if (_passwords is not null)
            _passwords.Changed -= OnPasswordsChanged;
        Export.Dispose();
    }
}

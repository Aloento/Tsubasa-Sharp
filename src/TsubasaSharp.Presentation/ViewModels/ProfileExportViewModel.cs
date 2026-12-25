using System.ComponentModel;
using System.Text;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using TsubasaSharp.Share;

namespace TsubasaSharp.Presentation;

/// <summary>Output layout of a secret-free profile export.</summary>
public enum ProfileExportFormat
{
    Json = 0,
    Text = 1,
}

/// <summary>One selectable secret-free export format.</summary>
public sealed class ProfileExportFormatOptionViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public ProfileExportFormatOptionViewModel(LocalizationService loc, ProfileExportFormat value)
    {
        _loc = loc;
        Value = value;
    }

    public ProfileExportFormat Value { get; }
    public string Label => _loc[Value == ProfileExportFormat.Json ? LocKeys.ProfileExportFormatJson : LocKeys.ProfileExportFormatText];
    internal void RefreshLocalized() => RaisePropertyChanged(nameof(Label));
    public override string ToString() => Label;
}

/// <summary>
/// Export panel for the selected catalog profile. Secret-free JSON/text comes from ShareExport; the
/// password-bearing share URI comes from ShareUriCodec and is created only after an explicit action. The
/// view owns clipboard and file-picker calls; this type keeps state, writes the chosen file safely,
/// reports localized feedback, and clears every generated output when the panel closes or the selection
/// changes. Secrets are never logged; a share URI is written only to a file the user explicitly chose.
/// </summary>
public sealed class ProfileExportViewModel : ObservableObject, IDisposable
{
    // ShareExport and ShareUriCodec validate the password even when it is not part of their output.
    private const string RedactedExportPassword = "not-a-secret-placeholder-for-redacted-export";

    private readonly ProfilesViewModel _profiles;
    private readonly LocalizationService _loc;
    private readonly ProfilePasswordStore? _passwords;

    private ProfileItemViewModel? _target;
    private bool _isOpen;
    private bool _isBusy;
    private ProfileExportFormatOptionViewModel _selectedFormat;
    private string _secretFreeOutput = string.Empty;
    private string? _shareUriOutput;
    private string? _errorKey;
    private string? _successKey;
    private bool _disposed;

    public ProfileExportViewModel(ProfilesViewModel profiles, LocalizationService loc, ProfilePasswordStore? passwords = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(loc);
        _profiles = profiles;
        _loc = loc;
        _passwords = passwords;
        FormatOptions =
        [
            new(loc, ProfileExportFormat.Json),
            new(loc, ProfileExportFormat.Text),
        ];
        _selectedFormat = FormatOptions[0];

        OpenCommand = new RelayCommand(Open, () => !IsBusy && !IsOpen && _profiles.SelectedProfile is not null);
        CloseCommand = new RelayCommand(Close, () => !IsBusy);
        GenerateShareUriCommand = new RelayCommand(GenerateShareUri, () => CanGenerateShareUri);

        _loc.LanguageChanged += OnLanguageChanged;
        _profiles.PropertyChanged += OnProfilesPropertyChanged;
        if (_passwords is not null)
            _passwords.Changed += OnPasswordsChanged;
    }

    public IReadOnlyList<ProfileExportFormatOptionViewModel> FormatOptions { get; }
    public RelayCommand OpenCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand GenerateShareUriCommand { get; }

    public bool IsOpen => _isOpen;
    public bool IsBusy => _isBusy;

    public string TargetId => _target?.Id ?? string.Empty;
    public string ProfileName => _target?.Name ?? string.Empty;
    public string TargetText => _target is null
        ? string.Empty
        : _loc.Format(LocKeys.ProfileExportTargetFormat, _target.Name, _target.Id);

    public ProfileExportFormatOptionViewModel SelectedFormat
    {
        get => _selectedFormat;
        set
        {
            if (value is null || ReferenceEquals(_selectedFormat, value))
                return;
            _selectedFormat = value;
            RaisePropertyChanged();
            ClearFeedback();
            RebuildSecretFreeOutput();
            RaisePropertyChanged(nameof(SuggestedSecretFreeFileName));
        }
    }

    /// <summary>Secret-free JSON or text for the selected profile; never contains the password.</summary>
    public string SecretFreeOutput => _secretFreeOutput;
    public bool CanCopySecretFree => _isOpen && !_isBusy && !string.IsNullOrEmpty(_secretFreeOutput);
    public bool CanSaveSecretFree => _isOpen && !_isBusy && !string.IsNullOrEmpty(_secretFreeOutput);

    /// <summary>Localized warning about the credential contained in the share URI.</summary>
    public string ShareWarningText => _loc[LocKeys.ProfileExportShareWarning];

    /// <summary>Explains where the password comes from, or why a share URI cannot be created yet.</summary>
    public string ShareUriHint
    {
        get
        {
            if (_target is null)
                return string.Empty;
            if (string.IsNullOrEmpty(ResolvePassword(_target)))
                return _loc.Format(LocKeys.ProfileExportShareHintNoPassword, _target.PasswordEnvironmentVariable);
            return TargetCanGenerateShareUri
                ? _loc[LocKeys.ProfileExportShareHintReady]
                : _loc[LocKeys.ProfileExportShareHintInvalid];
        }
    }

    public bool CanGenerateShareUri => _isOpen && !_isBusy && TargetCanGenerateShareUri;
    public bool HasShareUri => _shareUriOutput is not null;
    /// <summary>The password-bearing v1 share URI; empty until explicitly generated and after close.</summary>
    public string ShareUriOutput => _shareUriOutput ?? string.Empty;
    public bool CanCopyShareUri => _isOpen && !_isBusy && _shareUriOutput is not null;
    public bool CanSaveShareUri => _isOpen && !_isBusy && _shareUriOutput is not null;

    public string SuggestedSecretFreeFileName => BuildSuggestedFileName(
        "tsubasa-profile-", TargetId, _selectedFormat.Value == ProfileExportFormat.Json ? ".json" : ".txt");
    public string SuggestedShareUriFileName => BuildSuggestedFileName("tsubasa-share-", TargetId, ".txt");

    public bool HasError => _errorKey is not null;
    public string ErrorText => _errorKey is null ? string.Empty : _loc[_errorKey];
    public bool HasSuccess => _successKey is not null;
    public string SuccessText => _successKey is null ? string.Empty : _loc[_successKey];

    private bool TargetCanGenerateShareUri => _target is not null && BuildShareUri() is not null;

    /// <summary>Opens the panel for the current selection with clean feedback and no previous URI.</summary>
    public void Open()
    {
        if (IsOpen || IsBusy)
            return;
        ProfileItemViewModel? target = _profiles.SelectedProfile;
        if (target is null)
            return;
        ClearFeedback();
        _target = target;
        _shareUriOutput = null;
        _isOpen = true;
        RaisePropertyChanged(nameof(IsOpen));
        RaiseTargetChanged();
        RebuildSecretFreeOutput();
        RaiseShareStateChanged();
        NotifyCommands();
    }

    /// <summary>Closes the panel and clears every generated output, including any share URI.</summary>
    public void Close()
    {
        if (IsBusy)
            return;
        CloseCore();
    }

    /// <summary>
    /// Builds the v1 share URI for the open target using the in-memory password first and the profile's
    /// environment variable otherwise. Returns null when no password is available or the data cannot be
    /// represented. The result is a secret; callers must not log it.
    /// </summary>
    public string? BuildShareUri()
    {
        if (_target is not { } target)
            return null;
        string? password = ResolvePassword(target);
        if (string.IsNullOrEmpty(password))
            return null;
        try
        {
            return ShareUriCodec.Encode(ShareProfileMapping.FromClientProfile(target.Profile, password));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Creates and reveals the password-bearing share URI. Requires an explicit user action.</summary>
    public void GenerateShareUri()
    {
        if (!IsOpen || IsBusy)
            return;
        ClearFeedback();
        string? uri = BuildShareUri();
        if (uri is null)
        {
            SetError(LocKeys.ProfileExportGenerateFailed);
            return;
        }
        _shareUriOutput = uri;
        RaiseShareUriChanged();
    }

    /// <summary>Called by the view after it attempts to write the secret-free export to the clipboard.</summary>
    public void ReportSecretFreeCopyResult(bool copied)
    {
        if (!IsOpen)
            return;
        if (copied)
            SetSuccess(LocKeys.ProfileExportCopySuccess);
        else
            SetError(LocKeys.ProfileExportCopyFailure);
    }

    /// <summary>Called by the view after it attempts to write the generated share URI to the clipboard.</summary>
    public void ReportShareUriCopyResult(bool copied)
    {
        if (!IsOpen)
            return;
        if (copied && _shareUriOutput is not null)
            SetSuccess(LocKeys.ProfileExportShareCopySuccess);
        else
            SetError(LocKeys.ProfileExportShareCopyFailure);
    }

    /// <summary>Called by the view when the save dialog cannot be opened or yields no local path.</summary>
    public void ReportFilePickerUnavailable()
    {
        if (!IsOpen || IsBusy)
            return;
        ClearFeedback();
        SetError(LocKeys.ProfileExportPickerUnavailable);
    }

    /// <summary>Saves the secret-free export as BOM-free UTF-8 to the path chosen in the save dialog.</summary>
    public async Task SaveSecretFreeAsync(string? path)
    {
        if (!IsOpen || IsBusy || string.IsNullOrEmpty(_secretFreeOutput))
            return;
        await SaveCoreAsync(path, _secretFreeOutput, LocKeys.ProfileExportSaveSuccess).ConfigureAwait(true);
    }

    /// <summary>
    /// Saves the generated share URI to the path chosen in the save dialog. The destination file then
    /// contains the connection password; the warning stays visible in the panel while this happens.
    /// </summary>
    public async Task SaveShareUriAsync(string? path)
    {
        if (!IsOpen || IsBusy || _shareUriOutput is null)
            return;
        await SaveCoreAsync(path, _shareUriOutput, LocKeys.ProfileExportShareSaveSuccess).ConfigureAwait(true);
    }

    private async Task SaveCoreAsync(string? path, string text, string successKey)
    {
        ClearFeedback();
        if (string.IsNullOrWhiteSpace(path))
        {
            SetError(LocKeys.ProfileExportPickerUnavailable);
            return;
        }
        SetBusy(true);
        try
        {
            await using (Stream destination = LogExportWorkflow.OpenFileForOverwrite(path))
                await LogExportWorkflow.WriteAsync(destination, text).ConfigureAwait(true);
            SetSuccess(successKey);
        }
        catch (Exception)
        {
            SetError(LocKeys.ProfileExportSaveFailure);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private string? ResolvePassword(ProfileItemViewModel target) =>
        _passwords?.GetAvailablePassword(target.Id, target.Profile);

    private void RebuildSecretFreeOutput()
    {
        string output = string.Empty;
        if (_target is not null)
        {
            try
            {
                ShareProfile share = ShareProfileMapping.FromClientProfile(_target.Profile, RedactedExportPassword);
                output = _selectedFormat.Value == ProfileExportFormat.Json
                    ? ShareExport.ToJson(share)
                    : ShareExport.ToText(share);
            }
            catch (Exception)
            {
                output = string.Empty;
            }
        }
        if (string.Equals(_secretFreeOutput, output, StringComparison.Ordinal))
            return;
        _secretFreeOutput = output;
        RaiseSecretFreeChanged();
    }

    private void CloseCore()
    {
        bool wasOpen = _isOpen;
        _target = null;
        _isOpen = false;
        _shareUriOutput = null;
        if (!string.IsNullOrEmpty(_secretFreeOutput))
        {
            _secretFreeOutput = string.Empty;
            RaiseSecretFreeChanged();
        }
        ClearFeedback();
        if (wasOpen)
        {
            RaisePropertyChanged(nameof(IsOpen));
            RaiseTargetChanged();
            RaiseShareStateChanged();
        }
        NotifyCommands();
    }

    private void SetError(string key)
    {
        bool hadSuccess = _successKey is not null;
        _errorKey = key;
        _successKey = null;
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(ErrorText));
        if (hadSuccess)
            RaisePropertyChanged(nameof(HasSuccess));
        RaisePropertyChanged(nameof(SuccessText));
    }

    private void SetSuccess(string key)
    {
        bool hadError = _errorKey is not null;
        _errorKey = null;
        _successKey = key;
        if (hadError)
            RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(ErrorText));
        RaisePropertyChanged(nameof(HasSuccess));
        RaisePropertyChanged(nameof(SuccessText));
    }

    private void ClearFeedback()
    {
        if (_errorKey is null && _successKey is null)
            return;
        _errorKey = null;
        _successKey = null;
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(ErrorText));
        RaisePropertyChanged(nameof(HasSuccess));
        RaisePropertyChanged(nameof(SuccessText));
    }

    private void SetBusy(bool value)
    {
        if (_isBusy == value)
            return;
        _isBusy = value;
        RaisePropertyChanged(nameof(IsBusy));
        RaisePropertyChanged(nameof(CanCopySecretFree));
        RaisePropertyChanged(nameof(CanSaveSecretFree));
        RaisePropertyChanged(nameof(CanGenerateShareUri));
        RaisePropertyChanged(nameof(CanCopyShareUri));
        RaisePropertyChanged(nameof(CanSaveShareUri));
        NotifyCommands();
        // A selection change during a save is deferred so the write can finish; close once idle.
        if (!value && _isOpen && !ReferenceEquals(_target, _profiles.SelectedProfile))
            CloseCore();
    }

    private void RaiseTargetChanged()
    {
        RaisePropertyChanged(nameof(TargetId));
        RaisePropertyChanged(nameof(ProfileName));
        RaisePropertyChanged(nameof(TargetText));
        RaisePropertyChanged(nameof(SuggestedSecretFreeFileName));
        RaisePropertyChanged(nameof(SuggestedShareUriFileName));
    }

    private void RaiseSecretFreeChanged()
    {
        RaisePropertyChanged(nameof(SecretFreeOutput));
        RaisePropertyChanged(nameof(CanCopySecretFree));
        RaisePropertyChanged(nameof(CanSaveSecretFree));
        RaisePropertyChanged(nameof(SuggestedSecretFreeFileName));
    }

    private void RaiseShareUriChanged()
    {
        RaisePropertyChanged(nameof(HasShareUri));
        RaisePropertyChanged(nameof(ShareUriOutput));
        RaisePropertyChanged(nameof(CanCopyShareUri));
        RaisePropertyChanged(nameof(CanSaveShareUri));
    }

    private void RaiseShareStateChanged()
    {
        RaisePropertyChanged(nameof(ShareWarningText));
        RaisePropertyChanged(nameof(ShareUriHint));
        RaisePropertyChanged(nameof(CanGenerateShareUri));
        RaiseShareUriChanged();
        GenerateShareUriCommand.NotifyCanExecuteChanged();
    }

    private void NotifyCommands()
    {
        OpenCommand.NotifyCanExecuteChanged();
        CloseCommand.NotifyCanExecuteChanged();
        GenerateShareUriCommand.NotifyCanExecuteChanged();
    }

    private void OnProfilesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProfilesViewModel.SelectedProfile))
            return;
        if (_isOpen && !ReferenceEquals(_target, _profiles.SelectedProfile) && !IsBusy)
            CloseCore();
        OpenCommand.NotifyCanExecuteChanged();
    }

    private void OnPasswordsChanged(object? sender, EventArgs e)
    {
        if (!_isOpen)
            return;
        // A generated URI embeds the password it was built from, so never leave a stale one on screen.
        bool hadUri = _shareUriOutput is not null;
        _shareUriOutput = null;
        ClearFeedback();
        if (hadUri)
            RaiseShareUriChanged();
        RaiseShareStateChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (ProfileExportFormatOptionViewModel option in FormatOptions)
            option.RefreshLocalized();
        RaisePropertyChanged(nameof(TargetText));
        RaisePropertyChanged(nameof(ShareWarningText));
        RaisePropertyChanged(nameof(ShareUriHint));
        RaiseAllPropertiesChanged();
        NotifyCommands();
    }

    /// <summary>Builds a dialog file name from the catalog id without path separators or control characters.</summary>
    public static string BuildSuggestedFileName(string prefix, string id, string extension)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(extension);
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(id.Length);
        foreach (char c in id)
        {
            builder.Append(char.IsControl(c) || Array.IndexOf(invalid, c) >= 0 || c is '/' or '\\' ? '-' : c);
        }
        string stem = builder.ToString().Trim(' ', '.', '-');
        if (stem.Length == 0)
            stem = "profile";
        if (stem.Length > 64)
            stem = stem[..64];
        return prefix + stem + extension;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _loc.LanguageChanged -= OnLanguageChanged;
        _profiles.PropertyChanged -= OnProfilesPropertyChanged;
        if (_passwords is not null)
            _passwords.Changed -= OnPasswordsChanged;
        _target = null;
        _shareUriOutput = null;
        _secretFreeOutput = string.Empty;
    }
}

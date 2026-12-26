using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using TsubasaSharp.Share;
using System.Globalization;

namespace TsubasaSharp.Presentation;

/// <summary>
/// UI-agnostic share import state: decodes pasted text or a UTF-8 file through ShareImport, saves the
/// resulting profile through the catalog, and keeps the imported password only in ProfilePasswordStore.
/// Nothing here logs, formats, or otherwise exposes the share URI or password. The caller supplies the
/// profile reload callback so the owning shell can refresh its Nodes page after a successful import.
/// </summary>
public sealed class ShareImportViewModel : ObservableObject, IDisposable
{
    private readonly IProfileCatalog _catalog;
    private readonly LocalizationService _loc;
    private readonly ProfilePasswordStore? _passwords;
    private readonly Func<string, Task>? _onSaved;

    private ShareProfile? _pendingShare;
    private ClientProfile? _pendingProfile;
    private string? _pendingId;
    private bool _isOpen;
    private bool _isBusy;
    private string _shareTextInput = string.Empty;
    private string? _errorKey;
    private string? _errorDetail;
    private int? _errorFormatArg;
    private string? _successKey;
    private string? _successProfileName;
    private string? _successDetail;
    private bool _disposed;

    public ShareImportViewModel(
        IProfileCatalog catalog,
        LocalizationService loc,
        ProfilePasswordStore? passwords = null,
        Func<string, Task>? onSaved = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(loc);
        _catalog = catalog;
        _loc = loc;
        _passwords = passwords;
        _onSaved = onSaved;

        OpenCommand = new RelayCommand(Open, () => !IsBusy);
        CloseCommand = new RelayCommand(Close, () => !IsBusy);
        ImportTextCommand = new AsyncRelayCommand(ImportTextAsync, () => !IsBusy && !HasPendingOverwrite);
        ConfirmOverwriteCommand = new AsyncRelayCommand(ConfirmOverwriteAsync, () => !IsBusy && HasPendingOverwrite);
        ImportAsCopyCommand = new AsyncRelayCommand(ImportAsCopyAsync, () => !IsBusy && HasPendingOverwrite);
        CancelOverwriteCommand = new RelayCommand(CancelOverwrite, () => !IsBusy && HasPendingOverwrite);
        DismissSuccessCommand = new RelayCommand(DismissSuccess);
        _loc.LanguageChanged += OnLanguageChanged;
    }

    public RelayCommand OpenCommand { get; }
    public RelayCommand CloseCommand { get; }
    public AsyncRelayCommand ImportTextCommand { get; }
    public AsyncRelayCommand ConfirmOverwriteCommand { get; }
    /// <summary>Imports the pending share under the next free copy id, keeping the existing profile untouched.</summary>
    public AsyncRelayCommand ImportAsCopyCommand { get; }
    public RelayCommand CancelOverwriteCommand { get; }
    public RelayCommand DismissSuccessCommand { get; }

    public bool IsOpen => _isOpen;
    public bool IsBusy => _isBusy;

    /// <summary>Bound to the share-URI box. Cleared on close and after a successful import.</summary>
    public string ShareTextInput
    {
        get => _shareTextInput;
        set => SetProperty(ref _shareTextInput, value ?? string.Empty);
    }

    public bool HasPendingOverwrite => _pendingShare is not null && _pendingId is not null && _pendingProfile is not null;
    public string PendingOverwriteTitle => _loc[LocKeys.ShareOverwriteTitle];
    public string PendingOverwriteBody => HasPendingOverwrite
        ? _loc.Format(LocKeys.ShareOverwriteBody, _pendingId!, _pendingShare!.Name)
        : string.Empty;

    public bool HasError => _errorKey is not null;
    public string ErrorText => _errorKey is null
        ? string.Empty
        : _errorFormatArg is int arg ? _loc.Format(_errorKey, arg) : _loc[_errorKey];
    public string ErrorDetail => _errorDetail ?? string.Empty;
    public bool HasErrorDetail => !string.IsNullOrEmpty(_errorDetail);

    public bool HasSuccess => _successKey is not null;
    public string SuccessText => _successKey is null
        ? string.Empty
        : _loc.Format(_successKey, _successProfileName ?? string.Empty);
    public string SuccessDetail => _successDetail ?? string.Empty;
    public bool HasSuccessDetail => !string.IsNullOrEmpty(_successDetail);

    /// <summary>Opens the import panel with an empty, clean secret input.</summary>
    public void Open()
    {
        if (_isOpen || IsBusy)
            return;
        ClearError();
        ClearPending();
        ClearSuccess();
        ShareTextInput = string.Empty;
        _isOpen = true;
        RaisePropertyChanged(nameof(IsOpen));
        NotifyCommands();
    }

    /// <summary>Closes the panel and discards any pending secret input or overwrite confirmation.</summary>
    public void Close()
    {
        if (IsBusy)
            return;
        ClearError();
        ClearPending();
        ShareTextInput = string.Empty;
        if (_isOpen)
        {
            _isOpen = false;
            RaisePropertyChanged(nameof(IsOpen));
        }
        NotifyCommands();
    }

    /// <summary>Decodes and saves pasted text. Every failure is localized and never throws into the UI.</summary>
    public async Task ImportTextAsync()
    {
        if (IsBusy || HasPendingOverwrite)
            return;
        ClearError();
        SetBusy(true);
        try
        {
            ShareImportResult result = ShareImport.ImportText(_shareTextInput);
            await HandleResultAsync(result, fromFile: false).ConfigureAwait(true);
        }
        catch (Exception)
        {
            SetError(LocKeys.ShareErrorGeneric, null);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Reads and imports a UTF-8 share URI file. A null/blank/missing path is reported in-page.</summary>
    public async Task ImportFileAsync(string? path)
    {
        if (IsBusy || HasPendingOverwrite)
            return;
        ClearError();
        SetBusy(true);
        try
        {
            ShareImportResult result = ShareImport.ImportFile(path);
            await HandleResultAsync(result, fromFile: true).ConfigureAwait(true);
        }
        catch (Exception)
        {
            SetError(LocKeys.ShareErrorGeneric, null);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Called by the view when the OS file picker cannot be opened or has no local path.</summary>
    public void ReportFilePickerUnavailable()
    {
        if (IsBusy || HasPendingOverwrite)
            return;
        ClearError();
        SetError(LocKeys.ShareErrorPickerUnavailable, null);
    }

    /// <summary>Confirms replacing the existing profile with the pending decoded share. Keeps state on failure.</summary>
    public async Task ConfirmOverwriteAsync()
    {
        if (IsBusy || !HasPendingOverwrite)
            return;
        ClearError();
        SetBusy(true);
        try
        {
            await SaveAsync(_pendingId!, _pendingProfile!, _pendingShare!).ConfigureAwait(true);
        }
        catch (Exception)
        {
            SetError(LocKeys.ShareErrorGeneric, null);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// Saves the pending share as a new profile when its preferred id is already taken. The existing
    /// profile and its password stay untouched; the copy gets its own password entry and the active
    /// profile only moves when no profile was active yet. A failed save keeps the pending share so the
    /// user can retry or cancel.
    /// </summary>
    public async Task ImportAsCopyAsync()
    {
        if (IsBusy || !HasPendingOverwrite)
            return;
        ClearError();
        SetBusy(true);
        try
        {
            (string? copyId, int copyNumber) = await FindAvailableCopyIdAsync(_pendingId!).ConfigureAwait(true);
            if (copyId is null)
            {
                SetError(LocKeys.ShareErrorCopyUnavailable, null);
                return;
            }

            ClientProfile copyProfile = _pendingProfile! with { Name = BuildCopyName(_pendingProfile!.Name, copyNumber) };
            copyProfile.Validate();
            await SaveAsync(copyId, copyProfile, _pendingShare!).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetError(LocKeys.ShareErrorCheckFailed, ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Builds a valid copy id for <paramref name="copyNumber"/> (2 or higher), shortened to the catalog limit.</summary>
    public static string BuildCopyId(string baseId, int copyNumber)
    {
        if (copyNumber < 2 || baseId.Length == 0)
            throw new ArgumentOutOfRangeException(nameof(copyNumber));
        string suffix = "-" + copyNumber.ToString(CultureInfo.InvariantCulture);
        int room = ClientProfileCatalog.MaxIdLength - suffix.Length;
        string stem = (baseId.Length > room ? baseId[..Math.Max(room, 0)] : baseId).TrimEnd('-');
        if (stem.Length == 0)
            stem = "profile";
        return stem + suffix;
    }

    /// <summary>Gives a copied profile a distinct display name so both rows stay easy to tell apart.</summary>
    public static string BuildCopyName(string baseName, int copyNumber)
    {
        if (copyNumber < 2 || string.IsNullOrWhiteSpace(baseName))
            throw new ArgumentOutOfRangeException(nameof(copyNumber));
        string suffix = copyNumber == 2 ? " (copy)" : " (copy " + (copyNumber - 1).ToString(CultureInfo.InvariantCulture) + ")";
        int room = Math.Max(ClientProfile.MaxNameLength - suffix.Length, 0);
        string stem = baseName.Trim();
        if (stem.Length > room)
        {
            stem = stem[..room];
            if (stem.Length > 0 && char.IsHighSurrogate(stem[^1]))
                stem = stem[..^1];
            stem = stem.TrimEnd();
        }

        if (stem.Length == 0)
            stem = "profile";
        return stem + suffix;
    }

    private async Task<(string? Id, int CopyNumber)> FindAvailableCopyIdAsync(string baseId)
    {
        for (int copyNumber = 2; copyNumber <= 10000; copyNumber++)
        {
            string candidate = BuildCopyId(baseId, copyNumber);
            if (!ClientProfileCatalog.IsValidId(candidate))
                continue;
            if (!await _catalog.ExistsAsync(candidate).ConfigureAwait(true))
                return (candidate, copyNumber);
        }

        return (null, 0);
    }

    public void CancelOverwrite()
    {
        if (IsBusy || !HasPendingOverwrite)
            return;
        ClearError();
        ClearPending();
    }

    public void DismissSuccess()
    {
        if (IsBusy)
            return;
        ClearSuccess();
    }

    private async Task HandleResultAsync(ShareImportResult result, bool fromFile)
    {
        if (!result.Success)
        {
            ApplyImportError(result, fromFile);
            return;
        }

        ShareProfile share = result.Profile!;
        ClientProfile profile;
        string id;
        try
        {
            id = ProfilesViewModel.Slugify(share.Name);
            profile = share.ToClientProfile();
            profile.Validate();
        }
        catch (Exception)
        {
            SetError(LocKeys.ShareErrorInvalidUri, null);
            return;
        }

        bool exists;
        try
        {
            exists = await _catalog.ExistsAsync(id).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetError(LocKeys.ShareErrorCheckFailed, ex.Message);
            return;
        }

        if (exists)
        {
            _pendingShare = share;
            _pendingId = id;
            _pendingProfile = profile;
            RaisePendingChanged();
            return;
        }

        await SaveAsync(id, profile, share).ConfigureAwait(true);
    }

    private async Task SaveAsync(string id, ClientProfile profile, ShareProfile share)
    {
        try
        {
            await _catalog.SaveAsync(id, profile).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetError(LocKeys.ShareErrorSaveFailed, ex.Message);
            return;
        }

        // Only after the profile file is safely written does the secret enter the memory-only store.
        _passwords?.Set(id, share.Password);

        string successKey = LocKeys.ShareSuccessImported;
        string? successDetail = null;
        try
        {
            ClientProfileCatalogSnapshot snapshot = await _catalog.LoadAsync().ConfigureAwait(true);
            if (snapshot.Active.Status == ClientProfileActiveStatus.None)
                await _catalog.SetActiveIdAsync(id).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            successKey = LocKeys.ShareSuccessNotActive;
            successDetail = ex.Message;
        }

        ClearError();
        _pendingShare = null;
        _pendingId = null;
        _pendingProfile = null;
        RaisePendingChanged();
        ShareTextInput = string.Empty;
        if (_isOpen)
        {
            _isOpen = false;
            RaisePropertyChanged(nameof(IsOpen));
        }
        SetSuccess(successKey, profile.Name, successDetail);
        NotifyCommands();

        if (_onSaved is not null)
        {
            try
            {
                await _onSaved(id).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                SetSuccess(LocKeys.ShareSuccessRefreshFailed, profile.Name, ex.Message);
            }
        }
    }

    private void ApplyImportError(ShareImportResult result, bool fromFile)
    {
        string key = result.Error switch
        {
            ShareImportError.EmptyInput => fromFile ? LocKeys.ShareErrorEmptyFile : LocKeys.ShareErrorEmptyText,
            ShareImportError.TextTooLarge => LocKeys.ShareErrorTooLong,
            ShareImportError.FileTooLarge => LocKeys.ShareErrorFileTooLarge,
            ShareImportError.InvalidUtf8 => LocKeys.ShareErrorInvalidUtf8,
            ShareImportError.IoFailure => LocKeys.ShareErrorFileIo,
            ShareImportError.InvalidUri => MapUriError(result.UriError, result.Message),
            _ => LocKeys.ShareErrorGeneric,
        };
        int? arg = key switch
        {
            LocKeys.ShareErrorTooLong => ShareImport.DefaultMaxTextChars,
            LocKeys.ShareErrorFileTooLarge => ShareImport.DefaultMaxFileBytes / 1024,
            _ => null,
        };
        SetError(key, result.Message, arg);
    }

    private static string MapUriError(ShareUriError error, string safeMessage) => error switch
    {
        ShareUriError.UnsupportedVersion => LocKeys.ShareErrorUnsupportedVersion,
        ShareUriError.MissingParameter when safeMessage.Contains("'secret'", StringComparison.Ordinal) => LocKeys.ShareErrorPasswordMissing,
        ShareUriError.MissingParameter => LocKeys.ShareErrorIncomplete,
        ShareUriError.InvalidPassword or ShareUriError.PasswordTooShort or ShareUriError.PasswordTooLong => LocKeys.ShareErrorPasswordInvalid,
        ShareUriError.InvalidScheme => LocKeys.ShareErrorBadScheme,
        ShareUriError.InvalidHost or ShareUriError.InvalidPort => LocKeys.ShareErrorBadEndpoint,
        ShareUriError.InvalidName => LocKeys.ShareErrorBadName,
        ShareUriError.TooLong => LocKeys.ShareErrorTooLong,
        _ => LocKeys.ShareErrorInvalidUri,
    };

    private void RaisePendingChanged()
    {
        RaisePropertyChanged(nameof(HasPendingOverwrite));
        RaisePropertyChanged(nameof(PendingOverwriteTitle));
        RaisePropertyChanged(nameof(PendingOverwriteBody));
        NotifyCommands();
    }

    private void ClearPending()
    {
        if (_pendingShare is null && _pendingId is null && _pendingProfile is null)
            return;
        _pendingShare = null;
        _pendingId = null;
        _pendingProfile = null;
        RaisePendingChanged();
    }

    private void SetSuccess(string key, string profileName, string? detail)
    {
        _successKey = key;
        _successProfileName = profileName;
        _successDetail = detail;
        RaisePropertyChanged(nameof(HasSuccess));
        RaisePropertyChanged(nameof(SuccessText));
        RaisePropertyChanged(nameof(SuccessDetail));
        RaisePropertyChanged(nameof(HasSuccessDetail));
    }

    private void ClearSuccess()
    {
        if (_successKey is null)
            return;
        _successKey = null;
        _successProfileName = null;
        _successDetail = null;
        RaisePropertyChanged(nameof(HasSuccess));
        RaisePropertyChanged(nameof(SuccessText));
        RaisePropertyChanged(nameof(SuccessDetail));
        RaisePropertyChanged(nameof(HasSuccessDetail));
    }

    private void SetError(string key, string? detail, int? formatArg = null)
    {
        _errorKey = key;
        _errorDetail = detail;
        _errorFormatArg = formatArg;
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(ErrorText));
        RaisePropertyChanged(nameof(ErrorDetail));
        RaisePropertyChanged(nameof(HasErrorDetail));
    }

    private void ClearError()
    {
        if (_errorKey is null && _errorDetail is null && _errorFormatArg is null)
            return;
        _errorKey = null;
        _errorDetail = null;
        _errorFormatArg = null;
        RaisePropertyChanged(nameof(HasError));
        RaisePropertyChanged(nameof(ErrorText));
        RaisePropertyChanged(nameof(ErrorDetail));
        RaisePropertyChanged(nameof(HasErrorDetail));
    }

    private void SetBusy(bool value)
    {
        if (_isBusy == value)
            return;
        _isBusy = value;
        RaisePropertyChanged(nameof(IsBusy));
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        OpenCommand.NotifyCanExecuteChanged();
        CloseCommand.NotifyCanExecuteChanged();
        ImportTextCommand.NotifyCanExecuteChanged();
        ConfirmOverwriteCommand.NotifyCanExecuteChanged();
        ImportAsCopyCommand.NotifyCanExecuteChanged();
        CancelOverwriteCommand.NotifyCanExecuteChanged();
        DismissSuccessCommand.NotifyCanExecuteChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RaiseAllPropertiesChanged();
        NotifyCommands();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _loc.LanguageChanged -= OnLanguageChanged;
        _pendingShare = null;
        _pendingId = null;
        _pendingProfile = null;
        _shareTextInput = string.Empty;
    }
}

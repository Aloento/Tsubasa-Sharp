using System.Security;
using System.Text;

namespace TsubasaSharp.Client.Core;

/// <summary>Stable error codes returned by <see cref="ClientProfileCatalog"/>.</summary>
public enum ClientProfileCatalogError
{
    /// <summary>The profile id does not match <c>[a-z0-9][a-z0-9-]{0,39}</c> or is a reserved Windows device name.</summary>
    InvalidId,
    /// <summary>No valid profile file exists for the requested id.</summary>
    ProfileNotFound,
    /// <summary>The supplied profile failed <see cref="ClientProfile.Validate"/> or could not be serialized.</summary>
    InvalidProfile,
    /// <summary>The catalog already contains <see cref="ClientProfileCatalog.MaxProfiles"/> top-level profile files.</summary>
    ProfileLimitReached,
    /// <summary>A profile file exists but was rejected by <see cref="ProfileStore"/>.</summary>
    InvalidProfileFile,
    /// <summary>The active profile file names a valid id, but the corresponding profile file does not exist.</summary>
    ActiveProfileMissing,
    /// <summary>The active profile file names a valid id, but the corresponding profile file is corrupt or invalid.</summary>
    ActiveProfileInvalid,
    /// <summary>The active profile file exists but cannot be read or does not contain exactly one valid profile id.</summary>
    InvalidActiveFile,
    /// <summary>An operating-system or file-system operation failed.</summary>
    IoFailure,
}

/// <summary>Typed failure raised by <see cref="ClientProfileCatalog"/>.</summary>
public sealed class ClientProfileCatalogException : Exception
{
    public ClientProfileCatalogException(
        ClientProfileCatalogError error,
        string message,
        ProfileStoreError? storeError = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        StoreError = storeError;
    }

    /// <summary>Stable catalog error code.</summary>
    public ClientProfileCatalogError Error { get; }

    /// <summary>The underlying <see cref="ProfileStore"/> error when one applies.</summary>
    public ProfileStoreError? StoreError { get; }
}

/// <summary>State of the active profile pointer.</summary>
public enum ClientProfileActiveStatus
{
    /// <summary>No active profile file exists.</summary>
    None,
    /// <summary>The active profile file names a valid, loadable profile.</summary>
    Active,
    /// <summary>The active profile file names a valid id whose profile file is missing.</summary>
    MissingProfile,
    /// <summary>The active profile file names a valid id whose profile file failed validation/loading.</summary>
    InvalidProfile,
    /// <summary>The active profile file exists but does not contain exactly one valid profile id.</summary>
    InvalidActiveFile,
}

/// <summary>Detailed state of the active profile pointer, including error states.</summary>
public sealed record ClientProfileActiveState
{
    /// <summary>State discriminator.</summary>
    public required ClientProfileActiveStatus Status { get; init; }

    /// <summary>The stored active id when it could be read as a valid id; otherwise null.</summary>
    public string? Id { get; init; }

    /// <summary>The loaded active profile when <see cref="Status"/> is <see cref="ClientProfileActiveStatus.Active"/>; otherwise null.</summary>
    public ClientProfile? Profile { get; init; }

    /// <summary>Typed error when <see cref="Status"/> is an error state; otherwise null.</summary>
    public ClientProfileCatalogError? Error { get; init; }

    /// <summary>Underlying store error for an invalid active profile, when available.</summary>
    public ProfileStoreError? StoreError { get; init; }

    /// <summary>Safe, bounded description for an error state; otherwise null.</summary>
    public string? Message { get; init; }

    /// <summary>True when the active pointer resolves to a valid profile.</summary>
    public bool IsActive => Status == ClientProfileActiveStatus.Active;

    /// <summary>True when the active pointer exists or is corrupt but does not resolve to a valid profile.</summary>
    public bool IsError => Status is ClientProfileActiveStatus.MissingProfile
        or ClientProfileActiveStatus.InvalidProfile
        or ClientProfileActiveStatus.InvalidActiveFile;
}

/// <summary>One top-level profile file discovered by <see cref="ClientProfileCatalog.LoadAsync"/>.</summary>
public sealed record ClientProfileCatalogEntry
{
    /// <summary>Validated profile id, or null when the file name does not encode a valid id.</summary>
    public string? Id { get; init; }

    /// <summary>Top-level file name only (never a full path).</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>The validated profile when the file loaded successfully; otherwise null.</summary>
    public ClientProfile? Profile { get; init; }

    /// <summary>Typed load error; null for a valid entry.</summary>
    public ClientProfileCatalogError? Error { get; init; }

    /// <summary>Underlying <see cref="ProfileStore"/> error for an invalid profile file, when available.</summary>
    public ProfileStoreError? StoreError { get; init; }

    /// <summary>Safe, bounded error description; null for a valid entry.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>True when a profile was loaded; an invalid entry never hides the other entries.</summary>
    public bool IsValid => Profile is not null && Error is null;

    /// <summary>Display name of the loaded profile; null for an invalid entry.</summary>
    public string? DisplayName => Profile?.Name;
}

/// <summary>Result of one catalog load, including invalid files and active-pointer errors.</summary>
public sealed record ClientProfileCatalogSnapshot
{
    /// <summary>All entries: valid entries first, then invalid entries. Each group is sorted deterministically.</summary>
    public required IReadOnlyList<ClientProfileCatalogEntry> Entries { get; init; }

    /// <summary>Loadable profiles ordered by display name (case-insensitive ordinal), then ordinal name, then id.</summary>
    public required IReadOnlyList<ClientProfileCatalogEntry> ValidEntries { get; init; }

    /// <summary>Invalid files ordered by id/file name (ordinal).</summary>
    public required IReadOnlyList<ClientProfileCatalogEntry> InvalidEntries { get; init; }

    /// <summary>Detailed active-pointer state; a missing or corrupt target is reported as an error state.</summary>
    public required ClientProfileActiveState Active { get; init; }

    /// <summary>The active id when the active pointer is readable; null when no active profile is set.</summary>
    public string? ActiveId => Active.Id;
}

/// <summary>
/// A local, multi-profile catalog built on <see cref="ProfileStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// Profiles are stored as one version-1 <see cref="ProfileStore"/> JSON envelope per file, named
/// <c>{id}.profile.json</c> directly in <see cref="DirectoryPath"/>. Ids must match
/// <c>[a-z0-9][a-z0-9-]{0,39}</c> and must not be reserved Windows device names. The active pointer
/// is a small UTF-8 text file named <c>active-profile</c> containing one validated id plus a newline.
/// It is written through a same-directory temporary file and an atomic overwrite move.
/// </para>
/// <para>
/// The catalog allows at most <see cref="MaxProfiles"/> top-level <c>*.profile.json</c> files; the count
/// includes corrupt files and files whose names do not encode a valid id. Overwriting an existing profile in
/// place is allowed at the limit. The directory is created on the first write and is never created by reads.
/// </para>
/// <para>
/// All instance operations are serialized by a single async gate and are safe to call concurrently from
/// multiple threads. Coordination is per instance only; callers that share a directory should share one
/// catalog, and no cross-process locking is provided. Cancellation is cooperative: it is observed while
/// waiting for the gate, before each file, and by asynchronous file APIs, but a synchronous ProfileStore
/// save/load that has already started is allowed to finish its atomic file operation.
/// </para>
/// <para>
/// No reflection-based JSON is used beyond what <see cref="ProfileStore"/> already requires; the active
/// pointer is plain validated UTF-8 text. Errors never echo raw exception messages, file contents, or paths.
/// </para>
/// </remarks>
public sealed class ClientProfileCatalog
{
    /// <summary>Maximum number of top-level <c>*.profile.json</c> files allowed in the catalog directory.</summary>
    public const int MaxProfiles = 64;

    /// <summary>Maximum profile id length.</summary>
    public const int MaxIdLength = 40;

    /// <summary>Maximum accepted size of the active pointer file.</summary>
    public const int MaxActiveFileBytes = 128;

    /// <summary>Suffix used for profile files (<c>{id}.profile.json</c>).</summary>
    public const string ProfileFileSuffix = ".profile.json";

    /// <summary>Name of the active pointer file inside the catalog directory.</summary>
    public const string ActiveFileName = "active-profile";

    private const string InvalidIdMessage =
        "Profile id must match [a-z0-9][a-z0-9-]{0,39} and must not be a reserved Windows device name.";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly EnumerationOptions ProfileEnumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        MatchCasing = MatchCasing.CaseInsensitive,
        MatchType = MatchType.Simple,
        ReturnSpecialDirectories = false,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _activeFilePath;

    /// <summary>Creates a catalog rooted at <paramref name="directoryPath"/>. The directory is not created until the first write.</summary>
    /// <exception cref="ArgumentException"><paramref name="directoryPath"/> is null, empty, whitespace, or not a valid path.</exception>
    public ClientProfileCatalog(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        try
        {
            DirectoryPath = Path.GetFullPath(directoryPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("The profile catalog directory path is not valid.", nameof(directoryPath), ex);
        }

        _activeFilePath = Path.Combine(DirectoryPath, ActiveFileName);
    }

    /// <summary>Absolute directory containing profile files and the active pointer.</summary>
    public string DirectoryPath { get; }

    /// <summary>Absolute path of the active pointer file.</summary>
    public string ActiveFilePath => _activeFilePath;

    /// <summary>Returns true when <paramref name="id"/> is a safe catalog id.</summary>
    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
        {
            return false;
        }

        char first = id[0];
        if (first is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')))
        {
            return false;
        }

        for (int i = 1; i < id.Length; i++)
        {
            char c = id[i];
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return false;
            }
        }

        return !IsReservedWindowsDeviceName(id);
    }

    /// <summary>
    /// Loads every top-level profile file and resolves the active pointer. A corrupt or invalid file is returned
    /// as an invalid entry and does not hide loadable profiles. A missing/corrupt active target is reported in
    /// <see cref="ClientProfileCatalogSnapshot.Active"/> and is never silently replaced.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    /// <exception cref="ClientProfileCatalogException">The catalog directory could not be enumerated.</exception>
    public async Task<ClientProfileCatalogSnapshot> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();

            string[] files;
            try
            {
                files = await Task.Run(EnumerateProfileFiles, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                throw new ClientProfileCatalogException(
                    ClientProfileCatalogError.IoFailure,
                    "The profile catalog directory could not be enumerated.",
                    innerException: ex);
            }

            Array.Sort(files, StringComparer.Ordinal);
            var entries = new List<ClientProfileCatalogEntry>(files.Length);
            foreach (string file in files)
            {
                ct.ThrowIfCancellationRequested();
                entries.Add(await LoadEntryAsync(file, ct).ConfigureAwait(false));
            }

            ct.ThrowIfCancellationRequested();

            ClientProfileCatalogEntry[] valid = entries
                .Where(static entry => entry.IsValid)
                .OrderBy(static entry => entry.Profile!.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static entry => entry.Profile!.Name, StringComparer.Ordinal)
                .ThenBy(static entry => entry.Id ?? string.Empty, StringComparer.Ordinal)
                .ToArray();

            ClientProfileCatalogEntry[] invalid = entries
                .Where(static entry => !entry.IsValid)
                .OrderBy(static entry => entry.Id ?? entry.FileName, StringComparer.Ordinal)
                .ThenBy(static entry => entry.FileName, StringComparer.Ordinal)
                .ToArray();

            ClientProfileActiveState active = await ReadActiveStateAsync(ct).ConfigureAwait(false);

            return new ClientProfileCatalogSnapshot
            {
                Entries = Array.AsReadOnly(valid.Concat(invalid).ToArray()),
                ValidEntries = Array.AsReadOnly(valid),
                InvalidEntries = Array.AsReadOnly(invalid),
                Active = active,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Validates the id and profile, enforces the profile-file limit, and atomically writes (or overwrites)
    /// <c>{id}.profile.json</c> via <see cref="ProfileStore"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="ClientProfileCatalogException">
    /// <see cref="ClientProfileCatalogError.InvalidId"/>, <see cref="ClientProfileCatalogError.InvalidProfile"/>,
    /// <see cref="ClientProfileCatalogError.ProfileLimitReached"/>, or <see cref="ClientProfileCatalogError.IoFailure"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task SaveAsync(string id, ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string profileId = ValidateId(id);

        try
        {
            profile.Validate();
        }
        catch (ClientProfileValidationException ex)
        {
            throw new ClientProfileCatalogException(
                ClientProfileCatalogError.InvalidProfile,
                $"The profile is invalid: {ex.Message}",
                innerException: ex);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            string path = GetProfileFilePath(profileId);
            if (!File.Exists(path) && CountProfileFiles() >= MaxProfiles)
            {
                throw new ClientProfileCatalogException(
                    ClientProfileCatalogError.ProfileLimitReached,
                    $"The catalog already contains the maximum of {MaxProfiles} profile files.");
            }

            try
            {
                var store = new ProfileStore(path);
                await Task.Run(() => store.Save(profile, overwrite: true), ct).ConfigureAwait(false);
            }
            catch (ProfileStoreException ex)
            {
                ClientProfileCatalogError error = ex.Error == ProfileStoreError.IoFailure
                    ? ClientProfileCatalogError.IoFailure
                    : ClientProfileCatalogError.InvalidProfile;
                string message = error == ClientProfileCatalogError.IoFailure
                    ? "The profile could not be saved."
                    : "The profile could not be serialized or contains invalid values.";
                throw new ClientProfileCatalogException(error, message, ex.Error, ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads one profile by id, reusing <see cref="ProfileStore"/> validation.</summary>
    /// <exception cref="ClientProfileCatalogException">
    /// <see cref="ClientProfileCatalogError.InvalidId"/>, <see cref="ClientProfileCatalogError.ProfileNotFound"/>, or
    /// <see cref="ClientProfileCatalogError.InvalidProfileFile"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<ClientProfile> ReadAsync(string id, CancellationToken ct = default)
    {
        string profileId = ValidateId(id);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            string path = GetProfileFilePath(profileId);
            if (!File.Exists(path))
            {
                throw ProfileNotFound(profileId);
            }

            try
            {
                var store = new ProfileStore(path);
                return await Task.Run(store.Load, ct).ConfigureAwait(false);
            }
            catch (ProfileStoreException ex) when (ex.Error == ProfileStoreError.NotFound)
            {
                throw new ClientProfileCatalogException(
                    ClientProfileCatalogError.ProfileNotFound,
                    $"Profile '{profileId}' does not exist.",
                    ex.Error,
                    ex);
            }
            catch (ProfileStoreException ex)
            {
                throw new ClientProfileCatalogException(
                    ClientProfileCatalogError.InvalidProfileFile,
                    $"Profile '{profileId}' is invalid or corrupt.",
                    ex.Error,
                    ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Returns true when the profile file for a valid id exists (even if it is corrupt).</summary>
    /// <exception cref="ClientProfileCatalogException"><see cref="ClientProfileCatalogError.InvalidId"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<bool> ExistsAsync(string id, CancellationToken ct = default)
    {
        string profileId = ValidateId(id);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return File.Exists(GetProfileFilePath(profileId));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Deletes the profile file for a valid id. Returns true when a file was removed and false when none existed.
    /// The active pointer is not modified: deleting the active profile leaves a visible
    /// <see cref="ClientProfileActiveStatus.MissingProfile"/> state on the next load instead of switching profiles.
    /// </summary>
    /// <exception cref="ClientProfileCatalogException">
    /// <see cref="ClientProfileCatalogError.InvalidId"/> or <see cref="ClientProfileCatalogError.IoFailure"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        string profileId = ValidateId(id);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            string path = GetProfileFilePath(profileId);
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new ClientProfileCatalogException(
                    ClientProfileCatalogError.IoFailure,
                    $"Profile '{profileId}' could not be deleted.",
                    innerException: ex);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Returns the detailed active-pointer state without throwing for missing/corrupt targets.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<ClientProfileActiveState> GetActiveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await ReadActiveStateAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns the active id, or null when no active profile is configured. Throws a typed
    /// <see cref="ClientProfileCatalogException"/> instead of silently falling back when the active file is invalid
    /// or points to a missing/corrupt profile; use <see cref="GetActiveAsync"/> to inspect those states.
    /// </summary>
    /// <exception cref="ClientProfileCatalogException">
    /// <see cref="ClientProfileCatalogError.ActiveProfileMissing"/>,
    /// <see cref="ClientProfileCatalogError.ActiveProfileInvalid"/>, or
    /// <see cref="ClientProfileCatalogError.InvalidActiveFile"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<string?> GetActiveIdAsync(CancellationToken ct = default)
    {
        ClientProfileActiveState state = await GetActiveAsync(ct).ConfigureAwait(false);
        return state.Status switch
        {
            ClientProfileActiveStatus.None => null,
            ClientProfileActiveStatus.Active => state.Id,
            ClientProfileActiveStatus.MissingProfile => throw new ClientProfileCatalogException(
                ClientProfileCatalogError.ActiveProfileMissing,
                "The active profile file points to a profile that does not exist."),
            ClientProfileActiveStatus.InvalidProfile => throw new ClientProfileCatalogException(
                ClientProfileCatalogError.ActiveProfileInvalid,
                "The active profile file points to an invalid or corrupt profile.",
                state.StoreError),
            ClientProfileActiveStatus.InvalidActiveFile => throw new ClientProfileCatalogException(
                ClientProfileCatalogError.InvalidActiveFile,
                "The active profile file is invalid."),
            _ => throw new ClientProfileCatalogException(
                ClientProfileCatalogError.IoFailure,
                "The active profile state is not valid."),
        };
    }

    /// <summary>
    /// Requires <paramref name="id"/> to name an existing, loadable profile and atomically persists it as the
    /// active pointer. This does not change any engine or controller state.
    /// </summary>
    /// <exception cref="ClientProfileCatalogException">
    /// <see cref="ClientProfileCatalogError.InvalidId"/>, <see cref="ClientProfileCatalogError.ProfileNotFound"/>,
    /// <see cref="ClientProfileCatalogError.InvalidProfileFile"/>, or <see cref="ClientProfileCatalogError.IoFailure"/>.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task SetActiveIdAsync(string id, CancellationToken ct = default)
    {
        string profileId = ValidateId(id);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            string path = GetProfileFilePath(profileId);
            if (!File.Exists(path))
            {
                throw ProfileNotFound(profileId);
            }

            ClientProfileCatalogEntry entry = await LoadEntryAsync(path, ct).ConfigureAwait(false);
            if (!entry.IsValid)
            {
                if (entry.Error == ClientProfileCatalogError.ProfileNotFound)
                {
                    throw ProfileNotFound(profileId);
                }

                throw new ClientProfileCatalogException(
                    ClientProfileCatalogError.InvalidProfileFile,
                    $"Profile '{profileId}' is invalid or corrupt.",
                    entry.StoreError);
            }

            await WriteActiveFileAsync(profileId, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Removes the active pointer, returning the catalog to <see cref="ClientProfileActiveStatus.None"/>. Idempotent.</summary>
    /// <exception cref="ClientProfileCatalogException"><see cref="ClientProfileCatalogError.IoFailure"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task ClearActiveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(_activeFilePath))
                {
                    File.Delete(_activeFilePath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new ClientProfileCatalogException(
                    ClientProfileCatalogError.IoFailure,
                    "The active profile could not be cleared.",
                    innerException: ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string ValidateId(string? id)
    {
        if (!IsValidId(id))
        {
            throw new ClientProfileCatalogException(ClientProfileCatalogError.InvalidId, InvalidIdMessage);
        }

        return id!;
    }

    private static bool IsReservedWindowsDeviceName(string id)
    {
        if (id is "con" or "prn" or "aux" or "nul")
        {
            return true;
        }

        return id.Length == 4
            && id[3] is >= '0' and <= '9'
            && (id.StartsWith("com", StringComparison.Ordinal) || id.StartsWith("lpt", StringComparison.Ordinal));
    }

    private string GetProfileFilePath(string validatedId) =>
        Path.Combine(DirectoryPath, validatedId + ProfileFileSuffix);

    private string[] EnumerateProfileFiles()
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return [];
        }

        var files = new List<string>();
        foreach (string file in Directory.EnumerateFiles(DirectoryPath, "*", ProfileEnumeration))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.EndsWith(ProfileFileSuffix, StringComparison.OrdinalIgnoreCase))
            {
                files.Add(file);
            }
        }

        return files.ToArray();
    }

    private int CountProfileFiles()
    {
        try
        {
            return EnumerateProfileFiles().Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new ClientProfileCatalogException(
                ClientProfileCatalogError.IoFailure,
                "The profile catalog directory could not be enumerated.",
                innerException: ex);
        }
    }

    private static async Task<ClientProfileCatalogEntry> LoadEntryAsync(string filePath, CancellationToken ct)
    {
        string fileName = Path.GetFileName(filePath);
        if (fileName.Length < ProfileFileSuffix.Length ||
            !fileName.EndsWith(ProfileFileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return InvalidIdEntry(fileName);
        }

        string id = fileName[..^ProfileFileSuffix.Length];
        if (!IsValidId(id))
        {
            return InvalidIdEntry(fileName);
        }

        try
        {
            var store = new ProfileStore(filePath);
            ClientProfile profile = await Task.Run(store.Load, ct).ConfigureAwait(false);
            return new ClientProfileCatalogEntry
            {
                Id = id,
                FileName = fileName,
                Profile = profile,
            };
        }
        catch (ProfileStoreException ex)
        {
            return new ClientProfileCatalogEntry
            {
                Id = id,
                FileName = fileName,
                Error = ex.Error == ProfileStoreError.NotFound
                    ? ClientProfileCatalogError.ProfileNotFound
                    : ClientProfileCatalogError.InvalidProfileFile,
                StoreError = ex.Error,
                ErrorMessage = DescribeStoreError(ex.Error),
            };
        }
    }

    private static ClientProfileCatalogEntry InvalidIdEntry(string fileName) => new()
    {
        Id = null,
        FileName = fileName,
        Error = ClientProfileCatalogError.InvalidId,
        ErrorMessage = "The file name does not encode a valid profile id.",
    };

    private static string DescribeStoreError(ProfileStoreError error) => error switch
    {
        ProfileStoreError.NotFound => "The profile file no longer exists.",
        ProfileStoreError.IoFailure => "The profile file could not be read.",
        ProfileStoreError.DocumentTooLarge => "The profile file is too large.",
        ProfileStoreError.InvalidJson => "The profile file is not valid JSON.",
        ProfileStoreError.InvalidFormat => "The profile file does not match the version 1 profile envelope.",
        ProfileStoreError.UnsupportedSchema => "The profile file uses an unsupported schema.",
        ProfileStoreError.UnsupportedVersion => "The profile file uses an unsupported version.",
        ProfileStoreError.InvalidProfile => "The profile file contains invalid profile values.",
        ProfileStoreError.AlreadyExists => "The profile file already exists.",
        _ => "The profile file is invalid.",
    };

    private async Task<ClientProfileActiveState> ReadActiveStateAsync(CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(_activeFilePath))
            {
                return new ClientProfileActiveState { Status = ClientProfileActiveStatus.None };
            }

            var info = new FileInfo(_activeFilePath);
            if (info.Length > MaxActiveFileBytes)
            {
                return InvalidActiveFileState();
            }

            bytes = await File.ReadAllBytesAsync(_activeFilePath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ClientProfileActiveState { Status = ClientProfileActiveStatus.None };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return InvalidActiveFileState();
        }

        if (bytes.Length > MaxActiveFileBytes || !TryParseActiveId(bytes, out string? activeId))
        {
            return InvalidActiveFileState();
        }

        string profilePath = Path.Combine(DirectoryPath, activeId + ProfileFileSuffix);
        if (!File.Exists(profilePath))
        {
            return new ClientProfileActiveState
            {
                Status = ClientProfileActiveStatus.MissingProfile,
                Id = activeId,
                Error = ClientProfileCatalogError.ActiveProfileMissing,
                Message = "The active profile file points to a profile that does not exist.",
            };
        }

        ClientProfileCatalogEntry entry = await LoadEntryAsync(profilePath, ct).ConfigureAwait(false);
        if (entry.IsValid)
        {
            return new ClientProfileActiveState
            {
                Status = ClientProfileActiveStatus.Active,
                Id = activeId,
                Profile = entry.Profile,
            };
        }

        if (entry.Error == ClientProfileCatalogError.ProfileNotFound)
        {
            return new ClientProfileActiveState
            {
                Status = ClientProfileActiveStatus.MissingProfile,
                Id = activeId,
                Error = ClientProfileCatalogError.ActiveProfileMissing,
                Message = "The active profile file points to a profile that does not exist.",
            };
        }

        return new ClientProfileActiveState
        {
            Status = ClientProfileActiveStatus.InvalidProfile,
            Id = activeId,
            Error = ClientProfileCatalogError.ActiveProfileInvalid,
            StoreError = entry.StoreError,
            Message = "The active profile file points to a profile that is invalid or corrupt.",
        };
    }

    private static bool TryParseActiveId(byte[] bytes, out string? id)
    {
        id = null;
        string text;
        try
        {
            text = Utf8NoBom.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            text = text[..^1];
        }

        if (!IsValidId(text))
        {
            return false;
        }

        id = text;
        return true;
    }

    private static ClientProfileActiveState InvalidActiveFileState() => new()
    {
        Status = ClientProfileActiveStatus.InvalidActiveFile,
        Error = ClientProfileCatalogError.InvalidActiveFile,
        Message = "The active profile file is invalid; it must contain one valid profile id.",
    };

    private async Task WriteActiveFileAsync(string id, CancellationToken ct)
    {
        byte[] bytes = Utf8NoBom.GetBytes(id + "\n");
        string tempPath = Path.Combine(DirectoryPath, $".{ActiveFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            Directory.CreateDirectory(DirectoryPath);
            await using (var stream = new FileStream(tempPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 256,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            }))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _activeFilePath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            TryDeleteTemp(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            TryDeleteTemp(tempPath);
            throw new ClientProfileCatalogException(
                ClientProfileCatalogError.IoFailure,
                "The active profile could not be saved.",
                innerException: ex);
        }
    }

    private static void TryDeleteTemp(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Best effort only; the target active pointer is only replaced after the temp file is complete.
        }
    }

    private static ClientProfileCatalogException ProfileNotFound(string id) => new(
        ClientProfileCatalogError.ProfileNotFound,
        $"Profile '{id}' does not exist.");
}

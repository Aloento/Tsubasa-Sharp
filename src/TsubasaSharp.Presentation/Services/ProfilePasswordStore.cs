using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>Where a usable connection password was found. Never carries the secret itself.</summary>
public enum PasswordSource
{
    None = 0,
    InMemory = 1,
    Environment = 2,
}

/// <summary>
/// Process-local, in-memory password cache keyed by catalog profile id. Secrets are never written
/// to disk, profile files, settings, or logs.
/// </summary>
public sealed class ProfilePasswordStore
{
    private readonly Dictionary<string, string> _passwords = new(StringComparer.Ordinal);
    private readonly Dictionary<ClientProfile, string> _boundIds = new(ReferenceEqualityComparer.Instance);
    private readonly List<(string Id, ClientProfile Profile)> _bindings = new();

    /// <summary>Raised after the in-memory password set changes; the event contains no secrets.</summary>
    public event EventHandler? Changed;

    public int Count => _passwords.Count;

    public bool Has(string? profileId) =>
        !string.IsNullOrEmpty(profileId) && _passwords.TryGetValue(profileId, out string? password) && password.Length > 0;

    public string? Get(string? profileId) =>
        !string.IsNullOrEmpty(profileId) && _passwords.TryGetValue(profileId, out string? password) && password.Length > 0 ? password : null;

    public void Set(string? profileId, string password)
    {
        if (string.IsNullOrEmpty(profileId))
            throw new ArgumentException("A profile id is required.", nameof(profileId));
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (_passwords.TryGetValue(profileId, out string? existing) && string.Equals(existing, password, StringComparison.Ordinal))
            return;
        _passwords[profileId] = password;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool Remove(string? profileId)
    {
        if (profileId is null || !_passwords.Remove(profileId))
            return false;
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Clear()
    {
        if (_passwords.Count == 0)
            return;
        _passwords.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Rebuilds the profile-to-id lookup after the catalog has reloaded.</summary>
    public void BindProfiles(ClientProfileCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _boundIds.Clear();
        _bindings.Clear();
        foreach (ClientProfileCatalogEntry entry in snapshot.ValidEntries)
            Bind(entry.Id, entry.Profile);
        if (snapshot.Active.Id is { Length: > 0 } activeId && snapshot.Active.Profile is { } activeProfile)
            Bind(activeId, activeProfile);
    }

    public void BindProfiles(IEnumerable<(string Id, ClientProfile Profile)> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        _boundIds.Clear();
        _bindings.Clear();
        foreach ((string id, ClientProfile profile) in profiles)
            Bind(id, profile);
    }

    private void Bind(string? id, ClientProfile? profile)
    {
        if (string.IsNullOrEmpty(id) || profile is null || _boundIds.ContainsKey(profile))
            return;
        _boundIds[profile] = id;
        _bindings.Add((id, profile));
    }

    /// <summary>Resolves the catalog id for a profile: exact instance first, then a unique name match.</summary>
    public string? FindProfileId(ClientProfile? profile)
    {
        if (profile is null)
            return null;
        if (_boundIds.TryGetValue(profile, out string? id))
            return id;
        string? nameMatch = null;
        foreach ((string candidateId, ClientProfile candidate) in _bindings)
        {
            if (!string.Equals(candidate.Name, profile.Name, StringComparison.Ordinal))
                continue;
            if (nameMatch is not null && !string.Equals(nameMatch, candidateId, StringComparison.Ordinal))
                return null;
            nameMatch = candidateId;
        }
    
        return nameMatch;
    }

    /// <summary>
    /// Resolves the password handed to the controller's PasswordProvider: an in-memory value for
    /// this profile wins; otherwise the profile's configured environment variable is read.
    /// Returns null when neither source is available.
    /// </summary>
    public string? ResolveFor(ClientProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return ResolveFor(FindProfileId(profile), profile);
    }

    /// <summary>
    /// Returns the password that would be handed to the controller: an in-memory value for
    /// <paramref name="profileId"/> wins; otherwise the profile's configured environment variable is read.
    /// Returns null when neither source is available. The result is a secret and is never logged.
    /// </summary>
    public string? GetAvailablePassword(string? profileId, ClientProfile profile) =>
        ResolveFor(string.IsNullOrEmpty(profileId) ? FindProfileId(profile) : profileId, profile);

    /// <summary>
    /// Resolves the password using the authoritative catalog id first, without falling back to a name
    /// match when the id has no in-memory value. This keeps duplicate profile names safe for callers
    /// (such as the Android VPN engine) that re-read the active profile as a fresh instance.
    /// </summary>
    public string? ResolveFor(string? profileId, ClientProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string? stored = Get(profileId);
        return stored ?? ReadEnvironmentPassword(profile);
    }

    public PasswordSource GetPasswordSource(string? profileId, ClientProfile? profile)
    {
        string? id = string.IsNullOrEmpty(profileId) ? FindProfileId(profile) : profileId;
        if (Has(id))
            return PasswordSource.InMemory;
        return profile is not null && ReadEnvironmentPassword(profile) is not null
            ? PasswordSource.Environment
            : PasswordSource.None;
    }

    public bool HasAvailablePassword(string? profileId, ClientProfile? profile) =>
        GetPasswordSource(profileId, profile) != PasswordSource.None;

    private static string? ReadEnvironmentPassword(ClientProfile profile)
    {
        try
        {
            string? value = Environment.GetEnvironmentVariable(profile.PasswordEnvironmentVariable);
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (System.Security.SecurityException)
        {
            return null;
        }
    }
}

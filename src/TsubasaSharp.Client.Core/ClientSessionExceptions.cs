namespace TsubasaSharp.Client.Core;

/// <summary>
/// Thrown by <see cref="ClientSessionController.StartAsync"/> when a session is already connecting
/// or connected with a different profile. The active session is left untouched.
/// </summary>
public sealed class ClientSessionConflictException : InvalidOperationException
{
    /// <summary>Creates a conflict between the active and requested profiles.</summary>
    /// <param name="activeProfile">Profile of the connecting or connected session.</param>
    /// <param name="requestedProfile">Profile that was requested.</param>
    public ClientSessionConflictException(ClientProfile activeProfile, ClientProfile requestedProfile)
        : base($"A client session for profile '{activeProfile.Name}' is already active. Stop the session or use RestartAsync to switch profiles.")
    {
        ArgumentNullException.ThrowIfNull(activeProfile);
        ArgumentNullException.ThrowIfNull(requestedProfile);
        ActiveProfile = activeProfile;
        RequestedProfile = requestedProfile;
    }

    /// <summary>Profile of the session that remained active.</summary>
    public ClientProfile ActiveProfile { get; }

    /// <summary>Profile that was requested while a different session was active.</summary>
    public ClientProfile RequestedProfile { get; }
}

/// <summary>Thrown when the tsubasa-sharp CLI executable cannot be located.</summary>
public sealed class ClientCliNotFoundException : Exception
{
    /// <summary>Creates a not-found failure with a user-readable message.</summary>
    /// <param name="message">Description of where the locator looked.</param>
    public ClientCliNotFoundException(string message)
        : base(message)
    {
    }
}

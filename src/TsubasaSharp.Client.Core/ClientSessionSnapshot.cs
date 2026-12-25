namespace TsubasaSharp.Client.Core;

/// <summary>Severity of an entry in the bounded client session log.</summary>
public enum ClientSessionLogLevel
{
    /// <summary>Diagnostic detail.</summary>
    Debug = 0,

    /// <summary>Normal lifecycle or engine information.</summary>
    Info = 1,

    /// <summary>A recoverable problem, such as malformed engine output.</summary>
    Warning = 2,

    /// <summary>A failure that moved the session to the error state or failed cleanup.</summary>
    Error = 3,
}

/// <summary>An immutable log entry recorded by <see cref="ClientSessionController"/>.</summary>
/// <param name="Timestamp">UTC time at which the controller recorded the entry.</param>
/// <param name="Level">Severity of the entry.</param>
/// <param name="Message">Redacted, single-line entry text.</param>
public sealed record ClientSessionLogEntry(DateTimeOffset Timestamp, ClientSessionLogLevel Level, string Message);

/// <summary>
/// Immutable view of the client session. <see cref="Revision"/> increases by at least one for
/// every published state, statistics, or log mutation, so consumers can discard snapshots whose
/// revision is older than the last snapshot they applied.
/// </summary>
/// <param name="Revision">Monotonically increasing revision of the controller state.</param>
/// <param name="State">Lifecycle state of the session.</param>
/// <param name="Profile">Profile of the current session; null while disconnected.</param>
/// <param name="ProxyHost">Host of the ready local proxy endpoint, or null when not connected.</param>
/// <param name="ProxyPort">Port of the ready local proxy endpoint, or null when not connected.</param>
/// <param name="ErrorMessage">Safe, redacted description of the last failure, or null.</param>
/// <param name="ActiveConnections">Last reported number of active proxy connections.</param>
/// <param name="TotalConnections">Last reported cumulative number of proxy connections.</param>
/// <param name="BytesUp">Last reported number of bytes sent through the proxy.</param>
/// <param name="BytesDown">Last reported number of bytes received through the proxy.</param>
/// <param name="ConnectedSince">UTC time at which the engine reported ready, or null when not connected.</param>
/// <param name="LastStatsAt">UTC local time at which the last stats event was applied, or null.</param>
/// <param name="UpdatedAt">UTC time of the last snapshot or log update.</param>
public sealed record ClientSessionSnapshot(
    long Revision,
    ClientConnectionState State,
    ClientProfile? Profile,
    string? ProxyHost,
    int? ProxyPort,
    string? ErrorMessage,
    long ActiveConnections,
    long TotalConnections,
    long BytesUp,
    long BytesDown,
    DateTimeOffset? ConnectedSince,
    DateTimeOffset? LastStatsAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>True while the controller is connecting or has a ready engine.</summary>
    public bool IsActive => State is ClientConnectionState.Connecting or ClientConnectionState.Connected;
}

namespace TsubasaSharp.SystemProxy;

/// <summary>High-level state of the manager's view of system proxy ownership.</summary>
public enum SystemProxyState
{
    /// <summary>Supported and not applied by this manager instance.</summary>
    Disabled,

    /// <summary>Supported and currently applied by this manager instance (a restore ledger is active).</summary>
    Enabled,

    /// <summary>No usable system proxy backend exists in this environment.</summary>
    Unsupported,
}

/// <summary>Immutable view of the manager's last known state.</summary>
public sealed record SystemProxySnapshot
{
    public required SystemProxyState State { get; init; }

    /// <summary>Name of the backend that produced this snapshot.</summary>
    public required string BackendName { get; init; }

    /// <summary>Roles the selected backend actually programs for the endpoint, or <c>None</c> when unsupported.</summary>
    public SystemProxyRole SupportedRoles { get; init; } = SystemProxyRole.None;

    /// <summary>The endpoint currently applied by this app, or <c>null</c> when disabled.</summary>
    public SystemProxyEndpoint? Endpoint { get; init; }

    /// <summary>The last operation error, or <c>null</c> after a successful operation.</summary>
    public SystemProxyError? LastError { get; init; }

    public bool Supported => State != SystemProxyState.Unsupported;

    public bool Enabled => State == SystemProxyState.Enabled;

    public string? Host => Endpoint?.Host;

    public int? Port => Endpoint?.Port;
}

/// <summary>How the current OS settings compare with the values recorded in the ledger.</summary>
public enum SystemProxySettingsMatch
{
    /// <summary>The settings equal the state this app writes for the ledger endpoint.</summary>
    Applied,

    /// <summary>The settings equal the captured original settings.</summary>
    Original,

    /// <summary>The settings differ from both the applied and the original settings.</summary>
    Modified,
}

/// <summary>Result category of <see cref="SystemProxyManager.RecoverIfNeededAsync"/>.</summary>
public enum SystemProxyRecoveryOutcome
{
    /// <summary>No restore ledger existed.</summary>
    NothingToRecover,

    /// <summary>The original settings were restored from the ledger.</summary>
    Restored,

    /// <summary>The OS settings already equalled the captured original; only the ledger was removed.</summary>
    AlreadyRestored,

    /// <summary>The OS settings had been changed since the apply; they were left untouched and the ledger was removed.</summary>
    SkippedUserModified,
}

/// <summary>Outcome plus resulting manager snapshot of a startup recovery attempt.</summary>
public sealed record SystemProxyRecoveryResult
{
    public required SystemProxyRecoveryOutcome Outcome { get; init; }

    public required SystemProxySnapshot Snapshot { get; init; }
}

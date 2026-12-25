namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Platform-specific manual proxy reader/writer used by <see cref="SystemProxyManager"/>.
/// Implementations are synchronous; the manager serializes calls and runs them off the caller's thread.
/// </summary>
public interface ISystemProxyBackend
{
    /// <summary>Stable backend identifier stored in the ledger and exposed in snapshots.</summary>
    string Name { get; }

    /// <summary>True when this instance can read and write the OS proxy settings in this environment.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Roles the platform actually honors for the endpoint written by <see cref="Apply"/>. A supported
    /// backend reports only protocols its own proxy client stack can drive to the local engine listener;
    /// an unsupported backend reports <see cref="SystemProxyRole.None"/>.
    /// </summary>
    SystemProxyRole SupportedRoles { get; }

    /// <summary>
    /// Reads the current OS proxy settings into the backend's platform section.
    /// Throws <see cref="SystemProxyException"/> with <see cref="SystemProxyErrorCode.SettingsUnavailable"/> on failure.
    /// </summary>
    SystemProxyOriginalSettings CaptureOriginal();

    /// <summary>
    /// Compares the current OS settings with the applied state recorded in <paramref name="ledger"/> and with
    /// the ledger's captured original settings. The ledger is not modified.
    /// </summary>
    SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger);

    /// <summary>Writes this app's manual proxy state for <paramref name="endpoint"/>.</summary>
    void Apply(SystemProxyEndpoint endpoint);

    /// <summary>Writes back the captured original settings exactly, as far as the platform permits.</summary>
    void Restore(SystemProxyOriginalSettings original);
}

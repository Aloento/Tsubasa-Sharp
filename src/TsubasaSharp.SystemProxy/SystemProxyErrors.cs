namespace TsubasaSharp.SystemProxy;

/// <summary>Stable error categories surfaced by the system proxy host.</summary>
public enum SystemProxyErrorCode
{
    /// <summary>The current platform or environment has no usable system proxy backend.</summary>
    Unsupported,

    /// <summary>Disable was requested while no restore ledger exists (nothing was applied by this app).</summary>
    NotApplied,

    /// <summary>The operating system's current proxy settings could not be read.</summary>
    SettingsUnavailable,

    /// <summary>The restore ledger is unreadable, malformed, unsupported, or inconsistent. The file is preserved.</summary>
    LedgerCorrupt,

    /// <summary>The restore ledger could not be read, written, or removed.</summary>
    LedgerUnavailable,

    /// <summary>Applying the manual proxy settings failed. A retained ledger means recovery is still required.</summary>
    ApplyFailed,

    /// <summary>Restoring the original proxy settings (or removing the ledger afterwards) failed.</summary>
    RestoreFailed,
}

/// <summary>A stable error code together with a human-readable message.</summary>
public sealed record SystemProxyError(SystemProxyErrorCode Code, string Message);

/// <summary>Thrown when a system proxy operation fails. <see cref="Code"/> is the stable error category.</summary>
public sealed class SystemProxyException : Exception
{
    public SystemProxyException(SystemProxyErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public SystemProxyErrorCode Code { get; }

    public SystemProxyError Error => new(Code, Message);
}

namespace TsubasaSharp.TunnelHost;

/// <summary>Stable categories for failures reported by the desktop TUN host.</summary>
public enum TunnelHostErrorCode
{
    InvalidOptions = 0,
    InvalidRules,
    UnsupportedPlatform,
    JournalLocked,
    JournalCorrupt,
    JournalUnavailable,
    DeviceOpenFailed,
    PlatformCaptureFailed,
    JournalWriteFailed,
    PlatformApplyFailed,
    DataPlaneStartFailed,
    RollbackFailed,
    RestoreFailed,
    RecoveryFailed,
    DataPlaneExited,
    SocketProtectionUnavailable,
    DnsTransportInitFailed,
    GvisorHelperUnavailable,
}

/// <summary>A TUN host lifecycle or configuration failure with a stable error code.</summary>
public sealed class TunnelHostException : Exception
{
    public TunnelHostException(TunnelHostErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public TunnelHostErrorCode Code { get; }
}

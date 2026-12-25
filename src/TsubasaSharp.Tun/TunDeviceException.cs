namespace TsubasaSharp.Tun;

/// <summary>
/// Raised when a platform TUN operation (open, ioctl, poll, read, write or a Wintun call) fails.
/// Derives from <see cref="IOException"/> so callers can treat it as a transport failure.
/// </summary>
public sealed class TunDeviceException : IOException
{
    public TunDeviceException(string message) : base(message)
    {
    }

    public TunDeviceException(string message, int nativeErrorCode) : base(message)
    {
        NativeErrorCode = nativeErrorCode;
    }

    /// <summary>
    /// Raw platform error: errno on Linux or a Win32 error code on Windows. Zero when the failure
    /// is not associated with a single native error code.
    /// </summary>
    public int NativeErrorCode { get; }
}

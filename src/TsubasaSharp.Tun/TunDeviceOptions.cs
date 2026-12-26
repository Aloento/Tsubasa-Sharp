namespace TsubasaSharp.Tun;

/// <summary>How a Windows Wintun adapter handle is obtained.</summary>
public enum WintunAdapterMode
{
    /// <summary>Open an adapter that already exists (the default).</summary>
    OpenExisting = 0,

    /// <summary>Create a new adapter. Requires an elevated process and an installed Wintun driver.</summary>
    Create = 1,
}

/// <summary>
/// Options for <see cref="TunDeviceFactory.Create"/> and the platform device <c>Open</c> methods.
/// This type only selects how a kernel TUN device is opened; it never configures MTU, addresses,
/// routes, DNS or driver installation.
/// </summary>
public sealed class TunDeviceOptions
{
    /// <summary>Minimum Wintun session ring capacity in bytes (128 KiB).</summary>
    public const int WintunMinRingCapacity = 0x20000;

    /// <summary>Maximum Wintun session ring capacity in bytes (64 MiB).</summary>
    public const int WintunMaxRingCapacity = 0x4000000;

    /// <summary>Default Wintun session ring capacity in bytes (4 MiB).</summary>
    public const int DefaultWintunRingCapacity = 0x400000;

    /// <summary>Maximum adapter / tunnel type name length accepted from Wintun (MAX_ADAPTER_NAME - 1).</summary>
    internal const int WindowsMaxNameLength = 127;

    /// <summary>Default time a write may wait for transmit queue / ring space before failing.</summary>
    public static readonly TimeSpan DefaultWriteBackpressureTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Linux: optional interface name passed to TUNSETIFF. Null lets the kernel assign a name (tun%d).
    /// Windows: required name of the Wintun adapter to open or create.
    /// macOS: null, "utun" or "auto" lets the kernel assign utunN; "utunN" requests that unit (0..65534).
    /// The assigned name is exposed through the platform device's InterfaceName property.
    /// MTU, addresses, routes and DNS are never configured by the TUN adapters.
    /// </summary>
    public string? InterfaceName { get; init; }

    /// <summary>Windows only: open an existing Wintun adapter (default) or create a new one.</summary>
    public WintunAdapterMode WintunMode { get; init; } = WintunAdapterMode.OpenExisting;

    /// <summary>Windows only: tunnel type recorded when a Wintun adapter is created.</summary>
    public string WintunTunnelType { get; init; } = "TsubasaSharp";

    /// <summary>Windows only: optional stable GUID requested from WintunCreateAdapter for deterministic NLA entries.</summary>
    public Guid? WintunRequestedGuid { get; init; }

    /// <summary>Windows only: Wintun session ring capacity. Must be a power of two in [WintunMinRingCapacity, WintunMaxRingCapacity].</summary>
    public int WintunRingCapacity { get; init; } = DefaultWintunRingCapacity;

    /// <summary>
    /// Windows only: absolute path to wintun.dll. Null first probes the wintun.dll bundled next to
    /// the application, then the default DllImport-style search directories. The official DLL for
    /// the build architecture is shipped by the Windows CLI and desktop builds.
    /// </summary>
    public string? WintunDllPath { get; init; }

    /// <summary>
    /// How long a write may wait for transmit queue / ring space before failing with a
    /// <see cref="TunDeviceException"/>. Zero means one attempt only. Cancellation always wins.
    /// </summary>
    public TimeSpan WriteBackpressureTimeout { get; init; } = DefaultWriteBackpressureTimeout;

    /// <summary>Validates the platform-independent invariants of these options.</summary>
    /// <exception cref="ArgumentException">An option value is malformed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A numeric option is out of range.</exception>
    public void Validate()
    {
        if (WintunMode is not (WintunAdapterMode.OpenExisting or WintunAdapterMode.Create))
        {
            throw new ArgumentOutOfRangeException(nameof(WintunMode), WintunMode, "Unknown Wintun adapter mode.");
        }

        if (WintunRingCapacity < WintunMinRingCapacity
            || WintunRingCapacity > WintunMaxRingCapacity
            || (WintunRingCapacity & (WintunRingCapacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(WintunRingCapacity),
                WintunRingCapacity,
                $"Wintun ring capacity must be a power of two between 0x{WintunMinRingCapacity:X} and 0x{WintunMaxRingCapacity:X}.");
        }

        if (WriteBackpressureTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(WriteBackpressureTimeout), WriteBackpressureTimeout, "Write backpressure timeout must be zero or positive.");
        }

        if (InterfaceName is not null)
        {
            ValidateCommonName(InterfaceName, nameof(InterfaceName));
        }

        ValidateCommonName(WintunTunnelType, nameof(WintunTunnelType));

        if (WintunDllPath is not null)
        {
            if (string.IsNullOrWhiteSpace(WintunDllPath))
            {
                throw new ArgumentException("WintunDllPath must not be empty or whitespace; use null for default probing.", nameof(WintunDllPath));
            }

            if (WintunDllPath.Contains('\0'))
            {
                throw new ArgumentException("WintunDllPath must not contain a NUL character.", nameof(WintunDllPath));
            }
        }
    }

    private static void ValidateCommonName(string name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Name must not be empty or whitespace.", paramName);
        }

        if (name.Length > WindowsMaxNameLength)
        {
            throw new ArgumentException($"Name is limited to {WindowsMaxNameLength} characters; got {name.Length}.", paramName);
        }

        foreach (char c in name)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("Name must not contain control characters.", paramName);
            }
        }
    }
}

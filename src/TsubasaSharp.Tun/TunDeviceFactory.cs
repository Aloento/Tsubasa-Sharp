using System.Runtime.InteropServices;
using TsubasaSharp.Client.Net;

namespace TsubasaSharp.Tun;

/// <summary>Chooses the TUN device implementation for the current operating system.</summary>
public static class TunDeviceFactory
{
    /// <summary>True on Linux and Windows. macOS utun, Android VpnService and iOS Network Extension are not implemented.</summary>
    public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    /// <summary>
    /// Creates the platform TUN device. On Linux the options' InterfaceName is optional; on Windows
    /// it must name the Wintun adapter. The caller (typically TunPipeline) owns the returned device.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">The current OS has no TUN implementation (for example macOS).</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> is invalid or missing a Windows adapter name.</exception>
    /// <exception cref="TunDeviceException">Opening the platform device failed (permissions, missing TUN, Wintun errors).</exception>
    public static ITunDevice Create(TunDeviceOptions? options = null)
    {
        options ??= new TunDeviceOptions();
        options.Validate();

        if (OperatingSystem.IsLinux())
        {
            return LinuxTunDevice.Open(options);
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsWintunDevice.Open(options);
        }

        throw new PlatformNotSupportedException(UnsupportedPlatformMessage());
    }

    internal static string UnsupportedPlatformMessage()
    {
        return $"TUN devices are not implemented for this platform ({RuntimeInformation.OSDescription}). " +
               "Implemented adapters: Linux (/dev/net/tun) and Windows (Wintun). " +
               "macOS utun is not implemented (this is not a working macOS TUN); Android would need VpnService and iOS a Network Extension, neither of which is provided.";
    }
}

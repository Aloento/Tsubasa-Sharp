using System.Runtime.InteropServices;
using TsubasaSharp.Client.Net;

namespace TsubasaSharp.Tun;

/// <summary>Chooses the TUN device implementation for the current operating system.</summary>
public static class TunDeviceFactory
{
    /// <summary>True on Linux, Windows and macOS. Mobile apps use their own VpnService or Network Extension devices.</summary>
    public static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>
    /// Creates the platform TUN device. On Linux the options' InterfaceName is optional. On Windows it
    /// must name the Wintun adapter. On macOS null, "utun" or "auto" lets the kernel choose utunN; an explicit
    /// utunN requests that unit. The caller (typically TunPipeline) owns the returned device.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">The current OS has no TUN implementation.</exception>
    /// <exception cref="ArgumentException"><paramref name="options"/> is invalid, missing a Windows adapter name or names an invalid macOS utun unit.</exception>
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

        if (OperatingSystem.IsMacOS())
        {
            return MacOsUtunDevice.Open(options);
        }

        throw new PlatformNotSupportedException(UnsupportedPlatformMessage());
    }

    internal static string UnsupportedPlatformMessage()
    {
        return $"TUN devices are not implemented for this platform ({RuntimeInformation.OSDescription}). " +
               "Implemented adapters: Linux (/dev/net/tun), Windows (Wintun) and macOS (utun). " +
               "Android and iOS use their app-level VpnService and Network Extension providers instead.";
    }
}

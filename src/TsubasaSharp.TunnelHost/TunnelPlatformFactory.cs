using System.Runtime.InteropServices;

namespace TsubasaSharp.TunnelHost;

/// <summary>Selects the OS ownership backend. Unsupported systems fail before any device or state change.</summary>
public static class TunnelPlatformFactory
{
    public static ITunnelPlatform Create(TunnelHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Platform is not null)
            return options.Platform;

        ITunnelProcessRunner runner = options.ProcessRunner ?? new TunnelProcessRunner();
        if (OperatingSystem.IsLinux())
            return new LinuxTunnelPlatform(runner, dnsBackend: options.LinuxDnsBackend);
        if (OperatingSystem.IsWindows())
            return new WindowsTunnelPlatform(runner);
        if (OperatingSystem.IsMacOS())
            return new MacOsTunnelPlatform(runner);

        throw new TunnelHostException(
            TunnelHostErrorCode.UnsupportedPlatform,
            $"Desktop TUN host OS ownership is not implemented for this operating system ({RuntimeInformation.OSDescription}). Linux (iproute2/resolvectl), Windows (PowerShell/NetTCPIP) and macOS (utun/route/networksetup) are supported.");
    }
}

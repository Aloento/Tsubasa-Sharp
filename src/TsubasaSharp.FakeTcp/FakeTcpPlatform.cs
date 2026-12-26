using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>Platform gate for the raw-socket transport (the wire codec and reliable endpoint are portable).</summary>
public static class FakeTcpPlatform
{
    /// <summary>
    /// True on platforms with an implemented raw transport: Linux x64/arm64 (raw sockets with
    /// iptables/nftables RST suppression) and Windows x64 (WinDivert). Windows arm64 and other
    /// platforms are not implemented; runtime privileges and the WinDivert files are checked separately by
    /// <see cref="FakeTcpCapabilities.Probe"/>.
    /// </summary>
    public static bool IsSupported =>
        IsLinuxSupported || IsWindowsX64Supported;

    internal static bool IsLinuxSupported =>
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    internal static bool IsWindowsX64Supported =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    internal static void EnsureLinuxSupported(string operation)
    {
        if (IsLinuxSupported)
            return;
        throw new PlatformNotSupportedException(
            $"{operation} requires Linux x64 or arm64 raw sockets; this process is {RuntimeInformation.OSDescription} " +
            $"({RuntimeInformation.ProcessArchitecture}). The IPv4/TCP codec and reliable endpoint state machine remain portable; " +
            "Linux raw-socket RST suppression is not available on this platform.");
    }

    internal static void EnsureSupported(string operation)
    {
        if (IsSupported)
            return;
        throw new PlatformNotSupportedException(
            $"{operation} requires Linux x64/arm64 raw sockets or Windows x64 with WinDivert; this process is {RuntimeInformation.OSDescription} " +
            $"({RuntimeInformation.ProcessArchitecture}). The IPv4/TCP codec and reliable endpoint state machine remain portable; " +
            "raw fake-TCP transports for macOS, Windows arm64, and other architectures are not implemented.");
    }
}

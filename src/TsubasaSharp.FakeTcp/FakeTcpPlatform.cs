using System.Net.Sockets;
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

    /// <summary>
    /// True when the current OS/architecture has an implemented raw transport that can carry the
    /// given address family (IPv4 or IPv6). Privileges, WinDivert files and firewall tooling are
    /// runtime concerns checked by the transport itself and by <see cref="FakeTcpCapabilities"/>.
    /// </summary>
    public static bool Supports(AddressFamily addressFamily) =>
        addressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && IsSupported;

    internal static void EnsureLinuxSupported(string operation)
    {
        if (IsLinuxSupported)
            return;
        throw new PlatformNotSupportedException(
            $"{operation} requires Linux x64 or arm64 raw sockets; this process is {RuntimeInformation.OSDescription} " +
            $"({RuntimeInformation.ProcessArchitecture}). The IPv4/TCP codec and reliable endpoint state machine remain portable; " +
            "Linux raw-socket RST suppression is not available on this platform.");
    }

    internal static void EnsureSupported(string operation) => EnsureSupportedCore(operation, "The IPv4/TCP codec and reliable endpoint state machine remain portable; ");

    /// <summary>Family-aware gate used by the IPv6 datagram plumbing; both transports are dual-stack by design.</summary>
    internal static void EnsureSupported(AddressFamily addressFamily, string operation)
    {
        if (addressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentOutOfRangeException(nameof(addressFamily), "only IPv4 and IPv6 fake-TCP transports are implemented");
        if (IsSupported)
            return;
        EnsureSupportedCore(operation, "The IPv4 and IPv6/TCP codecs and reliable endpoint state machine remain portable; ");
    }

    private static void EnsureSupportedCore(string operation, string codecSentence)
    {
        if (IsSupported)
            return;
        throw new PlatformNotSupportedException(
            $"{operation} requires Linux x64/arm64 raw sockets or Windows x64 with WinDivert; this process is {RuntimeInformation.OSDescription} " +
            $"({RuntimeInformation.ProcessArchitecture}). {codecSentence}" +
            "raw fake-TCP transports for macOS, Windows arm64, and other architectures are not implemented.");
    }
}

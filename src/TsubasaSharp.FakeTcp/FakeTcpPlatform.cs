using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>Platform gate for the raw-socket transport (the wire codec and reliable endpoint are portable).</summary>
public static class FakeTcpPlatform
{
    /// <summary>True on the implemented raw transports: Linux x64 and Linux arm64.</summary>
    public static bool IsSupported =>
        OperatingSystem.IsLinux() &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    internal static void EnsureSupported(string operation)
    {
        if (IsSupported)
            return;
        throw new PlatformNotSupportedException(
            $"{operation} requires Linux x64 or arm64 raw sockets; this process is {RuntimeInformation.OSDescription} " +
            $"({RuntimeInformation.ProcessArchitecture}). The IPv4/TCP codec and reliable endpoint state machine remain portable; " +
            "raw fake-TCP transports for Windows, macOS, and other architectures are not implemented.");
    }
}

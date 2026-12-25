using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>Platform gate for the raw-socket transport (the wire codec and reliable endpoint are portable).</summary>
public static class FakeTcpPlatform
{
    /// <summary>True on the only raw transport implemented by this slice: Linux x64.</summary>
    public static bool IsSupported =>
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    internal static void EnsureSupported(string operation)
    {
        if (IsSupported)
            return;
        throw new PlatformNotSupportedException(
            $"{operation} requires Linux x64 raw sockets in this slice; this process is {RuntimeInformation.OSDescription} " +
            $"({RuntimeInformation.ProcessArchitecture}). The IPv4/TCP codec and reliable endpoint state machine remain portable; " +
            "Windows/macOS and non-x64 raw transports are not implemented yet.");
    }
}

using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>Result of probing whether the current process can open and drive a fake-TCP transport.</summary>
public sealed record FakeTcpCapability(bool Supported, string Detail)
{
    /// <summary>Creates an unsupported result with the reason in <see cref="Detail"/>.</summary>
    public static FakeTcpCapability Unsupported(string detail) => new(false, detail);

    /// <summary>Creates a supported result with an explanatory detail message.</summary>
    public static FakeTcpCapability Available(string detail) => new(true, detail);
}

/// <summary>
/// Runtime capability detection for the raw fake-TCP transport. On Linux a probe opens a real raw
/// IPv4/TCP socket, attaches the port filter and installs and removes a scoped RST-suppression rule;
/// on Windows x64 it opens and closes the WinDivert receive and send handles, including signed driver
/// installation where needed. A positive result means the transport can actually be used by this
/// process. Results are cached for the process lifetime.
/// </summary>
public static class FakeTcpCapabilities
{
    private static readonly Lazy<FakeTcpCapability> Cached = new(ProbeCore, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Returns the cached capability. When unsupported, <see cref="FakeTcpCapability.Detail"/> explains why
    /// (unsupported OS/architecture, missing raw-socket/WinDivert privilege, missing WinDivert files,
    /// or missing RST-suppression tooling).
    /// </summary>
    public static FakeTcpCapability Probe() => Cached.Value;

    private static FakeTcpCapability ProbeCore()
    {
        if (!FakeTcpPlatform.IsSupported)
        {
            return FakeTcpCapability.Unsupported(
                $"fake-TCP requires Linux x64/arm64 raw sockets or Windows x64 with WinDivert; this process is " +
                $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}). " +
                "raw fake-TCP transports for macOS, Windows arm64, and other architectures are not implemented.");
        }

        ushort port;
        try
        {
            using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            reservation.Bind(new IPEndPoint(IPAddress.Any, 0));
            port = (ushort)((IPEndPoint)reservation.LocalEndPoint!).Port;
        }
        catch (Exception ex)
        {
            return FakeTcpCapability.Unsupported($"could not reserve a probe port: {ex.Message}");
        }

        try
        {
            RawTcpSocket socket = RawTcpSocket.Open(port);
            socket.Dispose();
            Exception? cleanupError = socket.CleanupError;
            if (cleanupError is not null)
            {
                return FakeTcpCapability.Unsupported(OperatingSystem.IsWindows()
                    ? $"could not release the probe WinDivert handles: {cleanupError.Message}"
                    : $"could not remove the probe RST-suppression rule: {cleanupError.Message}");
            }
            if (OperatingSystem.IsWindows())
                return FakeTcpCapability.Available(
                    "WinDivert 2.2.2 x64 receive/send handles are available; installing or opening the signed driver requires Administrator rights.");
            return FakeTcpCapability.Available(
                "raw IPv4/TCP sockets (CAP_NET_RAW) and RST suppression via iptables/nftables (CAP_NET_ADMIN) are available.");
        }
        catch (Exception ex)
        {
            return FakeTcpCapability.Unsupported(ex.Message);
        }
    }
}

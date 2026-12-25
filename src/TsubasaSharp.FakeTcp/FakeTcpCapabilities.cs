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
/// Runtime capability detection for the raw-socket fake-TCP transport. A probe opens a real raw
/// IPv4/TCP socket, attaches the port filter and installs and removes a scoped RST-suppression rule,
/// so a positive result means the transport can actually be used by this process, not just that the OS
/// is Linux. Results are cached for the process lifetime.
/// </summary>
public static class FakeTcpCapabilities
{
    private static readonly Lazy<FakeTcpCapability> Cached = new(ProbeCore, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Returns the cached capability. When unsupported, <see cref="FakeTcpCapability.Detail"/> explains why
    /// (unsupported OS/architecture, missing raw-socket privilege, or missing RST-suppression tooling/privilege).
    /// </summary>
    public static FakeTcpCapability Probe() => Cached.Value;

    private static FakeTcpCapability ProbeCore()
    {
        if (!FakeTcpPlatform.IsSupported)
        {
            return FakeTcpCapability.Unsupported(
                $"fake-TCP requires Linux x64 or arm64 raw sockets; this process is " +
                $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}). " +
                "raw fake-TCP transports for Windows, macOS, and other architectures are not implemented.");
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
                return FakeTcpCapability.Unsupported($"could not remove the probe RST-suppression rule: {cleanupError.Message}");
            return FakeTcpCapability.Available(
                "raw IPv4/TCP sockets (CAP_NET_RAW) and RST suppression via iptables/nftables (CAP_NET_ADMIN) are available.");
        }
        catch (Exception ex)
        {
            return FakeTcpCapability.Unsupported(ex.Message);
        }
    }
}

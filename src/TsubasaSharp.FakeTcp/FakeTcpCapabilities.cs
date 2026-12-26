using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>Result of probing whether the current process can open and drive a fake-TCP transport.</summary>
public sealed record FakeTcpCapability(bool Supported, string Detail)
{
    /// <summary>Address family this result describes, or null for a manually constructed result.</summary>
    public AddressFamily? AddressFamily { get; init; }

    /// <summary>Creates an unsupported result with the reason in <see cref="Detail"/>.</summary>
    public static FakeTcpCapability Unsupported(string detail) => new(false, detail);

    /// <summary>Creates a supported result with an explanatory detail message.</summary>
    public static FakeTcpCapability Available(string detail) => new(true, detail);
}

/// <summary>
/// Runtime capability detection for the raw fake-TCP transport. On Linux a probe opens a real raw
/// TCP socket for the requested address family (AF_INET or AF_INET6), attaches the port filter
/// and acquires and removes a scoped family-specific RST-suppression rule; on Windows x64 it opens
/// and closes the WinDivert receive and send handles with the matching IPv4 or IPv6 filter,
/// including signed driver installation where needed. A positive result means the transport for
/// that family can actually be used by this process. Results are cached per address family for
/// the process lifetime; an IPv4 failure does not suppress an independent IPv6 probe.
/// </summary>
public static class FakeTcpCapabilities
{
    private static readonly Lazy<FakeTcpCapability> Cached = new(
        () => ProbeCore(AddressFamily.InterNetwork) with { AddressFamily = AddressFamily.InterNetwork },
        LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<FakeTcpCapability> CachedIpv6 = new(
        () => ProbeCore(AddressFamily.InterNetworkV6) with { AddressFamily = AddressFamily.InterNetworkV6 },
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Returns the cached IPv4 capability (the original probe). When unsupported, <see cref="FakeTcpCapability.Detail"/>
    /// explains why (unsupported OS/architecture, missing raw-socket/WinDivert privilege, missing WinDivert files,
    /// or missing RST-suppression tooling).
    /// </summary>
    public static FakeTcpCapability Probe() => Cached.Value;

    /// <summary>
    /// Returns the cached capability for an address family. IPv4 and IPv6 are probed and cached
    /// independently through the platform's transport (Linux raw sockets/iptables or ip6tables/nft,
    /// Windows x64 WinDivert). Other families are rejected as unsupported.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The family is neither IPv4 nor IPv6.</exception>
    public static FakeTcpCapability Probe(AddressFamily addressFamily) => addressFamily switch
    {
        AddressFamily.InterNetwork => Cached.Value,
        AddressFamily.InterNetworkV6 => CachedIpv6.Value,
        _ => throw new ArgumentOutOfRangeException(nameof(addressFamily), "fake-TCP capabilities can be probed only for IPv4 and IPv6"),
    };

    /// <summary>Convenience accessor for the cached IPv6 capability; equivalent to Probe(AddressFamily.InterNetworkV6).</summary>
    public static FakeTcpCapability ProbeIpv6() => CachedIpv6.Value;

    private static FakeTcpCapability ProbeCore(AddressFamily addressFamily)
    {
        bool isIpv6 = addressFamily == AddressFamily.InterNetworkV6;
        string familyName = isIpv6 ? "IPv6" : "IPv4";
        string platforms = isIpv6
            ? $"fake-TCP {familyName} requires Linux x64/arm64 raw sockets or Windows x64 with WinDivert; this process is {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}). " +
              "IPv6 raw fake-TCP transports for macOS, Windows arm64, and other architectures are not implemented."
            : $"fake-TCP requires Linux x64/arm64 raw sockets or Windows x64 with WinDivert; this process is {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}). " +
              "raw fake-TCP transports for macOS, Windows arm64, and other architectures are not implemented.";
        if (!FakeTcpPlatform.Supports(addressFamily))
            return FakeTcpCapability.Unsupported(platforms);

        ushort port;
        try
        {
            using var reservation = new Socket(addressFamily, SocketType.Stream, ProtocolType.Tcp);
            reservation.Bind(new IPEndPoint(isIpv6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            port = (ushort)((IPEndPoint)reservation.LocalEndPoint!).Port;
        }
        catch (Exception ex)
        {
            return FakeTcpCapability.Unsupported($"could not reserve an {familyName} probe port: {ex.Message}");
        }

        try
        {
            if (isIpv6)
            {
                IRawTcpSocket6 socket6 = RawTcpSocket6.Open(port);
                socket6.Dispose();
                Exception? cleanupError6 = socket6.CleanupError;
                if (cleanupError6 is not null)
                {
                    return FakeTcpCapability.Unsupported(OperatingSystem.IsWindows()
                        ? $"could not release the probe WinDivert handles: {cleanupError6.Message}"
                        : $"could not remove the probe RST-suppression rule: {cleanupError6.Message}");
                }
                if (OperatingSystem.IsWindows())
                    return FakeTcpCapability.Available(
                        "WinDivert 2.2.2 x64 IPv6 receive/send handles are available; installing or opening the signed driver requires Administrator rights.");
                return FakeTcpCapability.Available(
                    "raw IPv6/TCP sockets (CAP_NET_RAW) and IPv6 RST suppression via ip6tables/nftables (CAP_NET_ADMIN) are available.");
            }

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

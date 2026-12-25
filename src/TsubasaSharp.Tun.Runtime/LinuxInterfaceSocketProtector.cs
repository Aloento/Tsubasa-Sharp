using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// Pins IPv4 and IPv6 direct sockets to one captured Linux upstream interface with SO_BINDTODEVICE.
/// This keeps both TCP connects and UDP sends on the physical path so they cannot re-enter the TUN.
/// Applying the option normally requires CAP_NET_RAW (or root); a failure throws
/// <see cref="SocketProtectionException"/> and the flow is rejected before any packet is sent.
/// </summary>
public sealed class LinuxInterfaceSocketProtector : ISocketProtector
{
    internal const int SolSocket = 1;
    internal const int SoBindToDevice = 25;

    private readonly byte[] _optionValue;

    public LinuxInterfaceSocketProtector(string upstreamInterface)
    {
        UpstreamInterface = ValidateInterfaceName(upstreamInterface, nameof(upstreamInterface));
        _optionValue = BuildBindOptionValue(UpstreamInterface);
    }

    /// <summary>The captured Linux interface name.</summary>
    public string UpstreamInterface { get; }

    internal static string ValidateInterfaceName(string? upstreamInterface, string paramName)
    {
        if (string.IsNullOrWhiteSpace(upstreamInterface))
            throw new ArgumentException("An upstream interface name is required.", paramName);
        if (Encoding.UTF8.GetByteCount(upstreamInterface) > 15)
            throw new ArgumentException("A Linux interface name is limited to 15 UTF-8 bytes.", paramName);
        for (int i = 0; i < upstreamInterface.Length; i++)
        {
            char c = upstreamInterface[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\0')
                throw new ArgumentException("The upstream interface name contains an invalid character.", paramName);
        }
        return upstreamInterface;
    }

    internal static byte[] BuildBindOptionValue(string upstreamInterface)
    {
        ValidateInterfaceName(upstreamInterface, nameof(upstreamInterface));
        return Encoding.UTF8.GetBytes(upstreamInterface + "\0");
    }

    public void Protect(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (socket.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new SocketProtectionException("Only IPv4 and IPv6 sockets can be protected.");
        if (!OperatingSystem.IsLinux())
            throw new SocketProtectionException("Linux socket protection (SO_BINDTODEVICE) is only available on Linux.");
        try
        {
            socket.SetRawSocketOption(SolSocket, SoBindToDevice, _optionValue);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            throw new SocketProtectionException(
                "Direct socket protection failed: SO_BINDTODEVICE could not pin the socket to the captured upstream interface.",
                ex);
        }
    }
}

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// Pins direct sockets to the Windows adapter that owns the captured default gateway. IPv4 and UDP/TCP
/// sockets get IP_UNICAST_IF with the adapter index in network byte order and are bound to the captured
/// local IPv4 address so their packets leave the physical path and cannot re-enter the TUN. IPv6 sockets
/// get IPV6_UNICAST_IF in host byte order and, when available, are bound to the captured local IPv6
/// address. Protection must run before the socket is bound; failures throw
/// <see cref="SocketProtectionException"/> so the flow is rejected closed.
/// </summary>
public sealed class WindowsUpstreamSocketProtector : ISocketProtector
{
    internal const int IpprotoIp = 0;
    internal const int IpprotoIpv6 = 41;
    internal const int IpUnicastIf = 31;
    internal const int Ipv6UnicastIf = 31;
    private const int MaximumInterfaceIndex = 0x00FF_FFFF;

    public WindowsUpstreamSocketProtector(
        int upstreamInterfaceIndex,
        IEnumerable<IPAddress> upstreamIPv4Addresses,
        IEnumerable<IPAddress>? upstreamIPv6Addresses = null,
        int? upstreamIPv6InterfaceIndex = null)
    {
        if (upstreamInterfaceIndex is <= 0 or > MaximumInterfaceIndex)
            throw new ArgumentOutOfRangeException(nameof(upstreamInterfaceIndex), upstreamInterfaceIndex, "A positive 24-bit Windows interface index is required.");
        int ipv6InterfaceIndex = upstreamIPv6InterfaceIndex ?? upstreamInterfaceIndex;
        if (ipv6InterfaceIndex is <= 0 or > MaximumInterfaceIndex)
            throw new ArgumentOutOfRangeException(nameof(upstreamIPv6InterfaceIndex), ipv6InterfaceIndex, "A positive 24-bit Windows interface index is required.");
        ArgumentNullException.ThrowIfNull(upstreamIPv4Addresses);
        IPAddress? localIPv4 = null;
        foreach (IPAddress? address in upstreamIPv4Addresses)
        {
            if (IsUsableIPv4(address))
            {
                localIPv4 = address;
                break;
            }
        }
        if (localIPv4 is null)
            throw new ArgumentException("At least one usable upstream IPv4 address is required.", nameof(upstreamIPv4Addresses));
        IPAddress? localIPv6 = null;
        if (upstreamIPv6Addresses is not null)
        {
            foreach (IPAddress? address in upstreamIPv6Addresses)
            {
                if (IsUsableIPv6(address))
                {
                    localIPv6 = address;
                    break;
                }
            }
        }
        UpstreamInterfaceIndex = upstreamInterfaceIndex;
        UpstreamIPv6InterfaceIndex = ipv6InterfaceIndex;
        LocalIPv4Address = localIPv4;
        LocalIPv6Address = localIPv6;
    }

    public int UpstreamInterfaceIndex { get; }
    public int UpstreamIPv6InterfaceIndex { get; }
    public IPAddress LocalIPv4Address { get; }
    public IPAddress? LocalIPv6Address { get; }

    /// <summary>IP_UNICAST_IF takes a 4-byte IPv4 address in network byte order (the index in network order).</summary>
    internal static byte[] BuildIPv4UnicastIfOptionValue(int interfaceIndex)
    {
        ValidateInterfaceIndex(interfaceIndex);
        byte[] value = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, (uint)interfaceIndex);
        return value;
    }

    /// <summary>IPV6_UNICAST_IF takes a 4-byte interface index in host byte order.</summary>
    internal static byte[] BuildIPv6UnicastIfOptionValue(int interfaceIndex)
    {
        ValidateInterfaceIndex(interfaceIndex);
        return BitConverter.GetBytes(interfaceIndex);
    }

    private static void ValidateInterfaceIndex(int interfaceIndex)
    {
        if (interfaceIndex is <= 0 or > MaximumInterfaceIndex)
            throw new ArgumentOutOfRangeException(nameof(interfaceIndex), interfaceIndex, "A positive 24-bit Windows interface index is required.");
    }

    private static bool IsUsableIPv4(IPAddress? address)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetwork || address.IsIPv4MappedToIPv6)
            return false;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast))
            return false;
        byte[] bytes = address.GetAddressBytes();
        if (bytes[0] == 0 || bytes[0] >= 224)
            return false;
        return !(bytes[0] == 169 && bytes[1] == 254);
    }

    private static bool IsUsableIPv6(IPAddress? address)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetworkV6 || address.IsIPv4MappedToIPv6)
            return false;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any))
            return false;
        if (address.IsIPv6Multicast || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal)
            return false;
        return true;
    }

    public void Protect(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (socket.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new SocketProtectionException("Only IPv4 and IPv6 sockets can be protected.");
        if (!OperatingSystem.IsWindows())
            throw new SocketProtectionException("Windows socket protection is only available on Windows.");
        if (socket.IsBound)
            throw new SocketProtectionException("Windows direct socket protection must run before the socket is bound.");
        try
        {
            if (socket.AddressFamily == AddressFamily.InterNetwork)
            {
                socket.SetRawSocketOption(IpprotoIp, IpUnicastIf, BuildIPv4UnicastIfOptionValue(UpstreamInterfaceIndex));
                socket.Bind(new IPEndPoint(LocalIPv4Address, 0));
            }
            else
            {
                socket.SetRawSocketOption(IpprotoIpv6, Ipv6UnicastIf, BuildIPv6UnicastIfOptionValue(UpstreamIPv6InterfaceIndex));
                if (LocalIPv6Address is not null)
                    socket.Bind(new IPEndPoint(LocalIPv6Address, 0));
            }
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            throw new SocketProtectionException(
                "Direct socket protection failed: the socket could not be pinned to the captured upstream adapter.",
                ex);
        }
    }
}

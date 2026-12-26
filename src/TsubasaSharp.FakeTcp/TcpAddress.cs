using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.FakeTcp;

/// <summary>An IPv4 or IPv6 address held in a fixed-size, allocation-free form with its family.</summary>
internal readonly struct TcpAddress : IEquatable<TcpAddress>
{
    private readonly ulong _high;
    private readonly ulong _low;
    private readonly AddressFamily _family;

    private TcpAddress(AddressFamily family, ulong high, ulong low)
    {
        _family = family;
        _high = high;
        _low = low;
    }

    public AddressFamily AddressFamily => _family;
    public bool IsIpv6 => _family == AddressFamily.InterNetworkV6;

    public static TcpAddress From(Ipv4Address address) =>
        new(AddressFamily.InterNetwork, 0, ((ulong)address.A << 24) | ((ulong)address.B << 16) | ((ulong)address.C << 8) | address.D);

    public static TcpAddress From(Ipv6Address address) =>
        new(AddressFamily.InterNetworkV6, address.High, address.Low);

    public Ipv4Address AsIpv4
    {
        get
        {
            if (_family != AddressFamily.InterNetwork)
                throw new InvalidOperationException("the endpoint is not IPv4");
            uint value = (uint)_low;
            return new Ipv4Address((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);
        }
    }

    public Ipv6Address AsIpv6
    {
        get
        {
            if (_family != AddressFamily.InterNetworkV6)
                throw new InvalidOperationException("the endpoint is not IPv6");
            return new Ipv6Address(_high, _low);
        }
    }

    public IPAddress ToIPAddress() => _family == AddressFamily.InterNetworkV6 ? AsIpv6.ToIPAddress() : AsIpv4.ToIPAddress();

    public bool Equals(TcpAddress other) => _family == other._family && _high == other._high && _low == other._low;
    public override bool Equals(object? obj) => obj is TcpAddress other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(_family, _high, _low);
    public override string ToString() => _family == AddressFamily.InterNetworkV6 ? AsIpv6.ToString() : AsIpv4.ToString();
    public static bool operator ==(TcpAddress left, TcpAddress right) => left.Equals(right);
    public static bool operator !=(TcpAddress left, TcpAddress right) => !left.Equals(right);
}

/// <summary>A family-tagged address and port, usable as a dictionary key for peer flows of either family.</summary>
internal readonly record struct TcpFlowEndPoint(TcpAddress Address, ushort Port)
{
    public IPEndPoint ToIPEndPoint() => new(Address.ToIPAddress(), Port);
}

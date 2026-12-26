using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.RelayPaths;

/// <summary>An address/port pair used by latest relay paths, with IPv4-mapped IPv6 normalised to IPv4.</summary>
public readonly record struct RelayEndpoint
{
    public RelayEndpoint(IPAddress address, int port)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException("A relay endpoint must be IPv4 or IPv6.", nameof(address));
        }

        if ((uint)port > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(port));
        Address = address;
        Port = port;
    }

    public IPAddress Address { get; }
    public int Port { get; }
    public bool IsIPv4 => Address.AddressFamily == AddressFamily.InterNetwork;
    public bool SameAddress(RelayEndpoint other) => Address.Equals(other.Address);
}

public enum RelayPathMovement
{
    None,
    New,
    Near,
    Far,
}

public readonly record struct RelayPathUpdate(bool AdvancedHigh, RelayPathMovement Movement);
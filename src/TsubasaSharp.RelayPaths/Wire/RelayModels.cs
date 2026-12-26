using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.RelayPaths;

/// <summary>One hop as reported by the latest relay hop field. Hop zero is the reporter's next hop.</summary>
public readonly record struct HopStatus(int Hop, TimeSpan RoundTrip, double Loss, double RateBytesPerSecond, int WindowLow, int WindowHigh);

/// <summary>A receiver's authenticated totals for one path in one counter phase.</summary>
public readonly record struct PathReport(int Path, ulong Counter, ulong Packets, ulong Bytes, ulong ReceivedAtMicroseconds, uint HeldMicroseconds);

/// <summary>An acknowledgement naming one declaration tag at an exact serial.</summary>
public readonly record struct SeenDeclaration(byte Tag, ushort Version);

/// <summary>Carry limits advertised by a peer; low six bits are a path count, with zero meaning no limit.</summary>
public readonly record struct RelayCarryDeclaration(byte Raw)
{
    public bool Alone => (Raw & RelayWireConstants.CarryAloneFlag) != 0;
    public bool Few => (Raw & RelayWireConstants.CarryFewFlag) != 0;
    public int PathLimit => Raw & RelayWireConstants.CarryCountMask;

    public static RelayCarryDeclaration FromOptions(bool alone, bool few, int pathLimit)
    {
        if (pathLimit is < 0 or > RelayWireConstants.CarryCountMask)
        {
            throw new ArgumentOutOfRangeException(nameof(pathLimit));
        }

        byte raw = (byte)pathLimit;
        if (alone) raw |= RelayWireConstants.CarryAloneFlag;
        if (few) raw |= RelayWireConstants.CarryFewFlag;
        return new RelayCarryDeclaration(raw);
    }
}

/// <summary>A host address and the prefix width of a relay path declaration.</summary>
public sealed record RelayAddressPrefix
{
    public RelayAddressPrefix(IPAddress address, byte prefixBits)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        int maxBits;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            maxBits = 32;
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            maxBits = 128;
        }
        else
        {
            throw new ArgumentException("Only IPv4 and IPv6 path addresses are supported.", nameof(address));
        }

        if (prefixBits > maxBits)
        {
            throw new ArgumentOutOfRangeException(nameof(prefixBits));
        }

        Address = address;
        PrefixBits = prefixBits;
    }

    public IPAddress Address { get; }
    public byte PrefixBits { get; }
    public bool IsIPv4 => Address.AddressFamily == AddressFamily.InterNetwork;
}
using System.Buffers.Binary;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

/// <summary>
/// Immutable IPv4/IPv6 address value type. It never allocates for equality, hashing or packet
/// reads/writes, which keeps it usable on the packet path. <c>default</c> is 0.0.0.0.
/// </summary>
public readonly struct IpAddress : IEquatable<IpAddress>
{
    private readonly ulong _hi;
    private readonly ulong _lo;
    private readonly bool _isV6;

    private IpAddress(ulong hi, ulong lo, bool isV6)
    {
        _hi = hi;
        _lo = lo;
        _isV6 = isV6;
    }

    public static IpAddress IPv4Any => default;
    public static IpAddress IPv4Loopback { get; } = new(0, 0x7F000001UL, false);
    public static IpAddress IPv4Broadcast { get; } = new(0, 0xFFFFFFFFUL, false);
    public static IpAddress IPv6Any => new(0, 0, true);
    public static IpAddress IPv6Loopback => new(0, 1, true);

    public bool IsIPv4 => !_isV6;
    public bool IsIPv6 => _isV6;
    public AddressFamily Family => _isV6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
    public bool IsUnspecified => _hi == 0 && _lo == 0;
    public bool IsLoopback => _isV6 ? _hi == 0 && _lo == 1 : ((uint)_lo >> 24) == 127;
    public bool IsMulticast => _isV6 ? (_hi >> 56) == 0xFF : ((uint)_lo >> 28) == 0xE;
    public bool IsBroadcast => !_isV6 && (uint)_lo == 0xFFFFFFFF;
    public bool IsLinkLocal => _isV6
        ? (_hi & 0xFFC0000000000000UL) == 0xFE80000000000000UL
        : ((uint)_lo >> 16) == 0xA9FE;

    /// <summary>True for ::ffff:a.b.c.d, the IPv4-mapped IPv6 form.</summary>
    public bool IsIPv4MappedToIPv6 => _isV6 && _hi == 0 && (_lo >> 32) == 0x0000FFFFUL;

    internal uint IPv4Value => (uint)_lo;
    internal ulong High64 => _hi;
    internal ulong Low64 => _lo;

    /// <summary>Returns the IPv4 form for IPv4-mapped IPv6 addresses; other addresses are returned unchanged.</summary>
    public IpAddress MapToIPv4()
    {
        if (!_isV6) return this;
        if (!IsIPv4MappedToIPv6) throw new InvalidOperationException("Only IPv4-mapped IPv6 addresses can be mapped to IPv4.");
        return new IpAddress(0, (uint)_lo, false);
    }

    /// <summary>Returns the IPv4-mapped IPv6 form for IPv4 addresses; IPv6 addresses are returned unchanged.</summary>
    public IpAddress MapToIPv6()
    {
        if (_isV6) return this;
        return new IpAddress(0, 0x0000FFFF00000000UL | (uint)_lo, true);
    }

    /// <summary>Writes the 4 (IPv4) or 16 (IPv6) address bytes in network order.</summary>
    public void WriteTo(Span<byte> destination)
    {
        if (!TryWriteTo(destination, out _)) throw new ArgumentException("Destination is too short for the address.", nameof(destination));
    }

    public bool TryWriteTo(Span<byte> destination, out int written)
    {
        if (!_isV6)
        {
            if (destination.Length < 4) { written = 0; return false; }
            BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)_lo);
            written = 4;
            return true;
        }

        if (destination.Length < 16) { written = 0; return false; }
        BinaryPrimitives.WriteUInt64BigEndian(destination, _hi);
        BinaryPrimitives.WriteUInt64BigEndian(destination[8..], _lo);
        written = 16;
        return true;
    }

    public byte[] GetAddressBytes()
    {
        var bytes = new byte[_isV6 ? 16 : 4];
        WriteTo(bytes);
        return bytes;
    }

    /// <summary>Reads an address of the given family from the start of <paramref name="bytes"/>.</summary>
    public static IpAddress Read(ReadOnlySpan<byte> bytes, AddressFamily family)
    {
        if (!TryRead(bytes, family, out var address)) throw new ArgumentException("Buffer is too short for the address family.", nameof(bytes));
        return address;
    }

    public static bool TryRead(ReadOnlySpan<byte> bytes, AddressFamily family, out IpAddress address)
    {
        if (family == AddressFamily.InterNetwork)
        {
            if (bytes.Length < 4) { address = default; return false; }
            address = new IpAddress(0, BinaryPrimitives.ReadUInt32BigEndian(bytes), false);
            return true;
        }

        if (family == AddressFamily.InterNetworkV6)
        {
            if (bytes.Length < 16) { address = default; return false; }
            address = new IpAddress(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]), true);
            return true;
        }

        address = default;
        return false;
    }

    public static IpAddress Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!TryParse(text, out var address)) throw new FormatException($"'{text}' is not a valid IP address.");
        return address;
    }

    public static bool TryParse(ReadOnlySpan<char> text, out IpAddress address)
    {
        if (!System.Net.IPAddress.TryParse(text, out var parsed))
        {
            address = default;
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!parsed.TryWriteBytes(bytes, out int written))
        {
            address = default;
            return false;
        }

        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            address = new IpAddress(0, BinaryPrimitives.ReadUInt32BigEndian(bytes), false);
            return true;
        }

        if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
        {
            address = new IpAddress(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]), true);
            return true;
        }

        address = default;
        return false;
    }

    public override string ToString()
    {
        if (!_isV6)
        {
            uint value = (uint)_lo;
            return $"{value >> 24}.{(value >> 16) & 0xFF}.{(value >> 8) & 0xFF}.{value & 0xFF}";
        }

        Span<byte> bytes = stackalloc byte[16];
        WriteTo(bytes);
        return new System.Net.IPAddress(bytes).ToString();
    }

    public bool Equals(IpAddress other) => _isV6 == other._isV6 && _hi == other._hi && _lo == other._lo;
    public override bool Equals(object? obj) => obj is IpAddress other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(_isV6, _hi, _lo);
    public static bool operator ==(IpAddress left, IpAddress right) => left.Equals(right);
    public static bool operator !=(IpAddress left, IpAddress right) => !left.Equals(right);
}

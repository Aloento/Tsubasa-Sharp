using System.Buffers.Binary;
using System.Globalization;
using System.Net;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// An IPv6 address: sixteen bytes in wire order. Zone/scope identifiers are not carried;
/// link-local addresses that need an interface scope are rejected by the parsers.
/// </summary>
public readonly struct Ipv6Address : IEquatable<Ipv6Address>
{
    private readonly ulong _high;
    private readonly ulong _low;

    /// <summary>Builds an address from the first and second eight-byte halves, read as big-endian integers.</summary>
    public Ipv6Address(ulong high, ulong low)
    {
        _high = high;
        _low = low;
    }

    public ulong High => _high;
    public ulong Low => _low;

    public bool IsIPv4MappedToIPv6 => _high == 0 && (_low >> 32) == 0xFFFF;

    public static Ipv6Address Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!TryParse(text, out Ipv6Address address))
            throw new FormatException($"not an IPv6 address: '{text}'");
        return address;
    }

    public static bool TryParse(ReadOnlySpan<char> text, out Ipv6Address address)
    {
        address = default;
        if (text.IndexOfAny('%', '[', ']') >= 0)
            return false;
        if (!IPAddress.TryParse(text, out IPAddress? parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            return false;
        if (parsed.ScopeId != 0)
            return false;
        Span<byte> bytes = stackalloc byte[16];
        if (!parsed.TryWriteBytes(bytes, out int written) || written != 16)
            return false;
        address = FromBytes(bytes);
        return true;
    }

    public static Ipv6Address FromIPAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            throw new ArgumentException("only IPv6 addresses are supported", nameof(address));
        if (address.ScopeId != 0)
            throw new ArgumentException("IPv6 addresses with a scope/zone identifier are not supported", nameof(address));
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int written) || written != 16)
            throw new ArgumentException("invalid IPv6 address", nameof(address));
        return FromBytes(bytes);
    }

    public static Ipv6Address FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 16)
            throw new ArgumentException("an IPv6 address requires exactly sixteen bytes", nameof(bytes));
        return new Ipv6Address(
            BinaryPrimitives.ReadUInt64BigEndian(bytes),
            BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]));
    }

    public IPAddress ToIPAddress()
    {
        Span<byte> bytes = stackalloc byte[16];
        WriteTo(bytes);
        return new IPAddress(bytes);
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < 16)
            throw new ArgumentException("destination must hold at least sixteen bytes", nameof(destination));
        BinaryPrimitives.WriteUInt64BigEndian(destination, _high);
        BinaryPrimitives.WriteUInt64BigEndian(destination[8..], _low);
    }

    public bool Equals(Ipv6Address other) => _high == other._high && _low == other._low;
    public override bool Equals(object? obj) => obj is Ipv6Address other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(_high, _low);
    public override string ToString() => ToIPAddress().ToString();
    public static bool operator ==(Ipv6Address left, Ipv6Address right) => left.Equals(right);
    public static bool operator !=(Ipv6Address left, Ipv6Address right) => !left.Equals(right);
}

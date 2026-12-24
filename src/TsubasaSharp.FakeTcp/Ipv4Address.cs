using System.Globalization;
using System.Net;

namespace TsubasaSharp.FakeTcp;

/// <summary>An IPv4 address: four bytes in wire order, with no heap allocation per use.</summary>
public readonly struct Ipv4Address : IEquatable<Ipv4Address>
{
    private readonly uint _value;

    public Ipv4Address(byte a, byte b, byte c, byte d)
    {
        _value = ((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d;
    }

    public byte A => (byte)(_value >> 24);
    public byte B => (byte)(_value >> 16);
    public byte C => (byte)(_value >> 8);
    public byte D => (byte)_value;

    public static Ipv4Address Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!TryParse(text, out Ipv4Address address))
            throw new FormatException($"not an IPv4 address: '{text}'");
        return address;
    }

    public static bool TryParse(ReadOnlySpan<char> text, out Ipv4Address address)
    {
        address = default;
        if (!IPAddress.TryParse(text, out IPAddress? parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        Span<byte> bytes = stackalloc byte[4];
        if (!parsed.TryWriteBytes(bytes, out int written) || written != 4)
            return false;
        address = new Ipv4Address(bytes[0], bytes[1], bytes[2], bytes[3]);
        return true;
    }

    public static Ipv4Address FromIPAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("only IPv4 addresses are supported", nameof(address));
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int written) || written != 4)
            throw new ArgumentException("invalid IPv4 address", nameof(address));
        return new Ipv4Address(bytes[0], bytes[1], bytes[2], bytes[3]);
    }

    public IPAddress ToIPAddress() => new(new byte[] { A, B, C, D });

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < 4)
            throw new ArgumentException("destination must hold at least four bytes", nameof(destination));
        destination[0] = A;
        destination[1] = B;
        destination[2] = C;
        destination[3] = D;
    }

    public bool Equals(Ipv4Address other) => _value == other._value;
    public override bool Equals(object? obj) => obj is Ipv4Address other && Equals(other);
    public override int GetHashCode() => unchecked((int)_value);
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{A}.{B}.{C}.{D}");
    public static bool operator ==(Ipv4Address left, Ipv4Address right) => left.Equals(right);
    public static bool operator !=(Ipv4Address left, Ipv4Address right) => !left.Equals(right);
}


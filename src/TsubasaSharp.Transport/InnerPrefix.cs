using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Transport;

/// <summary>An IPv4 or IPv6 prefix used for inner address declarations and routing policy.</summary>
public readonly record struct InnerPrefix
{
    public InnerPrefix(IPAddress address, int bits)
    {
        ArgumentNullException.ThrowIfNull(address);
        int max = address.AddressFamily == AddressFamily.InterNetwork ? 32
            : address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : -1;
        if (max < 0) throw new ArgumentException("only IPv4 and IPv6 addresses are allowed", nameof(address));
        if (bits < 0 || bits > max) throw new ArgumentOutOfRangeException(nameof(bits));
        Address = address;
        Bits = bits;
    }

    public IPAddress Address { get; init; }
    public int Bits { get; init; }

    /// <summary>True for a /32 IPv4 or /128 IPv6 prefix, the only declarations the latest server accepts.</summary>
    public bool IsHostRoute => Bits == (Address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);

    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != Address.AddressFamily) return false;
        byte[] left = Address.GetAddressBytes();
        byte[] right = address.GetAddressBytes();
        int whole = Bits / 8;
        for (int i = 0; i < whole; i++)
            if (left[i] != right[i]) return false;
        int rest = Bits % 8;
        if (rest == 0) return true;
        int mask = 0xFF << (8 - rest);
        return (left[whole] & mask) == (right[whole] & mask);
    }

    public static InnerPrefix Parse(string text) =>
        TryParse(text, out InnerPrefix prefix) ? prefix : throw new FormatException("not an inner prefix: " + text);

    public static bool TryParse(string? text, out InnerPrefix prefix)
    {
        prefix = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        int slash = trimmed.IndexOf('/');
        if (slash < 0) return false;
        if (!IPAddress.TryParse(trimmed.AsSpan(0, slash), out IPAddress? address)) return false;
        if (!int.TryParse(trimmed.AsSpan(slash + 1), out int bits)) return false;
        int max = address.AddressFamily == AddressFamily.InterNetwork ? 32
            : address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : -1;
        if (bits < 0 || bits > max) return false;
        prefix = new InnerPrefix(address, bits);
        return true;
    }

    public override string ToString() => Address + "/" + Bits;
}

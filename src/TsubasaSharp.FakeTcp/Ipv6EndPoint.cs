using System.Globalization;
using System.Net;

namespace TsubasaSharp.FakeTcp;

/// <summary>An IPv6 address and TCP/UDP port pair, textual form [address]:port.</summary>
public readonly record struct Ipv6EndPoint(Ipv6Address Address, ushort Port)
{
    public static Ipv6EndPoint Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length < 5 || text[0] != '[')
            throw new FormatException($"not an IPv6 endpoint (want [address]:port): '{text}'");
        int close = text.IndexOf(']');
        if (close <= 1 || close + 2 >= text.Length || text[close + 1] != ':')
            throw new FormatException($"not an IPv6 endpoint (want [address]:port): '{text}'");
        if (!Ipv6Address.TryParse(text.AsSpan(1, close - 1), out Ipv6Address address))
            throw new FormatException($"not an IPv6 endpoint (want [address]:port): '{text}'");
        if (!ushort.TryParse(text.AsSpan(close + 2), NumberStyles.None, CultureInfo.InvariantCulture, out ushort port))
            throw new FormatException($"not an IPv6 endpoint port: '{text}'");
        return new Ipv6EndPoint(address, port);
    }

    public IPEndPoint ToIPEndPoint() => new(Address.ToIPAddress(), Port);
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"[{Address}]:{Port}");
}

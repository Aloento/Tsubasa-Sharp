using System.Globalization;
using System.Net;

namespace TsubasaSharp.FakeTcp;

/// <summary>An IPv4 address and TCP/UDP port pair.</summary>
public readonly record struct Ipv4EndPoint(Ipv4Address Address, ushort Port)
{
    public static Ipv4EndPoint Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int colon = text.LastIndexOf(':');
        if (colon <= 0 || colon == text.Length - 1)
            throw new FormatException($"not an IPv4 endpoint (want a.b.c.d:port): '{text}'");
        if (!Ipv4Address.TryParse(text.AsSpan(0, colon), out Ipv4Address address))
            throw new FormatException($"not an IPv4 endpoint (want a.b.c.d:port): '{text}'");
        if (!ushort.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort port))
            throw new FormatException($"not an IPv4 endpoint port: '{text}'");
        return new Ipv4EndPoint(address, port);
    }

    public IPEndPoint ToIPEndPoint() => new(Address.ToIPAddress(), Port);
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Address}:{Port}");
}


namespace TsubasaSharp.Socks5;

/// <summary>
/// The destination of a SOCKS5 CONNECT request.
/// <paramref name="AddressType"/> is 1 for IPv4, 3 for a domain name, or 4 for IPv6.
/// <paramref name="Host"/> is canonical for IP address types and the original UTF-8 domain string otherwise.
/// </summary>
public sealed record Socks5Target(byte AddressType, string Host, int Port);

/// <summary>
/// Opens the outbound connection for a CONNECT request. Domain resolution is the connector's responsibility;
/// the SOCKS5 server never resolves <see cref="Socks5Target.Host"/>.
/// </summary>
/// <remarks>
/// The server owns and disposes the returned connection. A connector must honor the cancellation token, return a
/// separate connected bidirectional stream per call (or throw), and report connection setup failures as exceptions.
/// </remarks>
public delegate ValueTask<ISocks5Connection> Socks5Connector(Socks5Target target, CancellationToken ct);

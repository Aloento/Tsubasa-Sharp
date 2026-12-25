using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// The local proxy listener address written into the operating system's manual proxy settings.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SystemProxyEndpoint
{
    [JsonConstructor]
    public SystemProxyEndpoint(string host, int port)
    {
        Host = ValidateHost(host);
        Port = ValidatePort(port);
    }

    /// <summary>Bare host name or IP address (IPv6 literals are written without brackets).</summary>
    public string Host { get; }

    /// <summary>TCP port in the range 1..65535.</summary>
    public int Port { get; }

    /// <summary>Creates an endpoint for <c>127.0.0.1</c> and the supplied port.</summary>
    public static SystemProxyEndpoint Loopback(int port) => new("127.0.0.1", port);

    /// <summary>Formats the endpoint as <c>host:port</c>, bracketing IPv6 literals.</summary>
    public override string ToString() =>
        Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    private static string ValidateHost(string host)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (host.Length > 253)
        {
            throw new ArgumentException("The proxy host must not exceed 253 characters.", nameof(host));
        }

        foreach (var character in host)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                throw new ArgumentException("The proxy host must not contain whitespace or control characters.", nameof(host));
            }

            if (character is '/' or '\\' or '@' or '?' or '#' or '[' or ']' or ';' or ',')
            {
                throw new ArgumentException("The proxy host must be a bare host name or IP address.", nameof(host));
            }
        }

        if (host.Contains(':', StringComparison.Ordinal) &&
            (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6))
        {
            throw new ArgumentException(
                "The proxy host must not contain a port. IPv6 addresses must be written without brackets.",
                nameof(host));
        }

        return host;
    }

    private static int ValidatePort(int port)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "The proxy port must be between 1 and 65535.");
        }

        return port;
    }
}

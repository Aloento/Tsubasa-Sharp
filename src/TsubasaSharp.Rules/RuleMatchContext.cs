using System.Net;

namespace TsubasaSharp.Rules;

/// <summary>
/// One flow to evaluate. Only facts the caller already knows belong here; the engine never performs DNS
/// resolution. Fields are normalized by the engine when a match runs (domain: trimmed, trailing dots removed,
/// lower-cased; process name: trimmed and lower-cased; IP: IPv4-mapped IPv6 unwrapped and scope ids stripped).
/// </summary>
public sealed record RuleMatchContext
{
    public RuleMatchContext(string? Domain = null, IPAddress? IpAddress = null, int? Port = null, string? ProcessName = null, bool IpWasResolved = false)
    {
        if (Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(Port), Port, "Port must be in 1..65535 when present.");
        }

        this.Domain = Domain;
        this.IpAddress = IpAddress;
        this.Port = Port;
        this.ProcessName = ProcessName;
        this.IpWasResolved = IpWasResolved;
    }

    public string? Domain { get; init; }

    public IPAddress? IpAddress { get; init; }

    /// <summary>Destination port, 1..65535 when known.</summary>
    public int? Port { get; init; }

    public string? ProcessName { get; init; }

    /// <summary>
    /// True when <see cref="IpAddress"/> came from resolving <see cref="Domain"/> (for example a connection
    /// attempt after name resolution). False when the address was supplied without resolution.
    /// </summary>
    public bool IpWasResolved { get; init; }

    /// <summary>
    /// Describes which materials are usable. Whitespace-only domain/process names and a blank address do not
    /// count as known. IpResolved implies IpAddress.
    /// </summary>
    public MatchContextFlags KnownFields
    {
        get
        {
            MatchContextFlags flags = MatchContextFlags.None;
            if (!string.IsNullOrWhiteSpace(Domain))
            {
                flags |= MatchContextFlags.Domain;
            }

            if (IpAddress is not null)
            {
                flags |= MatchContextFlags.IpAddress;
                if (IpWasResolved)
                {
                    flags |= MatchContextFlags.IpResolved;
                }
            }

            if (Port is not null)
            {
                flags |= MatchContextFlags.Port;
            }

            if (!string.IsNullOrWhiteSpace(ProcessName))
            {
                flags |= MatchContextFlags.ProcessName;
            }

            return flags;
        }
    }

    public static RuleMatchContext FromDomain(string domain, int? port = null, string? processName = null) =>
        new(domain, null, port, processName, IpWasResolved: false);

    public static RuleMatchContext FromIp(IPAddress ipAddress, int? port = null, string? processName = null, string? domain = null) =>
        new(domain, ipAddress, port, processName, IpWasResolved: false);

    /// <summary>Returns a copy with the resolved address attached and <see cref="IpWasResolved"/> set.</summary>
    public RuleMatchContext WithResolvedIp(IPAddress ipAddress)
    {
        ArgumentNullException.ThrowIfNull(ipAddress);
        return this with { IpAddress = ipAddress, IpWasResolved = true };
    }
}

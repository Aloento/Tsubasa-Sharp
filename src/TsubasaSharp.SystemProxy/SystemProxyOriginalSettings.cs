using System.Text.Json.Serialization;

namespace TsubasaSharp.SystemProxy;

/// <summary>Registry value kinds that the Windows backend can capture and restore faithfully.</summary>
public enum WindowsRegistryValueKind
{
    String,
    ExpandString,
    DWord,
}

/// <summary>
/// A captured Windows registry value. The kind and payload are kept separately so an original value is
/// restored with the same registry type it had before applying the proxy.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WindowsRegistryValue
{
    [JsonConstructor]
    public WindowsRegistryValue(WindowsRegistryValueKind kind, string? stringValue = null, int? dwordValue = null)
    {
        switch (kind)
        {
            case WindowsRegistryValueKind.DWord when stringValue is null && dwordValue is not null:
                break;
            case WindowsRegistryValueKind.String or WindowsRegistryValueKind.ExpandString
                when stringValue is not null && dwordValue is null:
                break;
            default:
                throw new ArgumentException(
                    "A registry value must carry exactly one payload that matches its kind.",
                    nameof(kind));
        }

        Kind = kind;
        StringValue = stringValue;
        DWordValue = dwordValue;
    }

    public WindowsRegistryValueKind Kind { get; }

    public string? StringValue { get; }

    public int? DWordValue { get; }

    public static WindowsRegistryValue FromString(string value, bool expandable = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(
            expandable ? WindowsRegistryValueKind.ExpandString : WindowsRegistryValueKind.String,
            stringValue: value);
    }

    public static WindowsRegistryValue FromDWord(int value) =>
        new(WindowsRegistryValueKind.DWord, dwordValue: value);
}

/// <summary>The four Internet Settings values the Windows backend manages. A null property means the value is absent.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WindowsProxySettings
{
    public WindowsRegistryValue? ProxyEnable { get; init; }

    public WindowsRegistryValue? ProxyServer { get; init; }

    public WindowsRegistryValue? ProxyOverride { get; init; }

    public WindowsRegistryValue? AutoConfigUrl { get; init; }
}

/// <summary>Host and port of one GNOME proxy protocol schema.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinuxProxyProtocolSettings
{
    public required string Host { get; init; }

    public required int Port { get; init; }
}

/// <summary>Captured <c>org.gnome.system.proxy</c> settings. Port 0 means "not configured" in GNOME.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinuxProxySettings
{
    public required string Mode { get; init; }

    public required string[] IgnoreHosts { get; init; }

    public required LinuxProxyProtocolSettings Http { get; init; }

    public required LinuxProxyProtocolSettings Https { get; init; }

    public required LinuxProxyProtocolSettings Socks { get; init; }
}

/// <summary>One manually configured macOS proxy (web, secure web, or SOCKS firewall).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MacOsProxyEndpointSettings
{
    public required bool Enabled { get; init; }

    public required string Server { get; init; }

    public required int Port { get; init; }
}

/// <summary>Captured macOS automatic proxy configuration for one service.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MacOsAutoProxySettings
{
    public required bool Enabled { get; init; }

    public required string Url { get; init; }
}

/// <summary>Everything the macOS backend captures and restores for one enabled network service.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MacOsServiceProxySettings
{
    public required string ServiceName { get; init; }

    public required MacOsProxyEndpointSettings Web { get; init; }

    public required MacOsProxyEndpointSettings SecureWeb { get; init; }

    public required MacOsProxyEndpointSettings Socks { get; init; }

    public required MacOsAutoProxySettings AutoProxy { get; init; }

    public required string[] BypassDomains { get; init; }
}

/// <summary>Captured macOS proxy settings for every enabled network service at apply time.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MacOsProxySettings
{
    public required MacOsServiceProxySettings[] Services { get; init; }
}

/// <summary>
/// The platform-tagged original settings stored in the restore ledger. Exactly one section is populated,
/// matching the backend that produced the ledger.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SystemProxyOriginalSettings
{
    public WindowsProxySettings? Windows { get; init; }

    public LinuxProxySettings? Linux { get; init; }

    public MacOsProxySettings? MacOs { get; init; }
}

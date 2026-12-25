using System.Text.Json.Serialization;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// The restore information written before the OS settings are touched: the captured original settings,
/// the endpoint applied by this app, the backend that owns them, and the apply timestamp.
/// </summary>
public sealed record SystemProxyLedger
{
    public required string BackendName { get; init; }

    public required SystemProxyEndpoint Endpoint { get; init; }

    public required SystemProxyOriginalSettings Original { get; init; }

    public required DateTimeOffset AppliedAtUtc { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SystemProxyLedgerDocument
{
    public required string Schema { get; init; }

    public required int Version { get; init; }

    public required string BackendName { get; init; }

    public required SystemProxyEndpoint Endpoint { get; init; }

    public required SystemProxyOriginalSettings Original { get; init; }

    public required DateTimeOffset AppliedAtUtc { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SystemProxyLedgerDocument))]
internal sealed partial class SystemProxyJsonContext : JsonSerializerContext;

/// <summary>Validation of ledger structure and platform sections; violations surface as <see cref="SystemProxyErrorCode.LedgerCorrupt"/>.</summary>
internal static class SystemProxyLedgerValidation
{
    public static SystemProxyException Corrupt(string detail, Exception? innerException = null) =>
        new(SystemProxyErrorCode.LedgerCorrupt, "The restore ledger is corrupt: " + detail, innerException);

    public static void Validate(SystemProxyLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        if (string.IsNullOrWhiteSpace(ledger.BackendName))
        {
            throw Corrupt("backendName must be a non-empty string.");
        }

        if (ledger.BackendName.Length > 128)
        {
            throw Corrupt("backendName must not exceed 128 characters.");
        }

        if (ledger.Endpoint is null)
        {
            throw Corrupt("endpoint is missing.");
        }

        if (ledger.Original is null)
        {
            throw Corrupt("original is missing.");
        }

        var windows = ledger.Original.Windows;
        var linux = ledger.Original.Linux;
        var macOs = ledger.Original.MacOs;
        var sectionCount = (windows is null ? 0 : 1) + (linux is null ? 0 : 1) + (macOs is null ? 0 : 1);
        if (sectionCount != 1)
        {
            throw Corrupt("original must contain exactly one platform section.");
        }

        switch (ledger.BackendName)
        {
            case WindowsSystemProxyBackend.BackendName when windows is not null:
            case GsettingsSystemProxyBackend.BackendName when linux is not null:
            case MacOsSystemProxyBackend.BackendName when macOs is not null:
                break;
            case WindowsSystemProxyBackend.BackendName:
            case GsettingsSystemProxyBackend.BackendName:
            case MacOsSystemProxyBackend.BackendName:
                throw Corrupt($"original does not contain the section for backend '{ledger.BackendName}'.");
            default:
                break;
        }

        if (windows is not null)
        {
            ValidateWindows(windows);
        }

        if (linux is not null)
        {
            ValidateLinux(linux);
        }

        if (macOs is not null)
        {
            ValidateMacOs(macOs);
        }
    }

    public static WindowsProxySettings RequireWindows(SystemProxyOriginalSettings original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.Windows is null || original.Linux is not null || original.MacOs is not null)
        {
            throw Corrupt("original does not contain exactly one 'windows' section.");
        }

        ValidateWindows(original.Windows);
        return original.Windows;
    }

    public static LinuxProxySettings RequireLinux(SystemProxyOriginalSettings original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.Linux is null || original.Windows is not null || original.MacOs is not null)
        {
            throw Corrupt("original does not contain exactly one 'linux' section.");
        }

        ValidateLinux(original.Linux);
        return original.Linux;
    }

    public static MacOsProxySettings RequireMacOs(SystemProxyOriginalSettings original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.MacOs is null || original.Windows is not null || original.Linux is not null)
        {
            throw Corrupt("original does not contain exactly one 'macOs' section.");
        }

        ValidateMacOs(original.MacOs);
        return original.MacOs;
    }

    public static void ValidateWindows(WindowsProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // WindowsRegistryValue enforces its own kind/payload invariant at construction, so a value that
        // cannot be represented cannot reach this point.
    }

    public static void ValidateLinux(LinuxProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Mode is null)
        {
            throw Corrupt("linux.mode is missing.");
        }

        if (settings.IgnoreHosts is null || settings.IgnoreHosts.Any(static host => host is null))
        {
            throw Corrupt("linux.ignoreHosts must be an array of strings.");
        }

        ValidateLinuxProtocol(settings.Http, "http");
        ValidateLinuxProtocol(settings.Https, "https");
        ValidateLinuxProtocol(settings.Socks, "socks");
    }

    private static void ValidateLinuxProtocol(LinuxProxyProtocolSettings? protocol, string name)
    {
        if (protocol is null)
        {
            throw Corrupt($"linux.{name} is missing.");
        }

        if (protocol.Host is null)
        {
            throw Corrupt($"linux.{name}.host is missing.");
        }

        if (protocol.Port is < 0 or > 65535)
        {
            throw Corrupt($"linux.{name}.port must be between 0 and 65535.");
        }
    }

    public static void ValidateMacOs(MacOsProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Services is null || settings.Services.Length == 0)
        {
            throw Corrupt("macOs.services must contain at least one service.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in settings.Services)
        {
            if (service is null)
            {
                throw Corrupt("macOs.services must not contain null entries.");
            }

            if (string.IsNullOrWhiteSpace(service.ServiceName))
            {
                throw Corrupt("macOs.services[].serviceName must be a non-empty string.");
            }

            if (!names.Add(service.ServiceName))
            {
                throw Corrupt($"macOs.services contains the duplicate service '{service.ServiceName}'.");
            }

            ValidateMacOsProxy(service.Web, "web", service.ServiceName);
            ValidateMacOsProxy(service.SecureWeb, "secureWeb", service.ServiceName);
            ValidateMacOsProxy(service.Socks, "socks", service.ServiceName);

            if (service.AutoProxy is null)
            {
                throw Corrupt($"macOs.services[{service.ServiceName}].autoProxy is missing.");
            }

            if (service.AutoProxy.Url is null)
            {
                throw Corrupt($"macOs.services[{service.ServiceName}].autoProxy.url is missing.");
            }

            if (service.BypassDomains is null || service.BypassDomains.Any(static domain => domain is null))
            {
                throw Corrupt($"macOs.services[{service.ServiceName}].bypassDomains must be an array of strings.");
            }
        }
    }

    private static void ValidateMacOsProxy(MacOsProxyEndpointSettings? proxy, string name, string serviceName)
    {
        if (proxy is null)
        {
            throw Corrupt($"macOs.services[{serviceName}].{name} is missing.");
        }

        if (proxy.Server is null)
        {
            throw Corrupt($"macOs.services[{serviceName}].{name}.server is missing.");
        }

        if (proxy.Port is < 0 or > 65535)
        {
            throw Corrupt($"macOs.services[{serviceName}].{name}.port must be between 0 and 65535.");
        }
    }
}

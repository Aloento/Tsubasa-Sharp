using System.Globalization;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Linux backend for GNOME's GSettings proxy schemas. Apply sets the HTTP, HTTPS and SOCKS host/port,
/// replaces ignore-hosts, and finally switches mode to 'manual'. Restore writes back the captured mode,
/// hosts, ports and ignore-hosts. The GNOME proxy mode is global to the user session; no other keys
/// (autoconfig-url, use-same-proxy, authentication, ftp) are modified.
/// </summary>
public sealed class GsettingsSystemProxyBackend : ISystemProxyBackend
{
    public const string BackendName = "linux-gsettings";
    public const string GsettingsExecutable = "gsettings";

    private const string ProxySchema = "org.gnome.system.proxy";

    private static readonly string[] DefaultIgnoreHostsArray =
    [
        "localhost", "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "::1", "fc00::/7", "fe80::/10",
    ];

    /// <summary>ignore-hosts written while the proxy is active: loopback, private IPv4/IPv6 ranges and link-local IPv6.</summary>
    public static IReadOnlyList<string> DefaultIgnoreHosts { get; } = Array.AsReadOnly(DefaultIgnoreHostsArray);

    private readonly IProcessRunner _runner;

    /// <summary>
    /// Creates the backend and probes the GNOME proxy schema by running
    /// <c>gsettings get org.gnome.system.proxy mode</c>. Any failure (tool missing, no D-Bus session on a
    /// headless host, schema unavailable) leaves <see cref="IsSupported"/> false instead of throwing.
    /// Pass a fake runner in tests; no real command is needed there.
    /// </summary>
    public GsettingsSystemProxyBackend(IProcessRunner? processRunner = null)
    {
        _runner = processRunner ?? new ProcessRunner();
        IsSupported = Probe();
    }

    public string Name => BackendName;

    public bool IsSupported { get; }

    public SystemProxyRole SupportedRoles => IsSupported ? SystemProxyRole.All : SystemProxyRole.None;

    public SystemProxyOriginalSettings CaptureOriginal()
    {
        RequireSupported();
        try
        {
            var mode = GsettingsGVariant.ParseString(RunGet(ProxySchema, "mode").StandardOutput);
            var ignoreHosts = GsettingsGVariant.ParseStringArray(RunGet(ProxySchema, "ignore-hosts").StandardOutput);
            var http = CaptureProtocol("http");
            var https = CaptureProtocol("https");
            var socks = CaptureProtocol("socks");
            return new SystemProxyOriginalSettings
            {
                Linux = new LinuxProxySettings
                {
                    Mode = mode,
                    IgnoreHosts = ignoreHosts,
                    Http = http,
                    Https = https,
                    Socks = socks,
                },
            };
        }
        catch (SystemProxyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.SettingsUnavailable,
                $"Failed to read the GNOME system proxy settings: {ex.Message}",
                ex);
        }
    }

    public SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        RequireSupported();
        var original = SystemProxyLedgerValidation.RequireLinux(ledger.Original);
        var current = CaptureOriginal().Linux!;
        if (SystemProxySettingsComparer.LinuxEquals(current, CreateAppliedSettings(ledger.Endpoint)))
        {
            return SystemProxySettingsMatch.Applied;
        }

        return SystemProxySettingsComparer.LinuxEquals(current, original)
            ? SystemProxySettingsMatch.Original
            : SystemProxySettingsMatch.Modified;
    }

    public void Apply(SystemProxyEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        RequireSupported();
        try
        {
            var applied = CreateAppliedSettings(endpoint);
            SetProtocol(applied.Http, "http", SystemProxyErrorCode.ApplyFailed);
            SetProtocol(applied.Https, "https", SystemProxyErrorCode.ApplyFailed);
            SetProtocol(applied.Socks, "socks", SystemProxyErrorCode.ApplyFailed);
            SetIgnoreHosts(applied.IgnoreHosts, SystemProxyErrorCode.ApplyFailed);
            SetMode(applied.Mode, SystemProxyErrorCode.ApplyFailed);
        }
        catch (SystemProxyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.ApplyFailed,
                $"Failed to apply the GNOME system proxy settings: {ex.Message}",
                ex);
        }
    }

    public void Restore(SystemProxyOriginalSettings original)
    {
        ArgumentNullException.ThrowIfNull(original);
        RequireSupported();
        var linux = SystemProxyLedgerValidation.RequireLinux(original);
        try
        {
            SetProtocol(linux.Http, "http", SystemProxyErrorCode.RestoreFailed);
            SetProtocol(linux.Https, "https", SystemProxyErrorCode.RestoreFailed);
            SetProtocol(linux.Socks, "socks", SystemProxyErrorCode.RestoreFailed);
            SetIgnoreHosts(linux.IgnoreHosts, SystemProxyErrorCode.RestoreFailed);
            SetMode(linux.Mode, SystemProxyErrorCode.RestoreFailed);
        }
        catch (SystemProxyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.RestoreFailed,
                $"Failed to restore the GNOME system proxy settings: {ex.Message}",
                ex);
        }
    }

    private void RequireSupported()
    {
        if (!IsSupported)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.Unsupported,
                "GNOME gsettings is not available in this environment; the system proxy cannot be managed.");
        }
    }

    private bool Probe()
    {
        try
        {
            return _runner.Run(GsettingsExecutable, ["get", ProxySchema, "mode"]).ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static LinuxProxySettings CreateAppliedSettings(SystemProxyEndpoint endpoint) => new()
    {
        Mode = "manual",
        IgnoreHosts = DefaultIgnoreHostsArray,
        Http = new LinuxProxyProtocolSettings { Host = endpoint.Host, Port = endpoint.Port },
        Https = new LinuxProxyProtocolSettings { Host = endpoint.Host, Port = endpoint.Port },
        Socks = new LinuxProxyProtocolSettings { Host = endpoint.Host, Port = endpoint.Port },
    };

    private LinuxProxyProtocolSettings CaptureProtocol(string protocol)
    {
        var schema = ProxySchema + "." + protocol;
        var host = GsettingsGVariant.ParseString(RunGet(schema, "host").StandardOutput);
        var port = GsettingsGVariant.ParsePort(RunGet(schema, "port").StandardOutput);
        return new LinuxProxyProtocolSettings { Host = host, Port = port };
    }

    private ProcessResult RunGet(string schema, string key) =>
        RunGsettings(SystemProxyErrorCode.SettingsUnavailable, "get", schema, key);

    private ProcessResult RunGsettings(SystemProxyErrorCode failureCode, params string[] arguments)
    {
        ProcessResult result;
        try
        {
            result = _runner.Run(GsettingsExecutable, arguments);
        }
        catch (Exception ex) when (ex is not SystemProxyException)
        {
            throw new SystemProxyException(
                failureCode,
                $"gsettings {FormatCommand(arguments)} failed: {ex.Message}",
                ex);
        }

        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new SystemProxyException(
                failureCode,
                $"gsettings {FormatCommand(arguments)} failed with exit code {result.ExitCode}: {detail}");
        }

        return result;
    }

    private void SetProtocol(LinuxProxyProtocolSettings settings, string protocol, SystemProxyErrorCode failureCode)
    {
        var schema = ProxySchema + "." + protocol;
        RunGsettings(failureCode, "set", schema, "host", GsettingsGVariant.FormatString(settings.Host));
        RunGsettings(
            failureCode,
            "set",
            schema,
            "port",
            settings.Port.ToString(CultureInfo.InvariantCulture));
    }

    private void SetIgnoreHosts(string[] hosts, SystemProxyErrorCode failureCode) =>
        RunGsettings(failureCode, "set", ProxySchema, "ignore-hosts", GsettingsGVariant.FormatStringArray(hosts));

    private void SetMode(string mode, SystemProxyErrorCode failureCode) =>
        RunGsettings(failureCode, "set", ProxySchema, "mode", GsettingsGVariant.FormatString(mode));

    private static string FormatCommand(string[] arguments) => string.Join(' ', arguments);
}

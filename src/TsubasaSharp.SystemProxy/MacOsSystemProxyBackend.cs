using System.Globalization;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// macOS backend driving <c>networksetup</c>. The proxy state is captured for every enabled network
/// service (web, secure web, SOCKS firewall, automatic proxy configuration and bypass domains), written
/// to all enabled services on apply, and restored per captured service. Automatic proxy discovery (WPAD)
/// and per-service exceptions outside the captured values are not managed.
/// </summary>
public sealed class MacOsSystemProxyBackend : ISystemProxyBackend
{
    public const string BackendName = "macos-networksetup";
    public const string NetworkSetupExecutable = "networksetup";

    private static readonly string[] DefaultBypassDomainsArray =
    [
        "localhost", "127.0.0.1", "::1", "*.local", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16",
    ];

    /// <summary>Bypass domains written while the proxy is active.</summary>
    public static IReadOnlyList<string> DefaultBypassDomains { get; } = Array.AsReadOnly(DefaultBypassDomainsArray);

    private readonly IProcessRunner _runner;

    /// <summary>
    /// Creates the backend and probes <c>networksetup -listallnetworkservices</c>. If the tool is missing
    /// or exits non-zero, <see cref="IsSupported"/> is false instead of throwing. Pass a fake runner in tests.
    /// </summary>
    public MacOsSystemProxyBackend(IProcessRunner? processRunner = null)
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
            var services = ListEnabledServices(SystemProxyErrorCode.SettingsUnavailable);
            if (services.Length == 0)
            {
                throw new SystemProxyException(
                    SystemProxyErrorCode.SettingsUnavailable,
                    "networksetup reported no enabled network services.");
            }

            var captures = new List<MacOsServiceProxySettings>(services.Length);
            foreach (var service in services)
            {
                captures.Add(CaptureService(service));
            }

            return new SystemProxyOriginalSettings
            {
                MacOs = new MacOsProxySettings { Services = captures.ToArray() },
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
                $"Failed to read the macOS system proxy settings: {ex.Message}",
                ex);
        }
    }

    public SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        RequireSupported();
        var original = SystemProxyLedgerValidation.RequireMacOs(ledger.Original);
        var current = CaptureOriginal().MacOs!;
        if (MatchesApplied(current, original, ledger.Endpoint))
        {
            return SystemProxySettingsMatch.Applied;
        }

        return SystemProxySettingsComparer.MacOsEquals(current, original)
            ? SystemProxySettingsMatch.Original
            : SystemProxySettingsMatch.Modified;
    }

    public void Apply(SystemProxyEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        RequireSupported();
        try
        {
            var services = ListEnabledServices(SystemProxyErrorCode.ApplyFailed);
            if (services.Length == 0)
            {
                throw new SystemProxyException(
                    SystemProxyErrorCode.ApplyFailed,
                    "networksetup reported no enabled network services.");
            }

            var port = endpoint.Port.ToString(CultureInfo.InvariantCulture);
            foreach (var service in services)
            {
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"disable automatic proxy configuration for '{service}'",
                    "-setautoproxystate",
                    service,
                    "off");
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"set the web proxy for '{service}'",
                    "-setwebproxy",
                    service,
                    endpoint.Host,
                    port);
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"set the secure web proxy for '{service}'",
                    "-setsecurewebproxy",
                    service,
                    endpoint.Host,
                    port);
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"set the SOCKS firewall proxy for '{service}'",
                    "-setsocksfirewallproxy",
                    service,
                    endpoint.Host,
                    port);
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"enable the web proxy for '{service}'",
                    "-setwebproxystate",
                    service,
                    "on");
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"enable the secure web proxy for '{service}'",
                    "-setsecurewebproxystate",
                    service,
                    "on");
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"enable the SOCKS firewall proxy for '{service}'",
                    "-setsocksfirewallproxystate",
                    service,
                    "on");

                var bypassArguments = new List<string> { "-setproxybypassdomains", service };
                bypassArguments.AddRange(DefaultBypassDomainsArray);
                RunRequired(
                    SystemProxyErrorCode.ApplyFailed,
                    $"set the bypass domains for '{service}'",
                    bypassArguments.ToArray());
            }
        }
        catch (SystemProxyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.ApplyFailed,
                $"Failed to apply the macOS system proxy settings: {ex.Message}",
                ex);
        }
    }

    public void Restore(SystemProxyOriginalSettings original)
    {
        ArgumentNullException.ThrowIfNull(original);
        RequireSupported();
        var macOs = SystemProxyLedgerValidation.RequireMacOs(original);
        try
        {
            foreach (var service in macOs.Services)
            {
                RestoreProxy(
                    service.ServiceName,
                    service.Web,
                    "web",
                    "-setwebproxy",
                    "-setwebproxystate");
                RestoreProxy(
                    service.ServiceName,
                    service.SecureWeb,
                    "secure web",
                    "-setsecurewebproxy",
                    "-setsecurewebproxystate");
                RestoreProxy(
                    service.ServiceName,
                    service.Socks,
                    "SOCKS firewall",
                    "-setsocksfirewallproxy",
                    "-setsocksfirewallproxystate");
                RestoreBypassDomains(service);
                RestoreAutoProxy(service);
            }
        }
        catch (SystemProxyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.RestoreFailed,
                $"Failed to restore the macOS system proxy settings: {ex.Message}",
                ex);
        }
    }

    private void RequireSupported()
    {
        if (!IsSupported)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.Unsupported,
                "networksetup is not available in this environment; the system proxy cannot be managed.");
        }
    }

    private bool Probe()
    {
        try
        {
            return _runner.Run(NetworkSetupExecutable, ["-listallnetworkservices"]).ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string[] ListEnabledServices(SystemProxyErrorCode failureCode)
    {
        var result = RunRequired(failureCode, "list all network services", "-listallnetworkservices");
        var services = NetworkSetupOutput.ParseEnabledServices(result.StandardOutput);
        if (services.Length == 0)
        {
            throw new SystemProxyException(
                failureCode,
                "networksetup reported no enabled network services.");
        }

        return services;
    }

    private MacOsServiceProxySettings CaptureService(string service)
    {
        var web = NetworkSetupOutput.ParseProxy(
            RunRequired(
                SystemProxyErrorCode.SettingsUnavailable,
                $"read the web proxy for '{service}'",
                "-getwebproxy",
                service).StandardOutput);
        var secureWeb = NetworkSetupOutput.ParseProxy(
            RunRequired(
                SystemProxyErrorCode.SettingsUnavailable,
                $"read the secure web proxy for '{service}'",
                "-getsecurewebproxy",
                service).StandardOutput);
        var socks = NetworkSetupOutput.ParseProxy(
            RunRequired(
                SystemProxyErrorCode.SettingsUnavailable,
                $"read the SOCKS firewall proxy for '{service}'",
                "-getsocksfirewallproxy",
                service).StandardOutput);
        var autoProxy = NetworkSetupOutput.ParseAutoProxy(
            RunRequired(
                SystemProxyErrorCode.SettingsUnavailable,
                $"read the automatic proxy configuration for '{service}'",
                "-getautoproxyurl",
                service).StandardOutput);
        var bypassDomains = NetworkSetupOutput.ParseBypassDomains(
            RunRequired(
                SystemProxyErrorCode.SettingsUnavailable,
                $"read the bypass domains for '{service}'",
                "-getproxybypassdomains",
                service).StandardOutput);

        return new MacOsServiceProxySettings
        {
            ServiceName = service,
            Web = web,
            SecureWeb = secureWeb,
            Socks = socks,
            AutoProxy = autoProxy,
            BypassDomains = bypassDomains,
        };
    }

    private ProcessResult RunRequired(SystemProxyErrorCode failureCode, string action, params string[] arguments)
    {
        ProcessResult result;
        try
        {
            result = _runner.Run(NetworkSetupExecutable, arguments);
        }
        catch (Exception ex) when (ex is not SystemProxyException)
        {
            throw new SystemProxyException(
                failureCode,
                $"networksetup could not {action}: {ex.Message}",
                ex);
        }

        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new SystemProxyException(
                failureCode,
                $"networksetup could not {action} (exit code {result.ExitCode}): {detail}");
        }

        return result;
    }

    private void RestoreProxy(
        string service,
        MacOsProxyEndpointSettings proxy,
        string label,
        string setCommand,
        string stateCommand)
    {
        if (proxy.Server.Length > 0)
        {
            RunRequired(
                SystemProxyErrorCode.RestoreFailed,
                $"restore the {label} proxy for '{service}'",
                setCommand,
                service,
                proxy.Server,
                proxy.Port.ToString(CultureInfo.InvariantCulture));
        }

        // networksetup cannot store a server without turning a proxy on first, so a captured empty server
        // can only be restored by putting the on/off state back. The same holds when the server is non-empty:
        // the set command turns the proxy on, so the state is always re-applied afterwards.
        RunRequired(
            SystemProxyErrorCode.RestoreFailed,
            $"restore the {label} proxy state for '{service}'",
            stateCommand,
            service,
            proxy.Enabled ? "on" : "off");
    }

    private void RestoreAutoProxy(MacOsServiceProxySettings service)
    {
        if (service.AutoProxy.Url.Length > 0)
        {
            RunRequired(
                SystemProxyErrorCode.RestoreFailed,
                $"restore the automatic proxy URL for '{service.ServiceName}'",
                "-setautoproxyurl",
                service.ServiceName,
                service.AutoProxy.Url);
        }

        RunRequired(
            SystemProxyErrorCode.RestoreFailed,
            $"restore the automatic proxy state for '{service.ServiceName}'",
            "-setautoproxystate",
            service.ServiceName,
            service.AutoProxy.Enabled ? "on" : "off");
    }

    private void RestoreBypassDomains(MacOsServiceProxySettings service)
    {
        var arguments = new List<string> { "-setproxybypassdomains", service.ServiceName };
        if (service.BypassDomains.Length == 0)
        {
            arguments.Add("Empty");
        }
        else
        {
            arguments.AddRange(service.BypassDomains);
        }

        RunRequired(
            SystemProxyErrorCode.RestoreFailed,
            $"restore the bypass domains for '{service.ServiceName}'",
            arguments.ToArray());
    }

    private static bool MatchesApplied(
        MacOsProxySettings current,
        MacOsProxySettings original,
        SystemProxyEndpoint endpoint)
    {
        if (current.Services.Length != original.Services.Length)
        {
            return false;
        }

        var originalByName = new Dictionary<string, MacOsServiceProxySettings>(StringComparer.Ordinal);
        foreach (var service in original.Services)
        {
            originalByName[service.ServiceName] = service;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in current.Services)
        {
            if (!seen.Add(service.ServiceName) || !originalByName.ContainsKey(service.ServiceName))
            {
                return false;
            }

            if (!IsAppliedProxy(service.Web, endpoint) ||
                !IsAppliedProxy(service.SecureWeb, endpoint) ||
                !IsAppliedProxy(service.Socks, endpoint) ||
                service.AutoProxy.Enabled ||
                !service.BypassDomains.AsSpan().SequenceEqual(DefaultBypassDomainsArray))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAppliedProxy(MacOsProxyEndpointSettings proxy, SystemProxyEndpoint endpoint) =>
        proxy.Enabled &&
        proxy.Port == endpoint.Port &&
        string.Equals(proxy.Server, endpoint.Host, StringComparison.OrdinalIgnoreCase);
}

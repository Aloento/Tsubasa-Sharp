namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Windows backend working on the current user's Internet Settings registry key.
/// Apply enables the per-user manual HTTP proxy for HTTP and HTTPS with per-protocol
/// <c>http=host:port;https=host:port</c> entries (HTTPS goes through an HTTP CONNECT tunnel), replaces
/// the bypass list, and removes AutoConfigURL so a PAC script cannot override the manual proxy.
/// WinINet only supports SOCKS4 without SOCKS4a and cannot speak SOCKS5, so the backend deliberately
/// does not write <c>socks=</c> and reports only <see cref="SystemProxyRole.Http"/> |
/// <see cref="SystemProxyRole.Https"/>; AutoDetect (WPAD) is not managed. Restore writes back the
/// captured values with their original registry kinds (or deletes values that were absent).
/// </summary>
public sealed class WindowsSystemProxyBackend : ISystemProxyBackend
{
    public const string BackendName = "windows-registry";

    /// <summary>Per-user registry key, relative to HKCU.</summary>
    public const string RegistrySubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    public const string ProxyEnableValueName = "ProxyEnable";
    public const string ProxyServerValueName = "ProxyServer";
    public const string ProxyOverrideValueName = "ProxyOverride";
    public const string AutoConfigUrlValueName = "AutoConfigURL";

    /// <summary>
    /// Bypass list written while the proxy is active. Windows ProxyOverride has no range syntax, so the
    /// private 172.16.0.0/12 block is enumerated as 172.16.* through 172.31.*; &lt;local&gt; bypasses
    /// plain host names without a dot.
    /// </summary>
    public const string DefaultBypassList =
        "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;" +
        "172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

    private readonly IWindowsRegistry? _registry;
    private readonly IWinInetNotifier? _notifier;

    /// <summary>
    /// Creates the backend. With no arguments on Windows it uses the real HKCU registry and the real WinINet
    /// notifier. Supplying an <paramref name="registry"/> uses it instead; when no notifier is supplied with
    /// an injected registry, notifications are a no-op so tests never call into WinINet. A notifier without
    /// any registry (on a non-Windows OS) leaves the backend unsupported.
    /// </summary>
    public WindowsSystemProxyBackend(IWindowsRegistry? registry = null, IWinInetNotifier? notifier = null)
    {
        var registryToUse = registry;
        var notifierToUse = notifier;
        if (registryToUse is null && OperatingSystem.IsWindows())
        {
            registryToUse = new WindowsRegistry();
            notifierToUse ??= new WinInetNotifier();
        }

        if (registryToUse is not null)
        {
            notifierToUse ??= NullWinInetNotifier.Instance;
        }

        _registry = registryToUse;
        _notifier = notifierToUse;
        IsSupported = registryToUse is not null;
    }

    public string Name => BackendName;

    public bool IsSupported { get; }

    /// <summary>WinINet can use the HTTP proxy for HTTP and HTTPS (CONNECT); it cannot drive a SOCKS5 listener.</summary>
    public SystemProxyRole SupportedRoles => IsSupported ? SystemProxyRole.Http | SystemProxyRole.Https : SystemProxyRole.None;

    public SystemProxyOriginalSettings CaptureOriginal()
    {
        var registry = RequireRegistry();
        try
        {
            var settings = new WindowsProxySettings
            {
                ProxyEnable = registry.GetValue(ProxyEnableValueName),
                ProxyServer = registry.GetValue(ProxyServerValueName),
                ProxyOverride = registry.GetValue(ProxyOverrideValueName),
                AutoConfigUrl = registry.GetValue(AutoConfigUrlValueName),
            };
            return new SystemProxyOriginalSettings { Windows = settings };
        }
        catch (Exception ex) when (ex is not SystemProxyException)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.SettingsUnavailable,
                $"Failed to read the Windows system proxy settings: {ex.Message}",
                ex);
        }
    }

    public SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var original = SystemProxyLedgerValidation.RequireWindows(ledger.Original);
        var current = CaptureOriginal().Windows!;
        if (SystemProxySettingsComparer.WindowsEquals(current, CreateAppliedSettings(ledger.Endpoint)))
        {
            return SystemProxySettingsMatch.Applied;
        }

        return SystemProxySettingsComparer.WindowsEquals(current, original)
            ? SystemProxySettingsMatch.Original
            : SystemProxySettingsMatch.Modified;
    }

    public void Apply(SystemProxyEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var registry = RequireRegistry();
        var notifier = RequireNotifier();
        try
        {
            var applied = CreateAppliedSettings(endpoint);
            registry.SetValue(ProxyServerValueName, applied.ProxyServer!);
            registry.SetValue(ProxyOverrideValueName, applied.ProxyOverride!);
            registry.SetValue(ProxyEnableValueName, applied.ProxyEnable!);
            registry.DeleteValue(AutoConfigUrlValueName);
            notifier.NotifySettingsChanged();
            notifier.Refresh();
        }
        catch (Exception ex) when (ex is not SystemProxyException)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.ApplyFailed,
                $"Failed to apply the Windows system proxy settings: {ex.Message}",
                ex);
        }
    }

    public void Restore(SystemProxyOriginalSettings original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var windows = SystemProxyLedgerValidation.RequireWindows(original);
        var registry = RequireRegistry();
        var notifier = RequireNotifier();
        try
        {
            RestoreValue(registry, ProxyServerValueName, windows.ProxyServer);
            RestoreValue(registry, ProxyOverrideValueName, windows.ProxyOverride);
            RestoreValue(registry, ProxyEnableValueName, windows.ProxyEnable);
            RestoreValue(registry, AutoConfigUrlValueName, windows.AutoConfigUrl);
            notifier.NotifySettingsChanged();
            notifier.Refresh();
        }
        catch (Exception ex) when (ex is not SystemProxyException)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.RestoreFailed,
                $"Failed to restore the Windows system proxy settings: {ex.Message}",
                ex);
        }
    }

    private static WindowsProxySettings CreateAppliedSettings(SystemProxyEndpoint endpoint) => new()
    {
        ProxyEnable = WindowsRegistryValue.FromDWord(1),
        ProxyServer = WindowsRegistryValue.FromString(FormatProxyServer(endpoint)),
        ProxyOverride = WindowsRegistryValue.FromString(DefaultBypassList),
        AutoConfigUrl = null,
    };

    /// <summary>
    /// Formats the WinINet <c>ProxyServer</c> value for the roles this backend supports. Per-protocol
    /// entries keep HTTP and HTTPS on the HTTP proxy (HTTPS uses CONNECT); no <c>socks=</c> entry is
    /// written because WinINet only understands SOCKS4 and would fail against the SOCKS5 listener.
    /// </summary>
    public static string FormatProxyServer(SystemProxyEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return $"http={endpoint};https={endpoint}";
    }

    private static void RestoreValue(IWindowsRegistry registry, string valueName, WindowsRegistryValue? value)
    {
        if (value is null)
        {
            registry.DeleteValue(valueName);
        }
        else
        {
            registry.SetValue(valueName, value);
        }
    }

    private IWindowsRegistry RequireRegistry() =>
        _registry ?? throw new SystemProxyException(
            SystemProxyErrorCode.Unsupported,
            "The Windows registry backend is not available in this environment.");

    private IWinInetNotifier RequireNotifier() =>
        _notifier ?? throw new SystemProxyException(
            SystemProxyErrorCode.Unsupported,
            "The WinINet notification backend is not available in this environment.");

    private sealed class NullWinInetNotifier : IWinInetNotifier
    {
        public static readonly NullWinInetNotifier Instance = new();

        public void NotifySettingsChanged()
        {
        }

        public void Refresh()
        {
        }
    }
}

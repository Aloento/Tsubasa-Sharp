namespace TsubasaSharp.SystemProxy.Tests;

/// <summary>A unique scratch directory that is removed (best effort) after the test.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        DirectoryPath = Path.Combine(Path.GetTempPath(), "tsubasa-system-proxy-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
    }

    public string DirectoryPath { get; }

    public string LedgerPath => Path.Combine(DirectoryPath, SystemProxyLedgerStore.FileName);

    public void Dispose()
    {
        try
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Passes every call through to the real backend while recording the call order and allowing hooks.</summary>
internal sealed class DelegatingBackend(ISystemProxyBackend inner) : ISystemProxyBackend
{
    private readonly ISystemProxyBackend _inner = inner;

    public List<string> Calls { get; } = [];

    /// <summary>Runs before the inner backend call. Exceptions propagate to the manager like backend failures.</summary>
    public Action<string>? BeforeCall { get; set; }

    public string Name => _inner.Name;

    public bool IsSupported => _inner.IsSupported;

    public SystemProxyRole SupportedRoles => _inner.SupportedRoles;

    public SystemProxyOriginalSettings CaptureOriginal() => Invoke("capture", _inner.CaptureOriginal);

    public SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger) =>
        Invoke("compare", () => _inner.CompareWithLedger(ledger));

    public void Apply(SystemProxyEndpoint endpoint) => Invoke("apply", () => _inner.Apply(endpoint));

    public void Restore(SystemProxyOriginalSettings original) => Invoke("restore", () => _inner.Restore(original));

    private T Invoke<T>(string call, Func<T> action)
    {
        Calls.Add(call);
        BeforeCall?.Invoke(call);
        return action();
    }

    private void Invoke(string call, Action action)
    {
        Calls.Add(call);
        BeforeCall?.Invoke(call);
        action();
    }
}

/// <summary>Builders for plausible original/applied settings used across tests.</summary>
internal static class ProxyTestData
{
    public static readonly DateTimeOffset AppliedAt = new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public static WindowsProxySettings WindowsOriginal() => new()
    {
        ProxyEnable = WindowsRegistryValue.FromDWord(0),
        ProxyServer = WindowsRegistryValue.FromString("old.proxy.example.test:3128"),
        ProxyOverride = WindowsRegistryValue.FromString("<local>;*.example.test", expandable: true),
        AutoConfigUrl = WindowsRegistryValue.FromString("http://pac.example.test/proxy.pac"),
    };

    public static WindowsProxySettings WindowsApplied(SystemProxyEndpoint endpoint) => new()
    {
        ProxyEnable = WindowsRegistryValue.FromDWord(1),
        ProxyServer = WindowsRegistryValue.FromString(WindowsSystemProxyBackend.FormatProxyServer(endpoint)),
        ProxyOverride = WindowsRegistryValue.FromString(WindowsSystemProxyBackend.DefaultBypassList),
    };

    public static SystemProxyLedger WindowsLedger(
        WindowsProxySettings? original = null,
        SystemProxyEndpoint? endpoint = null) => new()
    {
        BackendName = WindowsSystemProxyBackend.BackendName,
        Endpoint = endpoint ?? SystemProxyEndpoint.Loopback(7890),
        Original = new SystemProxyOriginalSettings { Windows = original ?? new WindowsProxySettings() },
        AppliedAtUtc = AppliedAt,
    };

    public static LinuxProxySettings LinuxOriginal() => new()
    {
        Mode = "auto",
        IgnoreHosts = ["localhost", "*.example.test"],
        Http = new LinuxProxyProtocolSettings { Host = "old.proxy.example.test", Port = 3128 },
        Https = new LinuxProxyProtocolSettings { Host = "", Port = 0 },
        Socks = new LinuxProxyProtocolSettings { Host = "127.0.0.1", Port = 1080 },
    };

    public static SystemProxyLedger LinuxLedger(
        LinuxProxySettings? original = null,
        SystemProxyEndpoint? endpoint = null) => new()
    {
        BackendName = GsettingsSystemProxyBackend.BackendName,
        Endpoint = endpoint ?? SystemProxyEndpoint.Loopback(7890),
        Original = new SystemProxyOriginalSettings { Linux = original ?? LinuxOriginal() },
        AppliedAtUtc = AppliedAt,
    };

    public static SystemProxyLedger MacLedger(
        MacOsServiceProxySettings[] services,
        SystemProxyEndpoint? endpoint = null) => new()
    {
        BackendName = MacOsSystemProxyBackend.BackendName,
        Endpoint = endpoint ?? SystemProxyEndpoint.Loopback(7890),
        Original = new SystemProxyOriginalSettings { MacOs = new MacOsProxySettings { Services = services } },
        AppliedAtUtc = AppliedAt,
    };
}

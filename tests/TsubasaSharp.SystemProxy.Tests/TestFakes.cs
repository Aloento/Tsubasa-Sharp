namespace TsubasaSharp.SystemProxy.Tests;

/// <summary>In-memory stand-in for the per-user Windows Internet Settings registry key.</summary>
internal sealed class InMemoryWindowsRegistry : IWindowsRegistry
{
    private readonly Dictionary<string, WindowsRegistryValue> _values = new(StringComparer.Ordinal);

    public List<string> Operations { get; } = [];

    public Func<string, WindowsRegistryValue?, Exception?>? FailOnSet { get; set; }

    public Func<string, Exception?>? FailOnGet { get; set; }

    public Func<string, Exception?>? FailOnDelete { get; set; }

    public IReadOnlyDictionary<string, WindowsRegistryValue> Values => _values;

    public WindowsRegistryValue? GetValue(string valueName)
    {
        Operations.Add("get:" + valueName);
        var failure = FailOnGet?.Invoke(valueName);
        if (failure is not null)
        {
            throw failure;
        }

        return _values.GetValueOrDefault(valueName);
    }

    public void SetValue(string valueName, WindowsRegistryValue value)
    {
        Operations.Add("set:" + valueName);
        var failure = FailOnSet?.Invoke(valueName, value);
        if (failure is not null)
        {
            throw failure;
        }

        _values[valueName] = value;
    }

    public void DeleteValue(string valueName)
    {
        Operations.Add("delete:" + valueName);
        var failure = FailOnDelete?.Invoke(valueName);
        if (failure is not null)
        {
            throw failure;
        }

        _values.Remove(valueName);
    }

    public WindowsRegistryValue? this[string valueName] => _values.GetValueOrDefault(valueName);

    public void Seed(string valueName, WindowsRegistryValue? value)
    {
        if (value is null)
        {
            _values.Remove(valueName);
        }
        else
        {
            _values[valueName] = value;
        }
    }

    public void Seed(WindowsProxySettings settings)
    {
        Seed(WindowsSystemProxyBackend.ProxyEnableValueName, settings.ProxyEnable);
        Seed(WindowsSystemProxyBackend.ProxyServerValueName, settings.ProxyServer);
        Seed(WindowsSystemProxyBackend.ProxyOverrideValueName, settings.ProxyOverride);
        Seed(WindowsSystemProxyBackend.AutoConfigUrlValueName, settings.AutoConfigUrl);
    }

    public WindowsProxySettings Snapshot() => new()
    {
        ProxyEnable = this[WindowsSystemProxyBackend.ProxyEnableValueName],
        ProxyServer = this[WindowsSystemProxyBackend.ProxyServerValueName],
        ProxyOverride = this[WindowsSystemProxyBackend.ProxyOverrideValueName],
        AutoConfigUrl = this[WindowsSystemProxyBackend.AutoConfigUrlValueName],
    };
}

/// <summary>Records WinINet notifications without touching the operating system.</summary>
internal sealed class RecordingWinInetNotifier : IWinInetNotifier
{
    public List<string> Calls { get; } = [];

    public Func<string, Exception?>? FailOn { get; set; }

    public void NotifySettingsChanged() => Record("settings-changed");

    public void Refresh() => Record("refresh");

    private void Record(string call)
    {
        Calls.Add(call);
        var failure = FailOn?.Invoke(call);
        if (failure is not null)
        {
            throw failure;
        }
    }
}

internal sealed record RecordedCommand(string FileName, string[] Arguments)
{
    public string Joined => FileName + " " + string.Join(' ', Arguments);
}

/// <summary>A process runner that delegates to a test handler and records every invocation.</summary>
internal sealed class FakeProcessRunner(Func<string, IReadOnlyList<string>, ProcessResult> handler) : IProcessRunner
{
    private readonly Func<string, IReadOnlyList<string>, ProcessResult> _handler = handler;

    public List<RecordedCommand> Calls { get; } = [];

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments)
    {
        var args = arguments.ToArray();
        Calls.Add(new RecordedCommand(fileName, args));
        return _handler(fileName, args);
    }
}

/// <summary>Stateful fake of the gsettings CLI backed by a dictionary of GVariant literals.</summary>
internal sealed class FakeGsettings : IProcessRunner
{
    public const string ProxySchema = "org.gnome.system.proxy";

    public FakeGsettings()
    {
        SetRaw(ProxySchema, "mode", "'none'");
        SetRaw(ProxySchema, "ignore-hosts", "@as []");
        SetRaw("org.gnome.system.proxy.http", "host", "''");
        SetRaw("org.gnome.system.proxy.http", "port", "0");
        SetRaw("org.gnome.system.proxy.https", "host", "''");
        SetRaw("org.gnome.system.proxy.https", "port", "0");
        SetRaw("org.gnome.system.proxy.socks", "host", "''");
        SetRaw("org.gnome.system.proxy.socks", "port", "0");
    }

    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public List<RecordedCommand> Calls { get; } = [];

    public bool ProbeSucceeds { get; set; } = true;

    /// <summary>Return a result to override the normal execution; throw to simulate a runner exception.</summary>
    public Func<RecordedCommand, ProcessResult?>? Intercept { get; set; }

    public static string Key(string schema, string key) => schema + "|" + key;

    public void SetRaw(string schema, string key, string gvariantLiteral) => Values[Key(schema, key)] = gvariantLiteral;

    public string GetRaw(string schema, string key) => Values[Key(schema, key)];

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments)
    {
        var args = arguments.ToArray();
        var command = new RecordedCommand(fileName, args);
        Calls.Add(command);

        if (fileName != "gsettings")
        {
            return new ProcessResult(127, string.Empty, "gsettings: command not found: " + fileName);
        }

        if (!ProbeSucceeds && args.Length == 3 && args[0] == "get" && args[1] == ProxySchema && args[2] == "mode")
        {
            return new ProcessResult(1, string.Empty, "No such schema 'org.gnome.system.proxy'");
        }

        var intercepted = Intercept?.Invoke(command);
        if (intercepted is not null)
        {
            return intercepted;
        }

        if (args.Length == 3 && args[0] == "get")
        {
            var getKey = Key(args[1], args[2]);
            return Values.TryGetValue(getKey, out var value)
                ? new ProcessResult(0, value + "\n", string.Empty)
                : new ProcessResult(1, string.Empty, "No such key '" + args[2] + "'");
        }

        if (args.Length == 4 && args[0] == "set")
        {
            Values[Key(args[1], args[2])] = args[3];
            return new ProcessResult(0, string.Empty, string.Empty);
        }

        return new ProcessResult(1, string.Empty, "fake gsettings: unsupported invocation: " + command.Joined);
    }
}

/// <summary>Stateful fake of macOS networksetup covering services, proxy modes, PAC and bypass domains.</summary>
internal sealed class FakeNetworkSetup : IProcessRunner
{
    private readonly Dictionary<string, MacOsServiceProxySettings> _services = new(StringComparer.Ordinal);

    public FakeNetworkSetup(params string[] enabledServices)
    {
        foreach (var service in enabledServices)
        {
            EnabledServices.Add(service);
            _services[service] = DefaultService(service);
        }
    }

    public List<string> EnabledServices { get; } = [];

    public List<string> DisabledServices { get; } = [];

    public List<RecordedCommand> Calls { get; } = [];

    public bool ProbeSucceeds { get; set; } = true;

    /// <summary>Return a result to override the normal execution; throw to simulate a runner exception.</summary>
    public Func<RecordedCommand, ProcessResult?>? Intercept { get; set; }

    public static MacOsServiceProxySettings DefaultService(string name) => MacTestData.Service(name);

    public MacOsServiceProxySettings this[string serviceName] => _services[serviceName];

    public void AddService(MacOsServiceProxySettings state, bool enabled = true)
    {
        _services[state.ServiceName] = state;
        if (enabled)
        {
            EnabledServices.Add(state.ServiceName);
        }
        else
        {
            DisabledServices.Add(state.ServiceName);
        }
    }

    public void RemoveService(string serviceName)
    {
        EnabledServices.Remove(serviceName);
        DisabledServices.Remove(serviceName);
        _services.Remove(serviceName);
    }

    public void Update(string serviceName, Func<MacOsServiceProxySettings, MacOsServiceProxySettings> update) =>
        _services[serviceName] = update(_services[serviceName]);

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments)
    {
        var args = arguments.ToArray();
        var command = new RecordedCommand(fileName, args);
        Calls.Add(command);

        if (fileName != "networksetup")
        {
            return Fail("unexpected executable: " + fileName);
        }

        if (args.Length == 0)
        {
            return Fail("missing networksetup command");
        }

        var intercepted = Intercept?.Invoke(command);
        if (intercepted is not null)
        {
            return intercepted;
        }

        if (args[0] == "-listallnetworkservices")
        {
            if (!ProbeSucceeds)
            {
                return Fail("** Error: networksetup failed to list network services.");
            }

            var lines = new List<string> { "An asterisk (*) denotes that a network service is disabled." };
            lines.AddRange(EnabledServices);
            lines.AddRange(DisabledServices.Select(service => "*" + service));
            return Ok(string.Join("\n", lines) + "\n");
        }

        if (args.Length < 2)
        {
            return Fail("missing service name");
        }

        var serviceName = args[1];
        if (!_services.TryGetValue(serviceName, out var state) || !EnabledServices.Contains(serviceName))
        {
            return Fail("** Error: The parameters were not valid for this command: " + serviceName);
        }

        ProcessResult Apply(Func<MacOsServiceProxySettings, MacOsServiceProxySettings> update)
        {
            _services[serviceName] = update(state);
            return Ok();
        }

        switch (args[0])
        {
            case "-getwebproxy":
                return Ok(FormatProxy(state.Web));
            case "-getsecurewebproxy":
                return Ok(FormatProxy(state.SecureWeb));
            case "-getsocksfirewallproxy":
                return Ok(FormatProxy(state.Socks));
            case "-getautoproxyurl":
                return Ok(FormatAutoProxy(state.AutoProxy));
            case "-getproxybypassdomains":
                return Ok(state.BypassDomains.Length == 0
                    ? "There aren't any bypass domains set on " + serviceName + ".\n"
                    : string.Join("\n", state.BypassDomains) + "\n");
            case "-setwebproxy" when args.Length == 4 && TryParsePort(args[3], out var webPort):
                return Apply(current => current with { Web = current.Web with { Enabled = true, Server = args[2], Port = webPort } });
            case "-setsecurewebproxy" when args.Length == 4 && TryParsePort(args[3], out var securePort):
                return Apply(current => current with { SecureWeb = current.SecureWeb with { Enabled = true, Server = args[2], Port = securePort } });
            case "-setsocksfirewallproxy" when args.Length == 4 && TryParsePort(args[3], out var socksPort):
                return Apply(current => current with { Socks = current.Socks with { Enabled = true, Server = args[2], Port = socksPort } });
            case "-setwebproxystate" when args.Length == 3 && TryParseOnOff(args[2], out var webEnabled):
                return Apply(current => current with { Web = current.Web with { Enabled = webEnabled } });
            case "-setsecurewebproxystate" when args.Length == 3 && TryParseOnOff(args[2], out var secureEnabled):
                return Apply(current => current with { SecureWeb = current.SecureWeb with { Enabled = secureEnabled } });
            case "-setsocksfirewallproxystate" when args.Length == 3 && TryParseOnOff(args[2], out var socksEnabled):
                return Apply(current => current with { Socks = current.Socks with { Enabled = socksEnabled } });
            case "-setautoproxyurl" when args.Length == 3:
                return Apply(current => current with { AutoProxy = new MacOsAutoProxySettings { Enabled = true, Url = args[2] } });
            case "-setautoproxystate" when args.Length == 3 && TryParseOnOff(args[2], out var autoEnabled):
                return Apply(current => current with { AutoProxy = current.AutoProxy with { Enabled = autoEnabled } });
            case "-setproxybypassdomains" when args.Length == 3 && args[2] == "Empty":
                return Apply(current => current with { BypassDomains = [] });
            case "-setproxybypassdomains" when args.Length > 3:
                return Apply(current => current with { BypassDomains = args[2..] });
            default:
                return Fail("fake networksetup: unsupported or malformed command: " + command.Joined);
        }
    }

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, string.Empty);

    private static ProcessResult Fail(string stderr) => new(1, string.Empty, stderr);

    private static bool TryParsePort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 0 and <= 65535;

    private static bool TryParseOnOff(string text, out bool enabled)
    {
        enabled = text == "on";
        return text is "on" or "off";
    }

    private static string FormatProxy(MacOsProxyEndpointSettings proxy) => string.Join(
        "\n",
        "Enabled: " + (proxy.Enabled ? "Yes" : "No"),
        "Server: " + proxy.Server,
        "Port: " + proxy.Port.ToString(CultureInfo.InvariantCulture),
        "Authenticated Proxy Enabled: 0") + "\n";

    private static string FormatAutoProxy(MacOsAutoProxySettings autoProxy) => string.Join(
        "\n",
        "URL: " + (autoProxy.Url.Length == 0 ? "(null)" : autoProxy.Url),
        "Enabled: " + (autoProxy.Enabled ? "Yes" : "No")) + "\n";
}

internal static class MacTestData
{
    public static MacOsProxyEndpointSettings Proxy(bool enabled, string server, int port) => new()
    {
        Enabled = enabled,
        Server = server,
        Port = port,
    };

    public static MacOsAutoProxySettings Auto(bool enabled, string url = "") => new()
    {
        Enabled = enabled,
        Url = url,
    };

    public static MacOsServiceProxySettings Service(
        string name,
        MacOsProxyEndpointSettings? web = null,
        MacOsProxyEndpointSettings? secureWeb = null,
        MacOsProxyEndpointSettings? socks = null,
        MacOsAutoProxySettings? autoProxy = null,
        string[]? bypassDomains = null) => new()
    {
        ServiceName = name,
        Web = web ?? Proxy(false, string.Empty, 0),
        SecureWeb = secureWeb ?? Proxy(false, string.Empty, 0),
        Socks = socks ?? Proxy(false, string.Empty, 0),
        AutoProxy = autoProxy ?? Auto(false),
        BypassDomains = bypassDomains ?? [],
    };
}

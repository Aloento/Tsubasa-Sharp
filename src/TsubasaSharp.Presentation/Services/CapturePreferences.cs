using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Persisted capture preferences. <see cref="Mode"/> defaults to TUN where a TUN host exists (Windows/Linux)
/// and to system proxy on macOS; the remaining fields configure that TUN session: netstack choice,
/// IPv6, rules, interface and relay overrides, the upstream DNS transport and OS resolver integration.
/// No credential, token or password is ever stored here. Fields that are not emitted for the selected
/// DNS transport are still validated when they would be used and are kept so switching transports does
/// not discard the other transport's settings. On Windows, <see cref="CreateWintunAdapter"/> defaults
/// to true so the GUI TUN host creates and later removes its own adapter with the bundled wintun.dll.
/// </summary>
public sealed record CapturePreferences
{
    public ClientCaptureMode Mode { get; init; } = ClientCaptureMode.Tun;

    /// <summary>
    /// Ask the Windows TUN host to create its own Wintun adapter (and remove it when the device is
    /// disposed) instead of attaching to an adapter that already exists. Defaults to true on Windows
    /// and is cleared for other platforms; the CLI flag is <c>--create-adapter</c>.
    /// </summary>
    public bool CreateWintunAdapter { get; init; } = true;

    /// <summary>Explicit fallback to the in-process managed TCP terminator; false selects the gVisor netstack helper.</summary>
    public bool UseManagedNetstack { get; init; }

    /// <summary>Advertise and route IPv6 on the TUN interface; IPv4 is always configured.</summary>
    public bool EnableIpv6 { get; init; }

    /// <summary>Optional rules file passed to the CLI as <c>--rules</c>; empty selects the built-in router policy.</summary>
    public string RulesPath { get; init; } = string.Empty;

    /// <summary>Optional local rule-data bundle manifest passed as <c>--rule-manifest</c>; empty uses only built-in data.</summary>
    public string RuleManifestPath { get; init; } = string.Empty;

    /// <summary>Upstream DNS transport; UDP is the command's default.</summary>
    public TunDnsTransport DnsTransport { get; init; } = TunDnsTransport.Udp;

    /// <summary>Optional comma/whitespace separated plain DNS server addresses passed to the CLI as <c>--dns</c> for UDP and TCP.</summary>
    public string DnsServers { get; init; } = string.Empty;

    /// <summary>Absolute https DoH endpoint passed as <c>--doh-url</c> when <see cref="DnsTransport"/> is DoH.</summary>
    public string DohUrl { get; init; } = string.Empty;

    /// <summary>DoT host name or IPv4 literal passed as <c>--dot-host</c> when <see cref="DnsTransport"/> is DoT.</summary>
    public string DotHost { get; init; } = string.Empty;

    /// <summary>Optional DoT port passed as <c>--dot-port</c>; null keeps the command's default of 853.</summary>
    public int? DotPort { get; init; }

    /// <summary>Optional pinned IPv4 dial addresses for DoH/DoT, passed as <c>--dns-bootstrap</c>.</summary>
    public string DnsBootstrap { get; init; } = string.Empty;

    /// <summary>Optional TLS and HTTP server name for DoH/DoT, passed as <c>--dns-server-name</c>.</summary>
    public string DnsServerName { get; init; } = string.Empty;

    /// <summary>Optional IPv4 relay override passed as <c>--relay-ip</c>; empty lets the command resolve the profile server.</summary>
    public string RelayIp { get; init; } = string.Empty;

    /// <summary>TUN interface MTU passed as <c>--mtu</c> when it differs from 1400.</summary>
    public int Mtu { get; init; } = TunOptionValidation.DefaultMtu;

    /// <summary>TUN interface name passed as <c>--interface</c> when it differs from tsubasa0.</summary>
    public string InterfaceName { get; init; } = TunOptionValidation.DefaultInterfaceName;

    /// <summary>Optional IPv4 system DNS sink passed as <c>--system-dns</c>; empty uses the command's tunnel peer default.</summary>
    public string SystemDnsServers { get; init; } = string.Empty;

    /// <summary>Linux OS-resolver backend passed as <c>--linux-dns-backend</c> when resolvconf is selected.</summary>
    public TunLinuxDnsBackend LinuxDnsBackend { get; init; } = TunLinuxDnsBackend.Resolvectl;

    /// <summary>Optional recovery journal path passed as <c>--journal</c>; empty uses the host default.</summary>
    public string JournalPath { get; init; } = string.Empty;

    /// <summary>Optional explicit wintun.dll path passed as <c>--wintun-dll</c>.</summary>
    public string WintunDllPath { get; init; } = string.Empty;

    /// <summary>Default fresh-install preferences for this desktop OS. TUN is offered only on Windows and Linux.</summary>
    public static CapturePreferences Default { get; } = DefaultForPlatform(CurrentPlatform);

    /// <summary>The desktop platform used to decide capture capabilities; tests may also supply a platform explicitly.</summary>
    public static OSPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows :
        OperatingSystem.IsMacOS() ? OSPlatform.OSX :
        OperatingSystem.IsLinux() ? OSPlatform.Linux :
        OSPlatform.Create("Unknown");

    /// <summary>Whether the platform has a TUN capture host. The macOS desktop client supports system proxy or no capture only.</summary>
    public static bool IsModeSupported(ClientCaptureMode mode, OSPlatform platform)
    {
        if (!Enum.IsDefined(mode)) return false;
        return mode != ClientCaptureMode.Tun || platform == OSPlatform.Windows || platform == OSPlatform.Linux;
    }

    /// <summary>
    /// Fresh-install default for a specific platform: TUN on Windows/Linux, system proxy on macOS.
    /// The adapter-creation flag is enabled only on Windows, where Wintun is available.
    /// </summary>
    public static CapturePreferences DefaultForPlatform(OSPlatform platform) =>
        new()
        {
            Mode = IsModeSupported(ClientCaptureMode.Tun, platform) ? ClientCaptureMode.Tun : ClientCaptureMode.SystemProxy,
            CreateWintunAdapter = platform == OSPlatform.Windows,
        };

    /// <summary>
    /// Validates and normalizes stored preferences for a platform, replacing an unsupported mode with
    /// the platform default and clearing the Windows-only adapter-creation flag elsewhere.
    /// </summary>
    public CapturePreferences NormalizeForPlatform(OSPlatform platform)
    {
        CapturePreferences normalized = Normalize();
        return normalized with
        {
            Mode = IsModeSupported(normalized.Mode, platform) ? normalized.Mode : DefaultForPlatform(platform).Mode,
            // resolvconf only exists on Linux; other platforms keep using the default resolvectl backend.
            LinuxDnsBackend = platform == OSPlatform.Linux ? normalized.LinuxDnsBackend : TunLinuxDnsBackend.Resolvectl,
            CreateWintunAdapter = platform == OSPlatform.Windows && normalized.CreateWintunAdapter,
        };
    }

    /// <summary>
    /// Returns a trimmed copy with normalized lists and defaults for empty text. Throws <see cref="ArgumentException"/>
    /// for unsupported enum values and invalid advanced options; encrypted-DNS settings are validated only while
    /// their transport is selected so an unused draft never blocks saving.
    /// </summary>
    public CapturePreferences Normalize()
    {
        if (!Enum.IsDefined(Mode))
            throw new ArgumentException("Unsupported capture mode.", nameof(Mode));
        if (!Enum.IsDefined(DnsTransport))
            throw new ArgumentException("Unsupported DNS transport.", nameof(DnsTransport));
        if (!Enum.IsDefined(LinuxDnsBackend))
            throw new ArgumentException("Unsupported Linux DNS backend.", nameof(LinuxDnsBackend));
        if (Mtu is < TunOptionValidation.MinimumMtu or > TunOptionValidation.MaximumMtu)
            throw new ArgumentException($"MTU must be an integer from {TunOptionValidation.MinimumMtu} to {TunOptionValidation.MaximumMtu}.", nameof(Mtu));
        if (DotPort is < 1 or > 65535)
            throw new ArgumentException("DoT port must be an integer from 1 to 65535.", nameof(DotPort));

        string interfaceName = (InterfaceName ?? string.Empty).Trim();
        if (!TunOptionValidation.IsValidInterfaceName(interfaceName))
            throw new ArgumentException("Interface name must start with an ASCII letter or digit, contain only ASCII letters, digits, '_', '.' or '-', and be at most 15 characters.", nameof(InterfaceName));

        string relayIp = (RelayIp ?? string.Empty).Trim();
        if (relayIp.Length > 0)
        {
            if (!TunOptionValidation.IsIpv4(relayIp))
                throw new ArgumentException("Relay IP must be an IPv4 address.", nameof(RelayIp));
            relayIp = IPAddress.Parse(relayIp).ToString();
        }

        string dohUrl = (DohUrl ?? string.Empty).Trim();
        string dotHost = (DotHost ?? string.Empty).Trim();
        string bootstrap = (DnsBootstrap ?? string.Empty).Trim();
        string serverName = (DnsServerName ?? string.Empty).Trim();
        if (DnsTransport is TunDnsTransport.Doh or TunDnsTransport.Dot)
        {
            bootstrap = TunOptionValidation.NormalizeIpv4List(bootstrap, "Bootstrap DNS", 8);
            if (serverName.Length > 0 && !TunOptionValidation.IsValidDnsHostName(serverName))
                throw new ArgumentException("TLS server name must be a DNS host name without a port or trailing dot.", nameof(DnsServerName));
        }
        if (DnsTransport == TunDnsTransport.Doh)
        {
            if (!Uri.TryCreate(dohUrl, UriKind.Absolute, out Uri? endpoint) ||
                !string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(endpoint.Host) || !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment))
            {
                throw new ArgumentException("DoH URL must be an absolute https URL without user information or a fragment.", nameof(DohUrl));
            }
            if (IPAddress.TryParse(endpoint.DnsSafeHost, out IPAddress? endpointAddress) && endpointAddress.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("DoH URL host must be a DNS host name or an IPv4 address; the TUN command dials IPv4 addresses only.", nameof(DohUrl));
        }
        else if (DnsTransport == TunDnsTransport.Dot)
        {
            if (dotHost.Length == 0)
                throw new ArgumentException("DoT requires a host name or IPv4 address.", nameof(DotHost));
            if (dotHost.Contains('[') || dotHost.Contains(']'))
                throw new ArgumentException("DoT host must be a DNS host name or an IPv4 address without a port or brackets.", nameof(DotHost));
            if (IPAddress.TryParse(dotHost, out IPAddress? literal))
            {
                if (literal.AddressFamily != AddressFamily.InterNetwork)
                    throw new ArgumentException("DoT host must be a DNS host name or an IPv4 address.", nameof(DotHost));
            }
            else if (!TunOptionValidation.IsValidDnsHostName(dotHost))
            {
                throw new ArgumentException("DoT host must be a DNS host name or an IPv4 address without a port or brackets.", nameof(DotHost));
            }
        }

        return this with
        {
            RulesPath = NormalizePath(RulesPath, "Rules path"),
            RuleManifestPath = NormalizePath(RuleManifestPath, "Rule manifest path"),
            DnsServers = NormalizeDns(DnsServers),
            DohUrl = dohUrl,
            DotHost = dotHost,
            DnsBootstrap = bootstrap,
            DnsServerName = serverName,
            RelayIp = relayIp,
            InterfaceName = interfaceName,
            SystemDnsServers = TunOptionValidation.NormalizeIpv4List(SystemDnsServers, "System DNS", 4),
            JournalPath = NormalizePath(JournalPath, "Journal path"),
            WintunDllPath = NormalizePath(WintunDllPath, "wintun.dll path"),
        };
    }

    private static string NormalizePath(string? path, string label)
    {
        string value = (path ?? string.Empty).Trim();
        if (value.Contains('\0'))
            throw new ArgumentException($"{label} must not contain NUL characters.");
        return value;
    }

    /// <summary>Normalizes DNS server text to a comma-separated list without whitespace.</summary>
    public static string NormalizeDns(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string[] parts = text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(',', parts);
    }
}

/// <summary>Persistence boundary for capture preferences.</summary>
public interface ICapturePreferencesStore
{
    CapturePreferences Load();
    void Save(CapturePreferences preferences);
}

/// <summary>
/// File-backed capture preferences (JSON, version 1). <see cref="Load"/> is forgiving: a missing,
/// oversized, unreadable or malformed file yields <see cref="CapturePreferences.Default"/> for this platform.
/// <see cref="Save"/> validates input and writes the file atomically through a sibling temporary file.
/// </summary>
public sealed class FileCapturePreferencesStore : ICapturePreferencesStore
{
    public const string FileName = "capture.json";
    public const int MaximumBytes = 16 * 1024;
    private const int FormatVersion = 1;

    public FileCapturePreferencesStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
    }

    public string FilePath { get; }

    public static FileCapturePreferencesStore CreateDefault() => new(Path.Combine(AppPaths.DataDirectory, FileName));

    public CapturePreferences Load()
    {
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaximumBytes) return CapturePreferences.Default;
            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            return CapturePreferencesJson.TryDeserialize(json) ?? CapturePreferences.Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return CapturePreferences.Default;
        }
    }

    public void Save(CapturePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        CapturePreferences normalized = preferences.Normalize();
        string json = CapturePreferencesJson.Serialize(normalized);
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw new ArgumentException("Capture preferences exceed the supported size.", nameof(preferences));
        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

/// <summary>Versioned JSON encoding for <see cref="CapturePreferences"/> (manual writer, trim/AOT-safe).</summary>
public static class CapturePreferencesJson
{
    public static string Serialize(CapturePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        CapturePreferences normalized = preferences.Normalize();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("mode", ToToken(normalized.Mode));
            writer.WriteBoolean("createWintunAdapter", normalized.CreateWintunAdapter);
            writer.WriteBoolean("useManagedNetstack", normalized.UseManagedNetstack);
            writer.WriteBoolean("enableIpv6", normalized.EnableIpv6);
            writer.WriteString("rulesPath", normalized.RulesPath);
            writer.WriteString("dnsServers", normalized.DnsServers);
            writer.WriteString("ruleManifestPath", normalized.RuleManifestPath);
            writer.WriteString("dnsTransport", TunOptionValidation.ToToken(normalized.DnsTransport));
            writer.WriteString("dohUrl", normalized.DohUrl);
            writer.WriteString("dotHost", normalized.DotHost);
            if (normalized.DotPort is int dotPort) writer.WriteNumber("dotPort", dotPort);
            else writer.WriteNull("dotPort");
            writer.WriteString("dnsBootstrap", normalized.DnsBootstrap);
            writer.WriteString("dnsServerName", normalized.DnsServerName);
            writer.WriteString("relayIp", normalized.RelayIp);
            writer.WriteNumber("mtu", normalized.Mtu);
            writer.WriteString("interfaceName", normalized.InterfaceName);
            writer.WriteString("systemDnsServers", normalized.SystemDnsServers);
            writer.WriteString("linuxDnsBackend", TunOptionValidation.ToToken(normalized.LinuxDnsBackend));
            writer.WriteString("journalPath", normalized.JournalPath);
            writer.WriteBoolean("createWintunAdapter", normalized.CreateWintunAdapter);
            writer.WriteString("wintunDllPath", normalized.WintunDllPath);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Parses and validates a stored document; returns null when the document must be ignored.</summary>
    public static CapturePreferences? TryDeserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8,
            });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("version", out JsonElement version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int parsedVersion) || parsedVersion != 1)
            {
                return null;
            }
            ClientCaptureMode mode = CapturePreferences.Default.Mode;
            if (root.TryGetProperty("mode", out JsonElement modeElement))
            {
                if (modeElement.ValueKind != JsonValueKind.String) return null;
                mode = modeElement.GetString() switch
                {
                    "tun" => ClientCaptureMode.Tun,
                    "systemProxy" => ClientCaptureMode.SystemProxy,
                    "none" => ClientCaptureMode.None,
                    _ => throw new FormatException("Unknown capture mode."),
                };
            }
            // Version 1 documents written before adapter creation existed omit this field. On Windows
            // new Windows TUN sessions should create their own adapter; other platforms never use it.
            bool createAdapter = ReadBoolean(root, "createWintunAdapter", CapturePreferences.DefaultForPlatform(CapturePreferences.CurrentPlatform).CreateWintunAdapter);
            bool managed = ReadBoolean(root, "useManagedNetstack", false);
            bool ipv6 = ReadBoolean(root, "enableIpv6", false);
            string rules = ReadString(root, "rulesPath", string.Empty);
            string dns = ReadString(root, "dnsServers", string.Empty);
            TunDnsTransport dnsTransport = TunDnsTransport.Udp;
            if (root.TryGetProperty("dnsTransport", out JsonElement transportElement))
            {
                if (transportElement.ValueKind != JsonValueKind.String) return null;
                dnsTransport = transportElement.GetString() switch
                {
                    "udp" => TunDnsTransport.Udp,
                    "tcp" => TunDnsTransport.Tcp,
                    "doh" => TunDnsTransport.Doh,
                    "dot" => TunDnsTransport.Dot,
                    _ => throw new FormatException("Unknown DNS transport."),
                };
            }
            TunLinuxDnsBackend linuxBackend = TunLinuxDnsBackend.Resolvectl;
            if (root.TryGetProperty("linuxDnsBackend", out JsonElement backendElement))
            {
                if (backendElement.ValueKind != JsonValueKind.String) return null;
                linuxBackend = backendElement.GetString() switch
                {
                    "resolvectl" => TunLinuxDnsBackend.Resolvectl,
                    "resolvconf" => TunLinuxDnsBackend.Resolvconf,
                    _ => throw new FormatException("Unknown Linux DNS backend."),
                };
            }
            return new CapturePreferences
            {
                Mode = mode,
                CreateWintunAdapter = createAdapter,
                UseManagedNetstack = managed,
                EnableIpv6 = ipv6,
                RulesPath = rules,
                DnsServers = CapturePreferences.NormalizeDns(dns),
                RuleManifestPath = ReadString(root, "ruleManifestPath", string.Empty),
                DnsTransport = dnsTransport,
                DohUrl = ReadString(root, "dohUrl", string.Empty),
                DotHost = ReadString(root, "dotHost", string.Empty),
                DotPort = ReadOptionalInt(root, "dotPort"),
                DnsBootstrap = ReadString(root, "dnsBootstrap", string.Empty),
                DnsServerName = ReadString(root, "dnsServerName", string.Empty),
                RelayIp = ReadString(root, "relayIp", string.Empty),
                Mtu = ReadInt32(root, "mtu", TunOptionValidation.DefaultMtu),
                InterfaceName = ReadString(root, "interfaceName", TunOptionValidation.DefaultInterfaceName),
                SystemDnsServers = ReadString(root, "systemDnsServers", string.Empty),
                LinuxDnsBackend = linuxBackend,
                JournalPath = ReadString(root, "journalPath", string.Empty),
                WintunDllPath = ReadString(root, "wintunDllPath", string.Empty),
            }.Normalize();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static bool ReadBoolean(JsonElement root, string name, bool fallback) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? element.GetBoolean()
            : fallback;

    private static string ReadString(JsonElement root, string name, string fallback) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? fallback
            : fallback;

    private static int ReadInt32(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value)
            ? value
            : fallback;

    private static int? ReadOptionalInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value)
            ? value
            : null;

    public static string ToToken(ClientCaptureMode mode) => mode switch
    {
        ClientCaptureMode.Tun => "tun",
        ClientCaptureMode.SystemProxy => "systemProxy",
        ClientCaptureMode.None => "none",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };
}

/// <summary>Result of asking the desktop shell to relaunch itself with elevated privileges.</summary>
public sealed record ElevationRequestResult(bool Succeeded, string? ErrorMessage)
{
    public static ElevationRequestResult Success { get; } = new(true, null);
    public static ElevationRequestResult Failed(string message) => new(false, message);
}

/// <summary>Platform privilege boundary: detects elevation and requests an elevated relaunch of the GUI.</summary>
public interface ICaptureElevationService
{
    bool IsElevated { get; }
    Task<ElevationRequestResult> RequestElevationAsync(CancellationToken ct = default);
}

/// <summary>Stable message used when TUN is started without the required privileges.</summary>
public static class TunElevationMessages
{
    public const string Required =
        "TUN capture requires administrator privileges. Restart Tsubasa-Sharp as administrator (Windows), with sudo or as root (Linux), or approve the elevation prompt, then start again.";

    public const string LaunchFailed =
        "Administrator elevation was cancelled or failed. TUN capture needs administrator privileges; restart the application as administrator and try again.";

    public const string AlreadyElevated = "Tsubasa-Sharp is already running with administrator privileges.";
}

/// <summary>
/// Capture-mode control exposed by the desktop session service. The settings page uses it to choose
/// TUN (default), system proxy or no capture, to edit persisted TUN options, and to request elevation.
/// </summary>
public interface ICaptureModeSessionControl
{
    CapturePreferences Preferences { get; }
    bool IsElevated { get; }
    /// <summary>Whether this desktop platform has a TUN host; macOS offers only system proxy or no capture.</summary>
    bool IsTunSupported { get; }
    Task<ClientCaptureControlResult> SetCaptureModeAsync(ClientCaptureMode mode, CancellationToken ct = default);
    Task<ClientCaptureControlResult> UpdateCapturePreferencesAsync(CapturePreferences preferences, CancellationToken ct = default);
    Task<ElevationRequestResult> RequestElevationAsync(CancellationToken ct = default);
}

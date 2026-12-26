using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>DNS transport used by the desktop TUN capture host. Encrypted modes never fall back to plaintext.</summary>
public enum CaptureDnsProtocol
{
    Udp = 0,
    Tcp = 1,
    Doh = 2,
    Dot = 3,
}

/// <summary>
/// Persisted capture preferences. <see cref="Mode"/> defaults to TUN on Windows, Linux and macOS.
/// The remaining fields configure the TUN session: netstack choice, IPv6, rules and interface options,
/// upstream DNS (plain UDP/TCP or encrypted DoH/DoT), the Windows adapter and OS resolver integration.
/// No credential, token or password is ever stored here.
/// </summary>
public sealed record CapturePreferences
{
    public const int MaximumDohUrlLength = 2048;
    public const int MaximumDnsHostLength = 253;
    public const int MaximumDnsBootstrapLength = 256;
    public const int MaximumDnsServerNameLength = 253;
    public const int MaximumDnsBootstrapCount = 8;

    public ClientCaptureMode Mode { get; init; } = ClientCaptureMode.Tun;

    /// <summary>
    /// Ask the Windows TUN host to create its own Wintun adapter and remove it when the device is
    /// disposed. Defaults to true on Windows and is cleared for other platforms; CLI flag <c>--create-adapter</c>.
    /// </summary>
    public bool CreateWintunAdapter { get; init; } = true;

    private TunDnsTransport _dnsTransport = TunDnsTransport.Udp;

    /// <summary>DNS transport used by TUN, including plain TCP. Shares storage with <see cref="DnsProtocol"/>.</summary>
    public TunDnsTransport DnsTransport { get => _dnsTransport; init => _dnsTransport = value; }

    /// <summary>Explicit fallback to the in-process managed TCP terminator; false selects the gVisor netstack helper.</summary>
    public bool UseManagedNetstack { get; init; }

    /// <summary>Advertise and route IPv6 on the TUN interface; IPv4 is always configured.</summary>
    public bool EnableIpv6 { get; init; }

    /// <summary>Optional rules file passed to the CLI as <c>--rules</c>; empty selects the built-in router policy.</summary>
    public string RulesPath { get; init; } = string.Empty;

    /// <summary>Optional comma/whitespace separated DNS server addresses passed to the CLI as <c>--dns</c>.</summary>
    public string DnsServers { get; init; } = string.Empty;

    /// <summary>DNS protocol view of <see cref="DnsTransport"/> used by the encrypted-DNS UI. DoH and DoT never fall back to plaintext.</summary>
    public CaptureDnsProtocol DnsProtocol { get => (CaptureDnsProtocol)_dnsTransport; init => _dnsTransport = (TunDnsTransport)value; }

    /// <summary>Absolute HTTPS DNS endpoint, used only when <see cref="DnsProtocol"/> is <see cref="CaptureDnsProtocol.Doh"/>.</summary>
    public string DohUrl { get; init; } = string.Empty;

    /// <summary>DoT hostname or IPv4 address without a scheme or port, used only when the protocol is DoT.</summary>
    public string DotHost { get; init; } = string.Empty;

    /// <summary>Optional comma-separated IPv4 bootstrap addresses (1..8) for DoH or DoT.</summary>
    public string DnsBootstrap { get; init; } = string.Empty;

    /// <summary>Optional TLS server name (SNI/validation hostname) for DoH or DoT, without a port.</summary>
    public string DnsServerName { get; init; } = string.Empty;

    /// <summary>Optional local rule-data bundle manifest passed as <c>--rule-manifest</c>.</summary>
    public string RuleManifestPath { get; init; } = string.Empty;

    /// <summary>Optional non-default DoT port passed as <c>--dot-port</c>; null uses 853.</summary>
    public int? DotPort { get; init; }

    /// <summary>Optional IPv4 relay override passed as <c>--relay-ip</c>.</summary>
    public string RelayIp { get; init; } = string.Empty;

    /// <summary>TUN interface MTU passed as <c>--mtu</c> when it differs from 1400.</summary>
    public int Mtu { get; init; } = TunOptionValidation.DefaultMtu;

    /// <summary>TUN interface name passed as <c>--interface</c> when it differs from this platform's default (tsubasa0 on Windows/Linux, utun on macOS).</summary>
    public string InterfaceName { get; init; } = TunOptionValidation.DefaultInterfaceNameFor(CurrentPlatform);

    /// <summary>Optional IPv4 system DNS sink passed as <c>--system-dns</c>.</summary>
    public string SystemDnsServers { get; init; } = string.Empty;

    /// <summary>Linux OS-resolver backend passed as <c>--linux-dns-backend</c> when resolvconf is selected.</summary>
    public TunLinuxDnsBackend LinuxDnsBackend { get; init; } = TunLinuxDnsBackend.Resolvectl;

    /// <summary>Optional recovery journal path passed as <c>--journal</c>.</summary>
    public string JournalPath { get; init; } = string.Empty;

    /// <summary>Optional explicit wintun.dll path passed as <c>--wintun-dll</c>.</summary>
    public string WintunDllPath { get; init; } = string.Empty;

    /// <summary>Default fresh-install preferences for this desktop OS.</summary>
    public static CapturePreferences Default { get; } = DefaultForPlatform(CurrentPlatform);

    /// <summary>The desktop platform used to decide capture capabilities; tests may also supply a platform explicitly.</summary>
    public static OSPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows :
        OperatingSystem.IsMacOS() ? OSPlatform.OSX :
        OperatingSystem.IsLinux() ? OSPlatform.Linux :
        OSPlatform.Create("Unknown");

    /// <summary>Whether the platform has a TUN capture host (Windows, Linux or macOS).</summary>
    public static bool IsModeSupported(ClientCaptureMode mode, OSPlatform platform)
    {
        if (!Enum.IsDefined(mode)) return false;
        return mode != ClientCaptureMode.Tun || platform == OSPlatform.Windows || platform == OSPlatform.Linux || platform == OSPlatform.OSX;
    }

    /// <summary>Fresh-install default: TUN where a host exists; adapter creation is enabled only on Windows.</summary>
    public static CapturePreferences DefaultForPlatform(OSPlatform platform) =>
        new()
        {
            Mode = IsModeSupported(ClientCaptureMode.Tun, platform) ? ClientCaptureMode.Tun : ClientCaptureMode.SystemProxy,
            CreateWintunAdapter = platform == OSPlatform.Windows,
            InterfaceName = TunOptionValidation.DefaultInterfaceNameFor(platform),
        };

    /// <summary>
    /// Validates and normalizes stored preferences for a platform, replacing an unsupported mode with
    /// the platform default and clearing Windows-only and Linux-only options on other platforms.
    /// </summary>
    public CapturePreferences NormalizeForPlatform(OSPlatform platform)
    {
        CapturePreferences normalized = Normalize();
        string interfaceName = normalized.InterfaceName;
        if (platform == OSPlatform.OSX)
        {
            // Older builds persisted the generic Linux/Windows default on every platform. Migrate
            // that value to the macOS default; other names must be accepted by the utun host.
            if (string.Equals(interfaceName, TunOptionValidation.DefaultInterfaceName, StringComparison.Ordinal))
                interfaceName = TunOptionValidation.DefaultMacInterfaceName;
            if (!IsValidMacInterfaceName(interfaceName))
                throw new ArgumentException("macOS interface name must be utun, auto, or an explicit utun0..utun65534 unit without leading zeros.", nameof(InterfaceName));
        }
        return normalized with
        {
            Mode = IsModeSupported(normalized.Mode, platform) ? normalized.Mode : DefaultForPlatform(platform).Mode,
            LinuxDnsBackend = platform == OSPlatform.Linux ? normalized.LinuxDnsBackend : TunLinuxDnsBackend.Resolvectl,
            CreateWintunAdapter = platform == OSPlatform.Windows && normalized.CreateWintunAdapter,
            InterfaceName = interfaceName,
        };
    }

    private static bool IsValidMacInterfaceName(string name)
    {
        if (name is "utun" or "auto") return true;
        if (!name.StartsWith("utun", StringComparison.Ordinal) || name.Length is <= 4 or > 14) return false;
        if (!int.TryParse(name.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int unit) || unit is < 0 or > 65534) return false;
        return string.Equals(name, "utun" + unit.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>Returns a trimmed, normalized copy and validates the active DNS protocol and advanced TUN options.</summary>
    public CapturePreferences Normalize()
    {
        if (!Enum.IsDefined(Mode))
            throw new ArgumentException("Unsupported capture mode.", nameof(Mode));
        if (!Enum.IsDefined(DnsProtocol))
            throw new ArgumentException("Unsupported DNS protocol.", nameof(DnsProtocol));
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

        string rules = (RulesPath ?? string.Empty).Trim();
        // The CLI TUN host accepts only 1..4 IPv4 literals for plain UDP/TCP DNS. Encrypted modes
        // ignore DnsServers, so their dormant draft value keeps the lenient normalization.
        string dnsServers = DnsProtocol is CaptureDnsProtocol.Udp or CaptureDnsProtocol.Tcp
            ? TunOptionValidation.NormalizeIpv4List(DnsServers, "DNS servers", 4)
            : NormalizeDns(DnsServers);
        string dohUrl = (DohUrl ?? string.Empty).Trim();
        string dotHost = (DotHost ?? string.Empty).Trim();
        string bootstrap = NormalizeDns(DnsBootstrap);
        string serverName = (DnsServerName ?? string.Empty).Trim();

        if (DnsProtocol == CaptureDnsProtocol.Doh)
        {
            ValidateDohUrl(dohUrl);
            ValidateDnsBootstrap(bootstrap);
            ValidateDnsServerName(serverName);
        }
        else if (DnsProtocol == CaptureDnsProtocol.Dot)
        {
            ValidateDotHost(dotHost);
            ValidateDnsBootstrap(bootstrap);
            ValidateDnsServerName(serverName);
        }
        // UDP ignores the dormant encrypted-DNS fields. They are preserved as drafts so switching
        // protocols in the UI never silently discards the user's other-mode inputs.

        return this with
        {
            RulesPath = rules,
            DnsServers = dnsServers,
            DohUrl = dohUrl,
            DotHost = dotHost,
            DnsBootstrap = bootstrap,
            DnsServerName = serverName,
            RuleManifestPath = NormalizePath(RuleManifestPath, "Rule manifest path"),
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
        return string.Join(',', parts.Distinct(StringComparer.Ordinal));
    }

    private void ValidateDohUrl(string value)
    {
        if (value.Length == 0 || value.Length > MaximumDohUrlLength ||
            !Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(uri.Host) || uri.HostNameType == UriHostNameType.IPv6 ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException(
                $"DoH URL must be an absolute https URL without user info or a fragment (1..{MaximumDohUrlLength} characters).",
                nameof(DohUrl));
        }
    }

    private void ValidateDotHost(string value)
    {
        if (value.Length == 0 || value.Length > MaximumDnsHostLength)
        {
            throw new ArgumentException(
                $"DoT host must be a hostname or IPv4 address without a scheme or port (1..{MaximumDnsHostLength} characters).",
                nameof(DotHost));
        }
        if (IPAddress.TryParse(value, out IPAddress? literal))
        {
            if (literal.AddressFamily == AddressFamily.InterNetwork) return;
            throw new ArgumentException(
                "DoT host must be a hostname or IPv4 address; IPv6 endpoints are not supported by the desktop TUN DNS dialer.",
                nameof(DotHost));
        }
        if (!IsDnsHostname(value))
        {
            throw new ArgumentException(
                "DoT host must be a valid hostname or IPv4 address without a scheme or port.",
                nameof(DotHost));
        }
    }

    private void ValidateDnsBootstrap(string value)
    {
        if (value.Length == 0) return;
        string[] parts = value.Split(',');
        if (value.Length > MaximumDnsBootstrapLength || parts.Length is 0 or > MaximumDnsBootstrapCount)
        {
            throw new ArgumentException(
                $"DNS bootstrap must contain 1..{MaximumDnsBootstrapCount} comma-separated IPv4 addresses.",
                nameof(DnsBootstrap));
        }
        foreach (string part in parts)
        {
            if (!IPAddress.TryParse(part, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new ArgumentException(
                    $"DNS bootstrap must contain only IPv4 addresses (1..{MaximumDnsBootstrapCount}).",
                    nameof(DnsBootstrap));
            }
        }
    }

    private void ValidateDnsServerName(string value)
    {
        if (value.Length == 0) return;
        if (value.Length > MaximumDnsServerNameLength || IPAddress.TryParse(value, out _) || !IsDnsHostname(value))
        {
            throw new ArgumentException(
                "DNS server name must be a valid hostname without a scheme or port.",
                nameof(DnsServerName));
        }
    }

    private static bool IsDnsHostname(string value)
    {
        if (value.EndsWith('.')) return false;
        string candidate = value;
        if (candidate.Length is 0 or > MaximumDnsHostLength) return false;
        // A dotted number that is not a valid IPv4 literal is not a DNS hostname.
        if (candidate.All(static c => char.IsAsciiDigit(c) || c == '.')) return false;
        string ascii;
        try
        {
            ascii = new IdnMapping().GetAscii(candidate);
        }
        catch (ArgumentException)
        {
            return false;
        }
        if (ascii.Length > MaximumDnsHostLength) return false;
        string[] labels = ascii.Split('.');
        foreach (string label in labels)
        {
            if (label.Length is 0 or > 63) return false;
            if (!char.IsAsciiLetterOrDigit(label[0]) || !char.IsAsciiLetterOrDigit(label[^1])) return false;
            for (int i = 0; i < label.Length; i++)
            {
                char c = label[i];
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
            }
        }
        return true;
    }
}

/// <summary>Whether an existing capture preferences document can be trusted for a capture launch.</summary>
public enum CapturePreferencesLoadStatus
{
    /// <summary>No file exists yet; the platform default is a fresh-install choice.</summary>
    Missing,
    /// <summary>The stored document parsed and validated.</summary>
    Valid,
    /// <summary>A file exists but is unreadable, oversized, malformed, or contains invalid values.</summary>
    Invalid,
}

/// <summary>A parsed capture preferences snapshot together with its persistence trust status.</summary>
public sealed record CapturePreferencesLoadResult(CapturePreferences Preferences, CapturePreferencesLoadStatus Status);

/// <summary>Persistence boundary for capture preferences.</summary>
public interface ICapturePreferencesStore
{
    CapturePreferences Load();
    void Save(CapturePreferences preferences);

    /// <summary>
    /// Loads preferences and reports whether an existing stored document was usable. Custom stores default to
    /// <see cref="CapturePreferencesLoadStatus.Valid"/> when <see cref="Load"/> returns; file-backed stores override
    /// this to distinguish a missing file from an unreadable or invalid one.
    /// </summary>
    CapturePreferencesLoadResult LoadWithStatus() => new(Load(), CapturePreferencesLoadStatus.Valid);
}

/// <summary>
/// File-backed capture preferences (JSON, version 1). <see cref="Load"/> is forgiving: a missing,
/// oversized, unreadable or malformed file yields <see cref="CapturePreferences.Default"/> for this platform.
/// <see cref="LoadWithStatus"/> additionally reports <see cref="CapturePreferencesLoadStatus.Invalid"/> so callers
/// can refuse a capture launch instead of treating a broken saved configuration as an intentional default.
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

    public CapturePreferences Load() => LoadWithStatus().Preferences;

    /// <summary>
    /// Distinguishes an absent file (safe fresh-install default) from an existing file that is empty, oversized,
    /// unreadable or invalid. The latter returns the platform default as a fallback value with status Invalid;
    /// capture services must not launch from that fallback until the user explicitly saves valid preferences.
    /// </summary>
    public CapturePreferencesLoadResult LoadWithStatus()
    {
        try
        {
            if (Directory.Exists(FilePath)) return new(CapturePreferences.Default, CapturePreferencesLoadStatus.Invalid);
            var info = new FileInfo(FilePath);
            if (!info.Exists)
            {
                // A dangling link is an existing but unusable path, not an absent file. FileInfo.Exists can
                // also hide access failures; probe with an open so only a genuinely missing path is Missing.
                if (info.LinkTarget is not null) return new(CapturePreferences.Default, CapturePreferencesLoadStatus.Invalid);
                try
                {
                    using var probe = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return new(CapturePreferences.Default, CapturePreferencesLoadStatus.Missing);
                }
            }
            if (info.Length <= 0 || info.Length > MaximumBytes)
                return new(CapturePreferences.Default, CapturePreferencesLoadStatus.Invalid);
            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            CapturePreferences? parsed = CapturePreferencesJson.TryDeserialize(json);
            return parsed is null
                ? new(CapturePreferences.Default, CapturePreferencesLoadStatus.Invalid)
                : new(parsed, CapturePreferencesLoadStatus.Valid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new(CapturePreferences.Default, CapturePreferencesLoadStatus.Invalid);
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
            writer.WriteBoolean("useManagedNetstack", normalized.UseManagedNetstack);
            writer.WriteBoolean("enableIpv6", normalized.EnableIpv6);
            writer.WriteBoolean("createWintunAdapter", normalized.CreateWintunAdapter);
            writer.WriteString("rulesPath", normalized.RulesPath);
            writer.WriteString("ruleManifestPath", normalized.RuleManifestPath);
            writer.WriteString("dnsServers", normalized.DnsServers);
            writer.WriteString("dnsProtocol", ToToken(normalized.DnsProtocol));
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
            bool managed = ReadBoolean(root, "useManagedNetstack", false);
            bool ipv6 = ReadBoolean(root, "enableIpv6", false);
            // Version 1 files from before adapter creation omit this flag. New sessions on Windows
            // create their own adapter; other platforms never use it.
            bool createAdapter = ReadBoolean(root, "createWintunAdapter", CapturePreferences.DefaultForPlatform(CapturePreferences.CurrentPlatform).CreateWintunAdapter);
            string rules = ReadString(root, "rulesPath", string.Empty);
            string dns = ReadString(root, "dnsServers", string.Empty);
            CaptureDnsProtocol dnsProtocol = CaptureDnsProtocol.Udp;
            if (root.TryGetProperty("dnsProtocol", out JsonElement dnsProtocolElement) || root.TryGetProperty("dnsTransport", out dnsProtocolElement))
            {
                if (dnsProtocolElement.ValueKind != JsonValueKind.String) return null;
                dnsProtocol = dnsProtocolElement.GetString() switch
                {
                    "udp" => CaptureDnsProtocol.Udp,
                    "tcp" => CaptureDnsProtocol.Tcp,
                    "doh" => CaptureDnsProtocol.Doh,
                    "dot" => CaptureDnsProtocol.Dot,
                    _ => throw new FormatException("Unknown DNS protocol."),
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
            string dohUrl = ReadStringStrict(root, "dohUrl", string.Empty);
            string dotHost = ReadStringStrict(root, "dotHost", string.Empty);
            string dnsBootstrap = ReadStringStrict(root, "dnsBootstrap", string.Empty);
            string dnsServerName = ReadStringStrict(root, "dnsServerName", string.Empty);
            return new CapturePreferences
            {
                Mode = mode,
                CreateWintunAdapter = createAdapter,
                UseManagedNetstack = managed,
                EnableIpv6 = ipv6,
                RulesPath = rules,
                DnsServers = CapturePreferences.NormalizeDns(dns),
                RuleManifestPath = ReadString(root, "ruleManifestPath", string.Empty),
                DnsProtocol = dnsProtocol,
                DohUrl = dohUrl,
                DotHost = dotHost,
                DotPort = ReadOptionalInt(root, "dotPort"),
                DnsBootstrap = dnsBootstrap,
                DnsServerName = dnsServerName,
                RelayIp = ReadString(root, "relayIp", string.Empty),
                Mtu = ReadInt32(root, "mtu", TunOptionValidation.DefaultMtu),
                InterfaceName = ReadString(root, "interfaceName", TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform)),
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

    // A missing property keeps its legacy default. A property that is present with the wrong JSON type is
    // corrupt input, not an omission: silently substituting a default could turn an encrypted or restricted
    // configuration into a different launch policy while still reporting the file as valid.
    private static bool ReadBoolean(JsonElement root, string name, bool fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement element)) return fallback;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new FormatException($"Property '{name}' must be a boolean.");
        return element.GetBoolean();
    }

    private static string ReadString(JsonElement root, string name, string fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement element)) return fallback;
        if (element.ValueKind != JsonValueKind.String)
            throw new FormatException($"Property '{name}' must be a string.");
        return element.GetString() ?? throw new FormatException($"Property '{name}' must be a string.");
    }

    private static int ReadInt32(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement element)) return fallback;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value))
            throw new FormatException($"Property '{name}' must be a 32-bit integer.");
        return value;
    }

    private static int? ReadOptionalInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind == JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value))
            throw new FormatException($"Property '{name}' must be a 32-bit integer or null.");
        return value;
    }

    private static string ReadStringStrict(JsonElement root, string name, string fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement element)) return fallback;
        if (element.ValueKind != JsonValueKind.String) throw new FormatException($"Property '{name}' must be a string.");
        return element.GetString() ?? string.Empty;
    }

    public static string ToToken(ClientCaptureMode mode) => mode switch
    {
        ClientCaptureMode.Tun => "tun",
        ClientCaptureMode.SystemProxy => "systemProxy",
        ClientCaptureMode.None => "none",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    public static string ToToken(CaptureDnsProtocol protocol) => protocol switch
    {
        CaptureDnsProtocol.Udp => "udp",
        CaptureDnsProtocol.Tcp => "tcp",
        CaptureDnsProtocol.Doh => "doh",
        CaptureDnsProtocol.Dot => "dot",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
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
    /// <summary>Whether this desktop platform has a TUN host (Windows, Linux and macOS).</summary>
    bool IsTunSupported { get; }
    /// <summary>True while an existing capture.json could not be read or validated; capture launches must fail closed until valid settings are saved.</summary>
    bool HasInvalidStoredPreferences { get; }
    Task<ClientCaptureControlResult> SetCaptureModeAsync(ClientCaptureMode mode, CancellationToken ct = default);
    Task<ClientCaptureControlResult> UpdateCapturePreferencesAsync(CapturePreferences preferences, CancellationToken ct = default);
    Task<ElevationRequestResult> RequestElevationAsync(CancellationToken ct = default);
}

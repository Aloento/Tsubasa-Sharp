using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Globalization;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Persisted capture preferences. <see cref="Mode"/> defaults to TUN on Windows, Linux and macOS: TUN is one
/// complete Layer 3 VPN and takes its IPv6 and DNS policy from the server handshake. System proxy uses the
/// ordinary proxy with the OS-supported proxy roles at one loopback mixed listener; none runs the ordinary
/// proxy on loopback without changing the system configuration. <see cref="ProxyProtocol"/> selects the
/// local listener role where the capture mode and OS can honour it.
/// The remaining fields only name and size the desktop TUN interface. No credential, token or password is
/// ever stored here.
/// </summary>
public sealed record CapturePreferences
{
    public ClientCaptureMode Mode { get; init; } = ClientCaptureMode.Tun;

    /// <summary>
    /// Listener role for the ordinary proxy: mixed serves HTTP and SOCKS5, http serves HTTP only and
    /// socks5 serves SOCKS5 only. System capture keeps the default mixed listener on every desktop;
    /// Windows can additionally use an HTTP-only listener because its backend programs only HTTP/HTTPS.
    /// Linux and macOS system backends also program SOCKS to the same endpoint and therefore require mixed.
    /// SOCKS5-only is never valid with system capture, and TUN ignores this preference.
    /// </summary>
    public ClientProxyProtocol ProxyProtocol { get; init; } = ClientProxyProtocol.Mixed;

    /// <summary>
    /// Ask the Windows TUN host to create its own Wintun adapter and remove it when the device is
    /// disposed. Defaults to true on Windows and is cleared for other platforms; CLI flag <c>--create-adapter</c>.
    /// </summary>
    public bool CreateWintunAdapter { get; init; } = true;

    /// <summary>TUN interface MTU passed as <c>--mtu</c> when it differs from 1400.</summary>
    public int Mtu { get; init; } = TunOptionValidation.DefaultMtu;

    /// <summary>TUN interface name passed as <c>--interface</c> when it differs from this platform's default (tsubasa0 on Windows/Linux, utun on macOS).</summary>
    public string InterfaceName { get; init; } = TunOptionValidation.DefaultInterfaceNameFor(CurrentPlatform);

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
    /// Whether <paramref name="protocol"/> is valid for a capture <paramref name="mode"/> on <paramref name="platform"/>.
    /// Local-only capture supports every protocol; TUN ignores the selector and retains it for a later switch.
    /// System capture on Windows accepts mixed or HTTP-only; Linux, macOS and unknown platforms accept mixed only.
    /// </summary>
    public static bool IsProxyProtocolSupported(ClientProxyProtocol protocol, ClientCaptureMode mode, OSPlatform platform)
    {
        if (!Enum.IsDefined(protocol) || !Enum.IsDefined(mode)) return false;
        if (mode != ClientCaptureMode.SystemProxy) return true;
        return protocol switch
        {
            ClientProxyProtocol.Mixed => true,
            ClientProxyProtocol.HttpOnly => platform == OSPlatform.Windows,
            _ => false,
        };
    }

    /// <summary>
    /// Validates and normalizes stored preferences for a platform, replacing an unsupported mode with
    /// the platform default and clearing Windows-only options on other platforms.
    /// </summary>
    public CapturePreferences NormalizeForPlatform(OSPlatform platform)
    {
        CapturePreferences normalized = Normalize();
        if (!IsProxyProtocolSupported(normalized.ProxyProtocol, normalized.Mode, platform))
            throw new ArgumentException("The selected local proxy protocol cannot be combined with this capture mode on this platform.", nameof(ProxyProtocol));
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

    /// <summary>Returns a trimmed, normalized copy and validates the L3 TUN interface options.</summary>
    public CapturePreferences Normalize()
    {
        if (!Enum.IsDefined(Mode))
            throw new ArgumentException("Unsupported capture mode.", nameof(Mode));
        if (!Enum.IsDefined(ProxyProtocol))
            throw new ArgumentException("Unsupported local proxy protocol.", nameof(ProxyProtocol));
        if (Mode == ClientCaptureMode.SystemProxy && ProxyProtocol == ClientProxyProtocol.Socks5Only)
            throw new ArgumentException("A SOCKS5-only listener cannot back system proxy capture. Choose Mixed or keep the proxy local.", nameof(ProxyProtocol));
        if (Mtu is < TunOptionValidation.MinimumMtu or > TunOptionValidation.MaximumMtu)
            throw new ArgumentException($"MTU must be an integer from {TunOptionValidation.MinimumMtu} to {TunOptionValidation.MaximumMtu}.", nameof(Mtu));
        string interfaceName = (InterfaceName ?? string.Empty).Trim();
        if (!TunOptionValidation.IsValidInterfaceName(interfaceName))
            throw new ArgumentException("Interface name must start with an ASCII letter or digit, contain only ASCII letters, digits, '_', '.' or '-', and be at most 15 characters.", nameof(InterfaceName));
        return this with
        {
            InterfaceName = interfaceName,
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
    public const int FormatVersion = 1;

    public static string Serialize(CapturePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        CapturePreferences normalized = preferences.Normalize();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", FormatVersion);
            writer.WriteString("mode", ToToken(normalized.Mode));
            writer.WriteString("proxyProtocol", ClientProxyProtocolRules.ToPreferenceToken(normalized.ProxyProtocol));
            writer.WriteBoolean("createWintunAdapter", normalized.CreateWintunAdapter);
            writer.WriteNumber("mtu", normalized.Mtu);
            writer.WriteString("interfaceName", normalized.InterfaceName);
            writer.WriteString("wintunDllPath", normalized.WintunDllPath);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Parses and validates a stored document; returns null when the document must be ignored.
    /// Unknown properties are ignored, so documents written by older builds (which also stored netstack,
    /// DNS, rules and relay options) still load their capture mode and the surviving TUN interface options.
    /// </summary>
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
                !version.TryGetInt32(out int parsedVersion) || parsedVersion != FormatVersion)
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
            ClientProxyProtocol proxyProtocol = ClientProxyProtocol.Mixed;
            if (root.TryGetProperty("proxyProtocol", out JsonElement protocolElement))
            {
                if (protocolElement.ValueKind != JsonValueKind.String) return null;
                proxyProtocol = protocolElement.GetString() switch
                {
                    "mixed" => ClientProxyProtocol.Mixed,
                    "http" => ClientProxyProtocol.HttpOnly,
                    "socks5" => ClientProxyProtocol.Socks5Only,
                    _ => throw new FormatException("Unknown local proxy protocol."),
                };
            }
            // Version 1 files from before adapter creation omit this flag. New sessions on Windows
            // create their own adapter; other platforms never use it.
            bool createAdapter = ReadBoolean(root, "createWintunAdapter", CapturePreferences.DefaultForPlatform(CapturePreferences.CurrentPlatform).CreateWintunAdapter);
            return new CapturePreferences
            {
                Mode = mode,
                ProxyProtocol = proxyProtocol,
                CreateWintunAdapter = createAdapter,
                Mtu = ReadInt32(root, "mtu", TunOptionValidation.DefaultMtu),
                InterfaceName = ReadString(root, "interfaceName", TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform)),
                WintunDllPath = ReadString(root, "wintunDllPath", string.Empty),
            }.Normalize();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // A missing property keeps its default. A property that is present with the wrong JSON type is
    // corrupt input, not an omission. Properties this build does not know are ignored on purpose.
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
    /// <summary>Whether this desktop platform has a TUN host (Windows, Linux and macOS).</summary>
    bool IsTunSupported { get; }
    /// <summary>True while an existing capture.json could not be read or validated; capture launches must fail closed until valid settings are saved.</summary>
    bool HasInvalidStoredPreferences { get; }
    Task<ClientCaptureControlResult> SetCaptureModeAsync(ClientCaptureMode mode, CancellationToken ct = default);
    Task<ClientCaptureControlResult> UpdateCapturePreferencesAsync(CapturePreferences preferences, CancellationToken ct = default);
    /// <summary>Whether the protocol selector can be used for the mode on this desktop and with the current system proxy backend.</summary>
    bool IsProxyProtocolSupported(ClientProxyProtocol protocol, ClientCaptureMode mode);
    Task<ElevationRequestResult> RequestElevationAsync(CancellationToken ct = default);
}

/// <summary>Negotiated facts about the running desktop Layer 3 TUN session, reported by the child control stream.</summary>
/// <param name="InterfaceName">The TUN interface the host created (for example tsubasa0 or utun3).</param>
/// <param name="Ipv6Negotiated">Whether the server granted IPv6 for this session. When false the host blocks IPv6 locally.</param>
/// <param name="Ipv6Mode">The requested mode reported by the host: auto (the only mode the GUI requests), off or require.</param>
/// <param name="Mtu">The MTU negotiated with the server for the TUN interface.</param>
public sealed record TunSessionStatus(string InterfaceName, bool Ipv6Negotiated, string Ipv6Mode, int Mtu);

/// <summary>Optional control-surface extension exposing negotiated TUN facts beyond the common capture snapshot.</summary>
public interface ITunSessionStatusSource
{
    /// <summary>Details of the active Layer 3 session, or null while no tunnel is connected.</summary>
    TunSessionStatus? TunStatus { get; }
}

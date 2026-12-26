using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Persisted capture preferences. <see cref="Mode"/> defaults to TUN where a TUN host exists (Windows/Linux)
/// and to system proxy on macOS;
/// the remaining fields configure that TUN session (gVisor netstack or the explicit managed fallback,
/// IPv6, an optional rules file and optional DNS servers). On Windows, <see cref="CreateWintunAdapter"/>
/// defaults to true so the GUI TUN host creates and later removes its own Wintun adapter.
/// No credential, token or password is ever stored here.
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

    /// <summary>Optional comma/whitespace separated DNS server addresses passed to the CLI as <c>--dns</c>.</summary>
    public string DnsServers { get; init; } = string.Empty;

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
            CreateWintunAdapter = platform == OSPlatform.Windows && normalized.CreateWintunAdapter,
        };
    }

    /// <summary>Returns a trimmed copy with empty strings for missing text and validates the enum values.</summary>
    public CapturePreferences Normalize()
    {
        if (!Enum.IsDefined(Mode))
            throw new ArgumentException("Unsupported capture mode.", nameof(Mode));
        return this with
        {
            RulesPath = (RulesPath ?? string.Empty).Trim(),
            DnsServers = NormalizeDns(DnsServers),
        };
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
            return new CapturePreferences
            {
                Mode = mode,
                CreateWintunAdapter = createAdapter,
                UseManagedNetstack = managed,
                EnableIpv6 = ipv6,
                RulesPath = rules,
                DnsServers = CapturePreferences.NormalizeDns(dns),
            };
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

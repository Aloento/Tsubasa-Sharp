using System.Globalization;
using System.Runtime.InteropServices;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Validation and normalization helpers for the desktop Layer 3 TUN interface options persisted in
/// <see cref="CapturePreferences"/>. They mirror the input rules the TUN command applies so that invalid
/// values are reported while editing instead of failing a later start. IPv6, DNS and routing policy are
/// negotiated with the server and have no client-side settings.
/// </summary>
public static class TunOptionValidation
{
    public const int MinimumMtu = 576;
    public const int MaximumMtu = 65535;
    public const int DefaultMtu = 1400;
    public const string DefaultInterfaceName = "tsubasa0";
    public const string DefaultMacInterfaceName = "utun";

    /// <summary>The TUN interface name used when the user has not chosen one: tsubasa0 on Windows/Linux and utun on macOS.</summary>
    public static string DefaultInterfaceNameFor(OSPlatform platform) =>
        platform == OSPlatform.OSX ? DefaultMacInterfaceName : DefaultInterfaceName;

    /// <summary>Parses the MTU text accepted by the settings page; throws <see cref="ArgumentException"/> when it is not a whole number in range.</summary>
    public static int ParseMtu(string? text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
            value is < MinimumMtu or > MaximumMtu)
        {
            throw new ArgumentException($"MTU must be an integer from {MinimumMtu} to {MaximumMtu}.", nameof(text));
        }
        return value;
    }

    /// <summary>Whether the name is non-empty, at most 15 characters, starts with an ASCII letter or digit and continues with ASCII letters, digits, '_', '.' or '-'.</summary>
    public static bool IsValidInterfaceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 15) return false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool letterOrDigit = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';
            if (!letterOrDigit && !(i > 0 && c is '_' or '.' or '-')) return false;
        }
        return true;
    }
}

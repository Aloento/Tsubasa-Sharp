using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Carries the invoking non-elevated app's <see cref="AppPaths.DataDirectory"/> across a desktop
/// privilege boundary so an elevated child (UAC or pkexec) reads and writes the same profiles,
/// capture preferences and settings instead of the administrator/root profile's directory. The override
/// is deliberately narrow: one dedicated environment variable on Linux, or one dedicated switch on
/// Windows, never HOME or unrelated environment. Both sides use the helpers below; paths come only
/// from the parent's <see cref="AppPaths.DataDirectory"/>, never from an update feed or other input.
/// </summary>
public static class DesktopElevationDataPath
{
    /// <summary>Dedicated variable forwarded through <c>pkexec env</c> on Linux.</summary>
    public const string EnvironmentVariable = "TSUBASA_ELEVATION_DATA_DIR";

    /// <summary>Dedicated switch used when the elevated process cannot inherit the variable (UAC).</summary>
    public const string ArgumentSwitch = "--tsubasa-elevation-data-dir";

    private static readonly string[] LinuxSessionVariables =
    {
        "DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS",
    };

    /// <summary>
    /// Validates and canonicalizes an explicit data-directory override. The accepted boundary is a
    /// plain local absolute directory: a classic drive-absolute path (<c>X:\...</c>) on Windows and a
    /// single-leading-slash path on POSIX. UNC/network paths (<c>\\server\share</c>,
    /// <c>//host/share</c>), Windows device/extended namespaces (<c>\\?\...</c>, <c>\\.\...</c>),
    /// drive-relative and root-relative forms, alternate data streams, reserved device names, filesystem
    /// roots and other malformed paths are rejected before any filesystem access. Every existing
    /// component of the target (the directory itself and each ancestor) must be a plain directory: a
    /// symlink, junction, volume mount point or other reparse point, or a plain file, causes rejection.
    /// Missing components are allowed as long as every existing ancestor is a plain directory.
    /// </summary>
    public static bool TryNormalizeDataDirectory(string? candidate, out string normalized) =>
        ElevationDataDirectory.TryNormalize(candidate, out normalized);

    /// <summary>
    /// Parses startup arguments (stripping every internal override switch) and resolves the override:
    /// an explicit, well-formed switch wins over <paramref name="environmentValue"/>; otherwise the
    /// environment variable is used. Returns the arguments that remain for Avalonia. Invalid values
    /// produce a null override instead of failing startup.
    /// </summary>
    public static string[] ResolveStartupArguments(IEnumerable<string> arguments, string? environmentValue, out string? dataDirectory)
    {
        string[] remaining = ScanArguments(arguments, out bool sawSwitch, out string? switchValue);
        string? candidate = sawSwitch ? switchValue : environmentValue;
        dataDirectory = TryNormalizeDataDirectory(candidate, out string normalized) ? normalized : null;
        return remaining;
    }

    /// <summary>
    /// Startup entry point for the desktop app: strips the internal switch, resolves the override and
    /// applies it to <see cref="AppPaths"/> before any composition or store reads its paths. An invalid
    /// or absent override clears any earlier override so the default location is used. A valid override is also
    /// published as <see cref="EnvironmentVariable"/> so child processes (the elevated GUI's CLI
    /// helper, for example) resolve the same invoking-user directory.
    /// </summary>
    public static string[] ApplyStartupOverride(IEnumerable<string> arguments, string? environmentValue)
    {
        string[] remaining = ResolveStartupArguments(arguments, environmentValue, out string? dataDirectory);
        AppPaths.SetDataDirectoryOverride(dataDirectory);
        if (dataDirectory is not null)
            Environment.SetEnvironmentVariable(EnvironmentVariable, dataDirectory);
        else
            Environment.SetEnvironmentVariable(EnvironmentVariable, null);
        return remaining;
    }

    /// <summary>
    /// Resolves the canonical override from this process's environment (published by the parent's
    /// elevation launch or by <see cref="ApplyStartupOverride"/>). Descendant processes such as the
    /// CLI TUN helper or update staging call this and prefer the returned directory over one derived
    /// from the elevated account's profile.
    /// </summary>
    public static bool TryResolveProcessOverride(out string dataDirectory) =>
        TryNormalizeDataDirectory(Environment.GetEnvironmentVariable(EnvironmentVariable), out dataDirectory);

    /// <summary>Removes all internal data-directory switches and their values from launch arguments.</summary>
    public static string[] StripDataDirectoryArguments(IEnumerable<string> arguments) =>
        ScanArguments(arguments, out _, out _);

    /// <summary>
    /// Returns <paramref name="arguments"/> without any inherited override switch, followed by exactly
    /// one switch carrying <paramref name="dataDirectory"/> when it is a valid absolute path. Arguments
    /// without an override are returned unchanged.
    /// </summary>
    public static string[] WithDataDirectoryArgument(IEnumerable<string> arguments, string? dataDirectory)
    {
        string[] stripped = ScanArguments(arguments, out _, out _);
        if (!TryNormalizeDataDirectory(dataDirectory, out string normalized))
            return stripped;

        var result = new string[stripped.Length + 2];
        Array.Copy(stripped, result, stripped.Length);
        result[^2] = ArgumentSwitch;
        result[^1] = normalized;
        return result;
    }

    /// <summary>
    /// Environment entries passed to <c>pkexec env</c>: only the display-session variables the elevated
    /// GUI needs, plus the dedicated data-directory variable when the override is valid. Values are read
    /// through <paramref name="readEnvironment"/> (use <see cref="Environment.GetEnvironmentVariable(string)"/>).
    /// </summary>
    public static string[] BuildLinuxElevationEnvironment(Func<string, string?> readEnvironment, string? dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(readEnvironment);
        var entries = new List<string>();
        foreach (string name in LinuxSessionVariables)
        {
            string? value = readEnvironment(name);
            if (!string.IsNullOrEmpty(value))
                entries.Add(name + "=" + value);
        }
        if (TryNormalizeDataDirectory(dataDirectory, out string normalized))
            entries.Add(EnvironmentVariable + "=" + normalized);
        return entries.ToArray();
    }

    /// <summary>Quotes arguments for a Windows command line using the standard backslash/quote rules.</summary>
    public static string BuildWindowsArguments(IEnumerable<string> arguments)
    {
        var builder = new System.Text.StringBuilder();
        foreach (string argument in arguments)
        {
            if (builder.Length > 0) builder.Append(' ');
            if (argument.Length == 0) { builder.Append("\"\""); continue; }
            bool needsQuotes = argument.Any(char.IsWhiteSpace) || argument.Contains('"');
            if (!needsQuotes) { builder.Append(argument); continue; }
            builder.Append('"');
            int backslashes = 0;
            foreach (char c in argument)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { builder.Append('\\', backslashes * 2 + 1); builder.Append('"'); backslashes = 0; continue; }
                if (backslashes > 0) { builder.Append('\\', backslashes); backslashes = 0; }
                builder.Append(c);
            }
            if (backslashes > 0) builder.Append('\\', backslashes * 2);
            builder.Append('"');
        }
        return builder.ToString();
    }

    /// <summary>Builds the complete Windows <c>runas</c> argument string with the data-directory override.</summary>
    public static string BuildWindowsElevationArguments(IEnumerable<string> arguments, string? dataDirectory) =>
        BuildWindowsArguments(WithDataDirectoryArgument(arguments, dataDirectory));

    private static string[] ScanArguments(IEnumerable<string> arguments, out bool sawSwitch, out string? switchValue)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var source = new List<string>(arguments);
        var remaining = new List<string>(source.Count);
        sawSwitch = false;
        switchValue = null;
        for (int i = 0; i < source.Count; i++)
        {
            string argument = source[i];
            if (string.Equals(argument, ArgumentSwitch, StringComparison.Ordinal))
            {
                sawSwitch = true;
                switchValue = null;
                if (i + 1 >= source.Count)
                    continue;

                string candidate = source[i + 1];
                if (string.Equals(candidate, ArgumentSwitch, StringComparison.Ordinal) ||
                    candidate.StartsWith(ArgumentSwitch + "=", StringComparison.Ordinal))
                {
                    // Let the next iteration consume the following switch.
                    continue;
                }

                i++;
                // A valid override is always an absolute path, so an option-like token cannot be its
                // value. Keep it for the app instead of swallowing a following public argument.
                if (candidate.StartsWith('-'))
                    remaining.Add(candidate);
                else
                    switchValue = candidate;
                continue;
            }

            if (argument.StartsWith(ArgumentSwitch + "=", StringComparison.Ordinal))
            {
                sawSwitch = true;
                switchValue = argument.Substring(ArgumentSwitch.Length + 1);
                continue;
            }

            remaining.Add(argument);
        }
        return remaining.ToArray();
    }
}

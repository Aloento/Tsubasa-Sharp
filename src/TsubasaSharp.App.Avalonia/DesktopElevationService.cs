#if !ANDROID && !IOS
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using TsubasaSharp.Presentation;

namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Desktop privilege request used by TUN capture: a UAC prompt on Windows, pkexec (PolicyKit) on
/// Linux, and the standard administrator dialog driven by osascript on macOS. When no prompt tool is
/// available (or the user cancels it) the caller receives a message explaining how to restart with
/// administrator/root rights. Passwords are always entered in the platform dialog, never stored here.
/// </summary>
internal sealed class DesktopElevationService : ICaptureElevationService
{
    private const int ErrorCancelled = 1223;
    private const string CancelledMessage =
        "Elevation was cancelled or denied. TUN mode needs administrator/root privileges; restart the app as administrator or run it with sudo.";

    public bool IsElevated
    {
        get
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }

                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    return GetEuid() == 0;
            }
            catch (Exception)
            {
                // Fail closed: an unreadable privilege state must never be reported as elevated.
            }

            return false;
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();

    public async Task<ElevationRequestResult> RequestElevationAsync(CancellationToken cancellationToken = default)
    {
        if (IsElevated)
            return ElevationRequestResult.Success;

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
            return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);

        string[] arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        try
        {
            if (OperatingSystem.IsWindows())
                return RequestWindows(executable, arguments);
            if (OperatingSystem.IsLinux())
                return await RequestLinuxAsync(executable, arguments, cancellationToken).ConfigureAwait(false);
            if (OperatingSystem.IsMacOS())
                return await RequestMacOsAsync(executable, arguments, cancellationToken).ConfigureAwait(false);
            return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
        }
        catch (OperationCanceledException)
        {
            return ElevationRequestResult.Failed(CancelledMessage);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed + " " + ex.Message);
        }
    }

    private static ElevationRequestResult RequestWindows(string executable, string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = WindowsArguments(arguments),
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            using Process? started = Process.Start(startInfo);
            return started is null
                ? ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed)
                : ElevationRequestResult.Success;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return ElevationRequestResult.Failed(CancelledMessage);
        }
    }

    private static async Task<ElevationRequestResult> RequestLinuxAsync(string executable, string[] arguments, CancellationToken cancellationToken)
    {
        string? pkexec = FindOnPath("pkexec");
        if (pkexec is null)
        {
            return ElevationRequestResult.Failed(
                "TUN mode needs root privileges. Start the application from a terminal with: sudo " + ShellQuote(executable));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = pkexec,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("env");
        // pkexec starts with a sanitized environment; forward only the desktop-session variables the
        // elevated GUI must keep in order to talk to the user's display server.
        foreach (string name in new[] { "DISPLAY", "WAYLAND_DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS" })
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
                startInfo.ArgumentList.Add(name + "=" + value);
        }
        startInfo.ArgumentList.Add(executable);
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return await RunPromptAsync(startInfo, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ElevationRequestResult> RequestMacOsAsync(string executable, string[] arguments, CancellationToken cancellationToken)
    {
        if (!File.Exists("/usr/bin/osascript"))
            return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
        string command = "do shell script " + AppleScriptQuote(ShellJoin(executable, arguments) + " >/dev/null 2>&1 &") + " with administrator privileges";
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/osascript",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(command);
        return await RunPromptAsync(startInfo, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ElevationRequestResult> RunPromptAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using Process? process = Process.Start(startInfo);
        if (process is null)
            return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        string output = (await outputTask.ConfigureAwait(false)).Trim();
        string error = (await errorTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode == 0)
            return ElevationRequestResult.Success;
        string detail = error.Length > 0 ? error : output;
        return ElevationRequestResult.Failed(detail.Length > 0 ? CancelledMessage + " " + detail : CancelledMessage);
    }

    private static string? FindOnPath(string name)
    {
        if (OperatingSystem.IsWindows()) return null;
        string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(directory.Trim(), name);
            if (File.Exists(candidate)) return candidate;
        }
        foreach (string fallback in new[] { "/usr/bin/" + name, "/bin/" + name, "/usr/local/bin/" + name })
        {
            if (File.Exists(fallback)) return fallback;
        }
        return null;
    }

    internal static string WindowsArguments(IEnumerable<string> arguments)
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

    internal static string ShellQuote(string value) =>
        value.Length > 0 && value.All(c => char.IsLetterOrDigit(c) || "-_./:=@,+%".Contains(c))
            ? value
            : "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string ShellJoin(string executable, IEnumerable<string> arguments)
    {
        var builder = new System.Text.StringBuilder(ShellQuote(executable));
        foreach (string argument in arguments)
        {
            builder.Append(' ').Append(ShellQuote(argument));
        }
        return builder.ToString();
    }

    internal static string AppleScriptQuote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
#endif

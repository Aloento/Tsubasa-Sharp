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
    private static readonly TimeSpan HandoffTimeout = TimeSpan.FromMinutes(2);
    private const string CancelledMessage =
        "Elevation was cancelled or denied. TUN mode needs administrator/root privileges; restart the app as administrator or run it with sudo.";

    // Captured from the invoking (non-elevated) process so every privilege prompt forwards the same
    // data directory, independent of the elevated account's profile.
    private readonly string _dataDirectory = AppPaths.DataDirectory;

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
        DesktopElevationHandoff? handoff = null;
        try
        {
            handoff = DesktopElevationHandoff.Create();
            string[] launchArguments = arguments.Concat(handoff.Arguments).ToArray();
            if (OperatingSystem.IsWindows())
                return await RequestWindowsAsync(executable, launchArguments, _dataDirectory, handoff, cancellationToken).ConfigureAwait(false);
            if (OperatingSystem.IsLinux())
                return await RequestLinuxAsync(executable, launchArguments, _dataDirectory, handoff, cancellationToken).ConfigureAwait(false);
            if (OperatingSystem.IsMacOS())
                return await RequestMacOsAsync(executable, launchArguments, _dataDirectory, handoff, cancellationToken).ConfigureAwait(false);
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
        finally
        {
            handoff?.Dispose();
        }
    }

    private static async Task<ElevationRequestResult> RequestWindowsAsync(string executable, string[] arguments, string dataDirectory, DesktopElevationHandoff handoff, CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = DesktopElevationDataPath.BuildWindowsElevationArguments(arguments, dataDirectory),
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            using Process? started = Process.Start(startInfo);
            if (started is null) return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
            // Process.Start returns once UAC has spawned the elevated copy, before its UI is ready.
            // Keep this original window alive until the child opens its main window and signals us.
            bool ready;
            try { ready = await handoff.WaitForReadyAsync(() => started.HasExited, HandoffTimeout, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { TryStopPendingElevation(started); throw; }
            if (ready) return ElevationRequestResult.Success;
            TryStopPendingElevation(started);
            return ElevationRequestResult.Failed(started.HasExited && started.ExitCode != 0 ? CancelledMessage : TunElevationMessages.LaunchFailed);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return ElevationRequestResult.Failed(CancelledMessage);
        }
    }

    private static async Task<ElevationRequestResult> RequestLinuxAsync(string executable, string[] arguments, string dataDirectory, DesktopElevationHandoff handoff, CancellationToken cancellationToken)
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
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        startInfo.ArgumentList.Add("env");
        // pkexec starts with a sanitized environment; forward only the desktop-session variables the
        // elevated GUI must keep in order to talk to the user's display server, plus the invoking
        // user's data directory so the child does not create root-owned state under /root.
        foreach (string entry in DesktopElevationDataPath.BuildLinuxElevationEnvironment(Environment.GetEnvironmentVariable, dataDirectory))
            startInfo.ArgumentList.Add(entry);
        startInfo.ArgumentList.Add(executable);
        foreach (string argument in DesktopElevationDataPath.StripDataDirectoryArguments(arguments))
            startInfo.ArgumentList.Add(argument);
        using Process? child = Process.Start(startInfo);
        if (child is null) return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
        // pkexec stays alive for the lifetime of the elevated GUI, so waiting for this process to exit
        // would keep the original window open for the whole session. Wait for the child's window-ready
        // signal instead; an early exit still means the prompt was dismissed or the child failed to start.
        bool ready;
        try { ready = await handoff.WaitForReadyAsync(() => child.HasExited, HandoffTimeout, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { TryStopPendingElevation(child); throw; }
        if (ready) return ElevationRequestResult.Success;
        // A slow or stalled prompt must not later produce a second interactive window after this
        // parent has already reported failure. Best-effort stop the pending elevated process tree.
        TryStopPendingElevation(child);
        return ElevationRequestResult.Failed(child.HasExited && child.ExitCode != 0 ? CancelledMessage : TunElevationMessages.LaunchFailed);
    }

    private static async Task<ElevationRequestResult> RequestMacOsAsync(string executable, string[] arguments, string dataDirectory, DesktopElevationHandoff handoff, CancellationToken cancellationToken)
    {
        if (!File.Exists("/usr/bin/osascript"))
            return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
        string[] launchArguments = DesktopElevationDataPath.WithDataDirectoryArgument(arguments, dataDirectory);
        string command = "do shell script " + AppleScriptQuote(ShellJoin(executable, launchArguments) + " >/dev/null 2>&1 &") + " with administrator privileges";
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/osascript",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(command);
        ElevationRequestResult prompt = await RunPromptAsync(startInfo, cancellationToken).ConfigureAwait(false);
        if (!prompt.Succeeded) return prompt;
        bool ready = await handoff.WaitForReadyAsync(null, HandoffTimeout, cancellationToken).ConfigureAwait(false);
        return ready ? ElevationRequestResult.Success : ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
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

    private static void TryStopPendingElevation(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or System.Security.SecurityException)
        {
            // The elevated process may already have exited or deny termination from the unelevated caller.
        }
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
        => DesktopElevationDataPath.BuildWindowsArguments(arguments);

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

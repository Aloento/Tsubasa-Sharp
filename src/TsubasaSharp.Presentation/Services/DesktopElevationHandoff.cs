using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.Presentation;

/// <summary>
/// One-shot readiness channel between the non-elevated desktop app and the elevated copy it starts.
/// The parent creates a private temporary directory and a random challenge; the configured handoff
/// switch is stripped from startup arguments. Only after its main window opens does the child write
/// the challenge to ready.txt. The parent waits for that proof instead of closing its own window
/// immediately, so a cancelled or failed elevation leaves the original window usable.
/// </summary>
public sealed class DesktopElevationHandoff : IDisposable
{
    private const string HandoffSwitch = "--tsubasa-elevation-handoff";
    private const string RequestFileName = "request.txt";
    private const string ReadyFileName = "ready.txt";
    internal const int ChallengeLength = 64;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private readonly string _directory;
    private readonly string _challenge;
    private bool _disposed;

    private DesktopElevationHandoff(string directory, string challenge)
    {
        _directory = directory;
        _challenge = challenge;
    }

    /// <summary>Creates a fresh user-private handoff directory and random 256-bit challenge.</summary>
    public static DesktopElevationHandoff Create()
    {
        string directory = Directory.CreateTempSubdirectory("tsubasa-elevation-").FullName;
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(directory, RequestFileName), challenge, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return new DesktopElevationHandoff(directory, challenge);
        }
        catch
        {
            TryDeleteDirectory(directory);
            throw;
        }
    }

    /// <summary>Internal switches that must be appended to the elevated child's public startup arguments.</summary>
    public IReadOnlyList<string> Arguments => new[] { HandoffSwitch, _directory };

    /// <summary>
    /// Removes all handoff switches from child startup arguments and loads the challenge written by
    /// the parent. A missing, malformed or unreadable descriptor produces a null client without
    /// failing startup; the switches are still removed so they never reach Avalonia.
    /// </summary>
    public static string[] ConsumeStartupArguments(IEnumerable<string> arguments, out DesktopElevationHandoffClient? client)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var source = new List<string>(arguments);
        var remaining = new List<string>(source.Count);
        string? handoffDirectory = null;
        for (int i = 0; i < source.Count; i++)
        {
            string argument = source[i];
            if (string.Equals(argument, HandoffSwitch, StringComparison.Ordinal))
            {
                if (i + 1 >= source.Count) continue;
                string candidate = source[i + 1];
                if (candidate.StartsWith('-'))
                {
                    // Keep another handoff switch for the next iteration so all occurrences are
                    // stripped, while unrelated option-like tokens remain ordinary arguments.
                    if (string.Equals(candidate, HandoffSwitch, StringComparison.Ordinal) ||
                        candidate.StartsWith(HandoffSwitch + "=", StringComparison.Ordinal)) continue;
                    i++;
                    remaining.Add(candidate);
                    continue;
                }
                i++;
                handoffDirectory = candidate;
                continue;
            }
            if (argument.StartsWith(HandoffSwitch + "=", StringComparison.Ordinal))
            {
                handoffDirectory = argument[(HandoffSwitch.Length + 1)..];
                continue;
            }
            remaining.Add(argument);
        }
        client = handoffDirectory is null ? null : TryCreateClient(handoffDirectory);
        return remaining.ToArray();
    }

    /// <summary>
    /// Polls for the child's ready signal until it arrives, the optional child process exits, the
    /// timeout elapses, or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public async Task<bool> WaitForReadyAsync(Func<bool>? hasExited, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReady()) return true;
            if (hasExited?.Invoke() == true) return false;
            if (timeout != Timeout.InfiniteTimeSpan && Stopwatch.GetElapsedTime(started) >= timeout) return false;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool IsReady()
    {
        try
        {
            string ready = Path.Combine(_directory, ReadyFileName);
            var info = new FileInfo(ready);
            if (!info.Exists || info.Length != ChallengeLength) return false;
            string? content = File.ReadAllText(ready, Encoding.ASCII).Trim();
            return string.Equals(content, _challenge, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static DesktopElevationHandoffClient? TryCreateClient(string directory)
    {
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!IsSafeLocalDirectory(full)) return null;
            string request = Path.Combine(full, RequestFileName);
            var info = new FileInfo(request);
            if (!info.Exists || info.Length != ChallengeLength) return null;
            string challenge = File.ReadAllText(request, Encoding.ASCII).Trim();
            if (challenge.Length != ChallengeLength || !challenge.All(Uri.IsHexDigit)) return null;
            return new DesktopElevationHandoffClient(full, challenge);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Deletes the temporary handoff directory after the handshake completes or fails.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        TryDeleteDirectory(_directory);
    }

    private static void TryDeleteDirectory(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) { }
    }

    /// <summary>
    /// Rejects UNC paths, symlinks and reparse points for the handoff directory. The check is
    /// repeated by the child immediately before writing its marker, preventing a directory that
    /// was swapped for a link after startup from redirecting the elevated write. This narrows
    /// but cannot eliminate every filesystem race; the marker contains only the random challenge.
    /// </summary>
    internal static bool IsSafeLocalDirectory(string directory)
    {
        try
        {
            if (directory.StartsWith("\\\\", StringComparison.Ordinal) || directory.StartsWith("//", StringComparison.Ordinal))
                return false;
            if (!Directory.Exists(directory)) return false;
            FileAttributes attributes = File.GetAttributes(directory);
            return (attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

/// <summary>Child side of <see cref="DesktopElevationHandoff"/>: writes the one-time ready marker.</summary>
public sealed class DesktopElevationHandoffClient
{
    private const string ReadyFileName = "ready.txt";
    private readonly string _directory;
    private readonly string _challenge;
    private readonly object _gate = new();
    private bool _signaled;

    internal DesktopElevationHandoffClient(string directory, string challenge)
    {
        _directory = directory;
        _challenge = challenge;
    }

    /// <summary>
    /// Attempts to publish readiness atomically; a failed attempt does not latch and may be retried.
    /// IO failures are swallowed so a missing handoff directory can never crash the elevated UI.
    /// </summary>
    public bool TrySignalReady()
    {
        lock (_gate)
        {
            if (_signaled) return true;
            if (!DesktopElevationHandoff.IsSafeLocalDirectory(_directory)) return false;
            string temporary = Path.Combine(_directory, "ready-" + Guid.NewGuid().ToString("N") + ".tmp");
            string marker = Path.Combine(_directory, ReadyFileName);
            try
            {
                File.WriteAllText(temporary, _challenge, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                try
                {
                    // CreateNew semantics first. If a stale marker already exists, only an exact length-
                    // checked match of our challenge is accepted; any other content is stale and is
                    // replaced inside the directory validated above.
                    File.Move(temporary, marker);
                }
                catch (IOException)
                {
                    if (File.Exists(marker))
                    {
                        var existing = new FileInfo(marker);
                        string content = existing.Length == DesktopElevationHandoff.ChallengeLength
                            ? File.ReadAllText(marker, Encoding.ASCII).Trim()
                            : string.Empty;
                        if (string.Equals(content, _challenge, StringComparison.Ordinal))
                        {
                            try { File.Delete(temporary); } catch (Exception) { }
                            _signaled = true;
                            return true;
                        }
                        File.Delete(marker);
                    }
                    else if (EntryExists(marker))
                    {
                        // A directory or symlink named ready.txt can never be a valid readiness
                        // proof. It lives only in this private handoff directory, so remove that
                        // unexpected entry rather than letting it block every retry forever.
                        if ((File.GetAttributes(marker) & FileAttributes.Directory) != 0)
                            Directory.Delete(marker, recursive: true);
                        else
                            File.Delete(marker);
                    }
                    File.Move(temporary, marker);
                }
                _signaled = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                try { File.Delete(temporary); } catch (Exception) { }
                return false;
            }
        }
    }

    private static bool EntryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}

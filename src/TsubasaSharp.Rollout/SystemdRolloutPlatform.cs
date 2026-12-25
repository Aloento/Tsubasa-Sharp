using System.Diagnostics;

namespace TsubasaSharp.Rollout;

/// <summary>Result of one external command executed by the systemd adapter.</summary>
public sealed record RolloutCommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs an external command with an explicit argument list (never through a shell). Implementations must kill the process when the token is cancelled.</summary>
public interface IRolloutCommandRunner
{
    Task<RolloutCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

/// <summary>Default command runner built on <see cref="ProcessStartInfo.ArgumentList"/>; redirects both output streams and kills the process tree on cancellation.</summary>
public sealed class ProcessRolloutCommandRunner : IRolloutCommandRunner
{
    public async Task<RolloutCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"The process '{fileName}' could not be started.");
        }

        var standardOutput = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var standardError = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using (cancellationToken.Register(static state =>
        {
            var target = (Process)state!;
            try
            {
                if (!target.HasExited)
                {
                    target.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
            }
        }, process))
        {
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        return new RolloutCommandResult(process.ExitCode, await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
    }
}

/// <summary>Settings for <see cref="SystemdRolloutPlatform"/>.</summary>
public sealed record SystemdRolloutOptions
{
    /// <summary>The systemd unit to stop and start, for example <c>tsubasa-sharp.service</c>. The unit itself must resolve the active payload (for example through a stable launcher that reads the rollout state).</summary>
    public required string UnitName { get; init; }

    /// <summary>Relative path (below each payload directory) of the launcher that must exist after extraction; usually the same file as <see cref="RolloutOptions.RequiredPayloadFiles"/>.</summary>
    public required string ExecutableRelativePath { get; init; }

    /// <summary>Path or name of the systemctl executable. Default <c>systemctl</c>.</summary>
    public string SystemctlPath { get; init; } = "systemctl";

    /// <summary>Upper bound for each systemctl command. Default 60 seconds.</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Optional absolute path of a stable symbolic link (for example <c>/opt/tsubasa/current</c>). When set,
    /// <see cref="SystemdRolloutPlatform.StartAsync"/> atomically points the link at <see cref="ReleaseTarget.PayloadDirectory"/>
    /// before running <c>systemctl start</c>, so a unit whose ExecStart uses <c>current/tsubasa-sharp</c> follows the release.
    /// The link is replaced when it already points elsewhere; pointing it at its current target is a no-op. A real directory or
    /// file at this path is never replaced. The path must be absolute, must not be a filesystem root and must be outside the
    /// releases, backups, staging and ledger paths. Null disables link management (the default) and changes nothing.
    /// </summary>
    public string? ActiveSymlinkPath { get; init; }
}

/// <summary>
/// A compact systemd-backed service seam. It runs <c>systemctl cat UNIT</c> and the artifact existence check during
/// preflight, <c>systemctl stop UNIT</c> to drain, <c>systemctl start UNIT</c> to start, and
/// <c>systemctl is-active --quiet UNIT</c> plus an optional injected probe for health. When <see cref="SystemdRolloutOptions.ActiveSymlinkPath"/>
/// is set, <see cref="StartAsync"/> atomically repoints that stable link at the target payload before starting the unit;
/// a rollback start therefore repoints it back to the previous release. It does not edit unit files, manage privileges or install itself.
/// </summary>
public sealed class SystemdRolloutPlatform : IRolloutPlatform
{
    private readonly SystemdRolloutOptions _options;
    private readonly IRolloutCommandRunner _runner;
    private readonly Func<RolloutHealthContext, CancellationToken, Task<RolloutHealthDecision>>? _healthProbe;
    private readonly IActiveReleaseLinkSwitcher _linkSwitcher;

    public SystemdRolloutPlatform(
        SystemdRolloutOptions options,
        IRolloutCommandRunner? runner = null,
        Func<RolloutHealthContext, CancellationToken, Task<RolloutHealthDecision>>? healthProbe = null)
        : this(options, runner, healthProbe, new SymbolicLinkActiveReleaseLinkSwitcher())
    {
    }

    internal SystemdRolloutPlatform(
        SystemdRolloutOptions options,
        IRolloutCommandRunner? runner,
        Func<RolloutHealthContext, CancellationToken, Task<RolloutHealthDecision>>? healthProbe,
        IActiveReleaseLinkSwitcher linkSwitcher)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(linkSwitcher);
        if (string.IsNullOrEmpty(options.UnitName) || options.UnitName.Length > 128 || options.UnitName[0] == '-' ||
            !options.UnitName.All(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '_' or ':' or '-'))
        {
            throw new ArgumentException("UnitName must be a plain systemd unit name such as tsubasa-sharp.service.", nameof(options));
        }

        if (!PathRules.TryValidateRelativeFilePath(options.ExecutableRelativePath, out var normalized, out var pathError) ||
            !string.Equals(normalized, options.ExecutableRelativePath, StringComparison.Ordinal))
        {
            throw new ArgumentException("ExecutableRelativePath must be a canonical relative file path: " + pathError + ".", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.SystemctlPath))
        {
            throw new ArgumentException("SystemctlPath must not be empty.", nameof(options));
        }

        if (options.CommandTimeout <= TimeSpan.Zero || options.CommandTimeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentException("CommandTimeout must be positive and at most ten minutes.", nameof(options));
        }

        string? activeLinkPath = null;
        if (options.ActiveSymlinkPath is not null)
        {
            if (string.IsNullOrWhiteSpace(options.ActiveSymlinkPath) || !Path.IsPathFullyQualified(options.ActiveSymlinkPath))
            {
                throw new ArgumentException("ActiveSymlinkPath must be an absolute path when specified.", nameof(options));
            }

            try
            {
                activeLinkPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.ActiveSymlinkPath));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException("ActiveSymlinkPath must be a valid absolute path: " + ex.Message, nameof(options));
            }

            var root = Path.GetPathRoot(activeLinkPath);
            if (string.Equals(activeLinkPath, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new ArgumentException("ActiveSymlinkPath must not be a filesystem root.", nameof(options));
            }
        }

        _options = activeLinkPath is null ? options : options with { ActiveSymlinkPath = activeLinkPath };
        _runner = runner ?? new ProcessRolloutCommandRunner();
        _healthProbe = healthProbe;
        _linkSwitcher = linkSwitcher;
    }

    public async Task<RolloutPreflightDecision> PreflightAsync(RolloutPreflightContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Operation == RolloutOperationKind.Upgrade)
        {
            if (string.IsNullOrEmpty(context.Target.ArtifactPath) || !File.Exists(context.Target.ArtifactPath))
            {
                return RolloutPreflightDecision.Reject("The release artifact file does not exist.");
            }
        }

        if (!Directory.Exists(context.Layout.RootDirectory))
        {
            return RolloutPreflightDecision.Reject("The rollout root directory does not exist.");
        }

        var unit = await RunSystemctlAsync(["cat", _options.UnitName], cancellationToken).ConfigureAwait(false);
        if (unit.ExitCode != 0)
        {
            return RolloutPreflightDecision.Reject($"The systemd unit '{_options.UnitName}' is not available: {Summarize(unit)}");
        }

        return RolloutPreflightDecision.Allow;
    }

    public async Task DrainAsync(RolloutDrainContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = await RunSystemctlAsync(["stop", _options.UnitName], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"systemctl stop {_options.UnitName} failed with exit code {result.ExitCode}: {Summarize(result)}");
        }
    }

    public async Task StartAsync(RolloutStartContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_options.ActiveSymlinkPath is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payloadDirectory = ResolveActiveLinkTarget(context);
            _linkSwitcher.PointTo(_options.ActiveSymlinkPath, payloadDirectory);
            cancellationToken.ThrowIfCancellationRequested();
        }

        var result = await RunSystemctlAsync(["start", _options.UnitName], cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"systemctl start {_options.UnitName} failed with exit code {result.ExitCode}: {Summarize(result)}");
        }
    }

    public async Task<RolloutHealthDecision> HealthCheckAsync(RolloutHealthContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = await RunSystemctlAsync(["is-active", "--quiet", _options.UnitName], cancellationToken).ConfigureAwait(false);
        if (active.ExitCode != 0)
        {
            return RolloutHealthDecision.Unhealthy($"The systemd unit '{_options.UnitName}' is not active (systemctl exit code {active.ExitCode}).");
        }

        if (_healthProbe is null)
        {
            return RolloutHealthDecision.Ok;
        }

        try
        {
            var decision = await _healthProbe(context, cancellationToken).ConfigureAwait(false);
            return decision.IsHealthy ? RolloutHealthDecision.Ok : RolloutHealthDecision.Unhealthy(decision.Detail ?? "The injected health probe reported an unhealthy release.");
        }
        catch (Exception ex)
        {
            return RolloutHealthDecision.Unhealthy("The injected health probe failed: " + ex.Message);
        }
    }

    private async Task<RolloutCommandResult> RunSystemctlAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.CommandTimeout);
        try
        {
            return await _runner.RunAsync(_options.SystemctlPath, arguments, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The command '{_options.SystemctlPath} {string.Join(' ', arguments)}' did not finish within {_options.CommandTimeout}.");
        }
    }

    private static string Summarize(RolloutCommandResult result)
    {
        var text = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        text = text.Trim();
        if (text.Length == 0)
        {
            return "no output";
        }

        return text.Length <= 400 ? text : text[..400] + "...";
    }

    private string ResolveActiveLinkTarget(RolloutStartContext context)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.IsNullOrWhiteSpace(context.Target.PayloadDirectory) || !Path.IsPathFullyQualified(context.Target.PayloadDirectory) ||
            string.IsNullOrWhiteSpace(context.Layout.RootDirectory) || !Path.IsPathFullyQualified(context.Layout.RootDirectory))
        {
            throw new InvalidOperationException("ActiveSymlinkPath requires absolute Target.PayloadDirectory and Layout.RootDirectory paths.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.Layout.RootDirectory));
        var payload = Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.Target.PayloadDirectory));
        if (string.Equals(payload, root, comparison) || !IsStrictlyInside(payload, root, comparison))
        {
            throw new InvalidOperationException("Target.PayloadDirectory must be a release directory inside Layout.RootDirectory when ActiveSymlinkPath is configured.");
        }

        if (!Directory.Exists(payload))
        {
            throw new InvalidOperationException("Target.PayloadDirectory does not exist; the active release link was not changed.");
        }

        var linkPath = _options.ActiveSymlinkPath!;
        if (string.Equals(linkPath, root, comparison) ||
            IsSameOrInside(linkPath, context.Layout.ReleasesDirectory, comparison) ||
            IsSameOrInside(linkPath, context.Layout.StagingDirectory, comparison) ||
            IsSameOrInside(linkPath, context.Layout.BackupsDirectory, comparison) ||
            IsSameOrInside(context.Layout.StateFilePath, linkPath, comparison) ||
            IsSameOrInside(context.Layout.TransactionFilePath, linkPath, comparison) ||
            IsSameOrInside(context.Layout.LockFilePath, linkPath, comparison))
        {
            throw new InvalidOperationException("ActiveSymlinkPath must not be the rollout root or overlap the ledger, lock, releases, backups or staging paths.");
        }

        var parent = Path.GetDirectoryName(linkPath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new InvalidOperationException("The parent directory of ActiveSymlinkPath does not exist; the active release link was not changed.");
        }

        return payload;
    }

    private static bool IsSameOrInside(string candidate, string directory, StringComparison comparison)
    {
        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(normalizedCandidate, normalizedDirectory, comparison))
        {
            return true;
        }

        var prefix = normalizedDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedDirectory
            : normalizedDirectory + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, comparison);
    }

    private static bool IsStrictlyInside(string candidate, string directory, StringComparison comparison)
    {
        var prefix = directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, comparison) && !string.Equals(candidate, directory, comparison);
    }
}

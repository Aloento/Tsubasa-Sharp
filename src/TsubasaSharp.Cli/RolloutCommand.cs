using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using TsubasaSharp.Rollout;

namespace TsubasaSharp.Cli;

internal sealed record RolloutCliOptions(
    string Command,
    bool Json,
    string Root,
    string PublicKeyFile,
    string KeyId,
    string RuntimeId,
    string UnitName,
    string ExecutableRelativePath,
    string SystemctlPath,
    string? ActiveSymlinkPath,
    string? HealthStateFile,
    TimeSpan HealthTimeout,
    string? ManifestPath,
    string? ArtifactDirectory,
    string? ExpectedVersion,
    string? ReleaseDirectory);

/// <summary>Offline signed-manifest upgrade, rollback, recovery, bootstrap and ledger inspection.</summary>
internal static class RolloutCommand
{
    public const string ResultSchema = "tsubasa-sharp.rollout";
    public const string StatusSchema = "tsubasa-sharp.rollout.status";
    public const string ErrorSchema = "tsubasa-sharp.rollout.error";
    public const int SchemaVersion = 1;

    public static string DefaultRootDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrEmpty(common)) common = AppContext.BaseDirectory;
            return Path.Combine(common, "TsubasaSharp", "rollout");
        }
        return "/var/lib/tsubasa-sharp/rollout";
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage:");
        writer.WriteLine("  tsubasa-sharp upgrade --manifest PATH --artifact-dir DIR [--version SEMVER] [deployment options] [--json]");
        writer.WriteLine("  tsubasa-sharp rollback [deployment options] [--json]");
        writer.WriteLine("  tsubasa-sharp rollout recover [deployment options] [--json]");
        writer.WriteLine("  tsubasa-sharp rollout bootstrap --version SEMVER --release-dir DIR [deployment options] [--json]");
        writer.WriteLine("  tsubasa-sharp rollout status [--root DIR] [--json]");
        writer.WriteLine("");
        writer.WriteLine("Deployment options:");
        writer.WriteLine("  --root DIR             Rollout ledger/releases root (default " + DefaultRootDirectory() + ").");
        writer.WriteLine("  --public-key FILE      Trusted ECDSA P-256 release public key, SubjectPublicKeyInfo PEM (default /etc/tsubasa-sharp/release-public.pem).");
        writer.WriteLine("  --key-id ID            Key id that must match the manifest signature (default release).");
        writer.WriteLine("  --runtime-id RID       Required release runtime identifier (default this binary's RID).");
        writer.WriteLine("  --unit NAME            systemd unit to stop/start/check (default tsubasa-sharp.service).");
        writer.WriteLine("  --executable REL       Required payload file relative to the release root (default tsubasa-sharp).");
        writer.WriteLine("  --systemctl PATH       systemctl executable to invoke (default systemctl).");
        writer.WriteLine("  --current-link PATH    Stable symlink re-pointed to the active release before systemctl start; 'none' disables (default /usr/local/lib/tsubasa-sharp/current on Linux).");
        writer.WriteLine("  --health-state-file PATH  Service state file that must show a recent running matching PID; 'none' uses systemd is-active only (default " + StatusCommand.DefaultStateFilePath() + ").");
        writer.WriteLine("  --health-timeout SECONDS  Wait for that state file after start, 1..120 (default 15).");
        writer.WriteLine("  --json                 Print one secret-free JSON object; errors use schema tsubasa-sharp.rollout.error.");
        writer.WriteLine("");
        writer.WriteLine("upgrade verifies the signed manifest and artifact digest before extraction; rollback uses the retained previous release.");
        writer.WriteLine("Both drain, back up, switch, start and health-check; automatic recovery returns the old release to service or reports RollbackFailed honestly.");
        writer.WriteLine("bootstrap seeds an empty rollout root from an already installed local payload; it is an explicit local trust-root operation and refuses to overwrite state.");
        writer.WriteLine("The systemd unit must resolve the active release (for example ExecStart=/usr/local/lib/tsubasa-sharp/current/tsubasa-sharp);");
        writer.WriteLine("--current-link defaults to that stable symlink. Rollback consumes the previous target; a failed upgrade keeps it for another rollback attempt.");
        writer.WriteLine("Exit codes: 0 succeeded or already active; 1 failed, rolled back, rollback failed or cancelled; 2 usage error.");
        writer.WriteLine("Exit 1 with status rolledBack means the previous release was restored and healthy; inspect status, failureCode and recovery in JSON.");
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        Func<RolloutCliOptions, IRolloutPlatform>? platformFactory = null,
        CancellationToken cancellationToken = default)
    {
        if (args.Length > 0 && CommandLine.HasHelpFlag(args.AsSpan()))
        {
            WriteHelp(stdout);
            return 0;
        }
        RolloutCliOptions options;
        try
        {
            options = Parse(args);
        }
        catch (CommandLineException ex)
        {
            stderr.WriteLine($"tsubasa-sharp: {ex.Message}");
            stderr.WriteLine("Try 'tsubasa-sharp upgrade --help' or 'tsubasa-sharp rollout --help'.");
            return 2;
        }

        try
        {
            return await ExecuteAsync(options, stdout, platformFactory, cancellationToken).ConfigureAwait(false);
        }
        catch (CliOperationException ex)
        {
            WriteOperationalError(options, stdout, stderr, ex.Code, ex.Message);
            return 1;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            WriteOperationalError(options, stdout, stderr, "E_ROLLOUT_CANCELLED", "The rollout operation was cancelled before it completed; inspect 'rollout status' and 'rollout recover'.");
            return 1;
        }
    }

    private static async Task StartBootstrappedReleaseAsync(
        RolloutLayout layout,
        IRolloutPlatform platform,
        RolloutState state,
        CancellationToken cancellationToken)
    {
        if (state.ActiveReleaseId is null || state.ActiveVersion is null || state.ActiveSha256 is null ||
            !SemanticVersion.TryParse(state.ActiveVersion, out SemanticVersion version))
        {
            throw new CliOperationException("E_ROLLOUT_STATE_CORRUPT", "The bootstrapped ledger does not name a valid active release.");
        }
        ReleaseTarget target = new()
        {
            ReleaseId = state.ActiveReleaseId,
            Version = version,
            Sha256 = state.ActiveSha256,
            PayloadDirectory = layout.GetReleaseDirectory(state.ActiveReleaseId),
        };
        RolloutStartContext start = new()
        {
            Operation = RolloutOperationKind.Bootstrap,
            Layout = layout,
            Target = target,
            IsRecovery = false,
        };
        RolloutHealthContext health = new()
        {
            Operation = RolloutOperationKind.Bootstrap,
            Layout = layout,
            Target = target,
            IsRecovery = false,
        };
        try
        {
            await platform.StartAsync(start, cancellationToken).ConfigureAwait(false);
            RolloutHealthDecision decision = await platform.HealthCheckAsync(health, cancellationToken).ConfigureAwait(false);
            if (!decision.IsHealthy)
            {
                throw new CliOperationException("E_ROLLOUT_BOOTSTRAP_UNHEALTHY", $"The bootstrapped release {state.ActiveVersion} was started but its health check failed: {decision.Detail ?? "unhealthy"}. The ledger records it as active; fix the service and rerun 'rollout bootstrap' to start and check it again.");
            }
        }
        catch (CliOperationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new CliOperationException("E_ROLLOUT_BOOTSTRAP_CANCELLED", $"The bootstrapped release {state.ActiveVersion} is recorded as active but starting or checking it was cancelled; rerun 'rollout bootstrap' or inspect the service.");
        }
        catch (Exception ex)
        {
            // Keep the CLI boundary structured for whatever the platform throws: a missing
            // systemctl is a Win32Exception, permission failures are UnauthorizedAccessException,
            // and injected or custom platforms may use other types. The bootstrap ledger stays active.
            throw new CliOperationException("E_ROLLOUT_BOOTSTRAP_START_FAILED", $"The bootstrapped release {state.ActiveVersion} is recorded as active but could not be started or checked: {ex.Message} Rerun 'rollout bootstrap' after fixing the service.");
        }
    }

    private static void WriteOperationalError(RolloutCliOptions options, TextWriter stdout, TextWriter stderr, string code, string message)
    {
        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", ErrorSchema);
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", false);
                writer.WriteString("code", code);
                writer.WriteString("message", message);
                writer.WriteNumber("exitCode", 1);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stderr.WriteLine($"tsubasa-sharp: {code}: {message}");
        }
    }

    private static async Task<int> ExecuteAsync(
        RolloutCliOptions options,
        TextWriter stdout,
        Func<RolloutCliOptions, IRolloutPlatform>? platformFactory,
        CancellationToken cancellationToken)
    {
        if (options.Command == "status")
            return await ExecuteStatusAsync(options, stdout, cancellationToken).ConfigureAwait(false);

        // Bootstrap is a local trust-root operation on a payload already installed by the local admin;
        // it verifies no manifest and therefore must not demand that the release public key exist yet.
        ReleaseTrustStore trust;
        if (options.Command == "bootstrap")
        {
            using ECDsa ephemeral = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            trust = new ReleaseTrustStore(ReleaseVerificationKey.FromKey(options.KeyId, ephemeral));
        }
        else
        {
            trust = LoadTrust(options);
        }
        RolloutLayout layout = new(options.Root);
        RolloutOptions rolloutOptions;
        try
        {
            rolloutOptions = new RolloutOptions
            {
                RuntimeIdentifier = options.RuntimeId,
                RequiredPayloadFiles = [options.ExecutableRelativePath],
            };
        }
        catch (ArgumentException ex)
        {
            throw new CliOperationException("E_ROLLOUT_OPTIONS_INVALID", ex.Message);
        }

        IRolloutPlatform platform;
        try
        {
            platform = (platformFactory ?? CreateSystemdPlatform)(options);
        }
        catch (ArgumentException ex)
        {
            throw new CliOperationException("E_ROLLOUT_OPTIONS_INVALID", ex.Message);
        }

        RolloutOrchestrator orchestrator;
        try
        {
            orchestrator = new RolloutOrchestrator(layout, platform, trust, rolloutOptions);
        }
        catch (ArgumentException ex)
        {
            throw new CliOperationException("E_ROLLOUT_OPTIONS_INVALID", ex.Message);
        }

        if (options.Command == "upgrade" && options.ExpectedVersion is not null)
            VerifyExpectedVersion(options, trust);

        RolloutResult result;
        try
        {
            result = options.Command switch
            {
                "upgrade" => await orchestrator.UpgradeAsync(new UpgradeRequest
                {
                    ManifestFilePath = options.ManifestPath!,
                    ArtifactDirectory = options.ArtifactDirectory!,
                }, cancellationToken).ConfigureAwait(false),
                "rollback" => await orchestrator.RollbackAsync(cancellationToken).ConfigureAwait(false),
                "recover" => await orchestrator.RecoverAsync(cancellationToken).ConfigureAwait(false),
                "bootstrap" => await orchestrator.BootstrapAsync(new BootstrapRequest
                {
                    Version = options.ExpectedVersion!,
                    PayloadDirectory = options.ReleaseDirectory!,
                }, cancellationToken).ConfigureAwait(false),
                _ => throw new InvalidOperationException("unknown rollout command"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new CliOperationException("E_ROLLOUT_CANCELLED", "The rollout operation was cancelled before activation; rerun it or inspect 'rollout status'.");
        }

        if (options.Command == "bootstrap" && result.IsSuccess)
            await StartBootstrappedReleaseAsync(layout, platform, result.State, cancellationToken).ConfigureAwait(false);

        int exitCode = result.IsSuccess ? 0 : 1;
        string healthMode = platformFactory is not null ? "injected" : options.HealthStateFile is null ? "systemd-active-only" : "service-state-file";
        if (options.Json)
            stdout.WriteLine(CliJson.Write(writer => WriteResultJson(writer, result, exitCode, healthMode)));
        else
            WriteResultText(stdout, result, healthMode);
        return exitCode;
    }

    private static async Task<int> ExecuteStatusAsync(RolloutCliOptions options, TextWriter stdout, CancellationToken cancellationToken)
    {
        RolloutLayout layout = new(options.Root);
        RolloutState state;
        try
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            ReleaseTrustStore trust = new(ReleaseVerificationKey.FromKey("status-reader", key));
            RolloutOptions rolloutOptions = new()
            {
                RuntimeIdentifier = options.RuntimeId,
                RequiredPayloadFiles = [options.ExecutableRelativePath],
            };
            RolloutOrchestrator orchestrator = new(layout, new UnusedRolloutPlatform(), trust, rolloutOptions);
            state = await orchestrator.GetStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RolloutStateException ex)
        {
            throw new CliOperationException("E_ROLLOUT_STATE_CORRUPT", ex.Message);
        }
        catch (ArgumentException ex)
        {
            throw new CliOperationException("E_ROLLOUT_OPTIONS_INVALID", ex.Message);
        }

        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", StatusSchema);
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WriteString("root", layout.RootDirectory);
                writer.WriteBoolean("initialized", state.ActiveReleaseId is not null);
                WriteStateJson(writer, state);
                writer.WriteNumber("exitCode", 0);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine($"rollout: status={(state.PendingTransactionId is null ? (state.ActiveReleaseId is null ? "empty" : "active") : "pending")}");
            stdout.WriteLine($"active: {state.ActiveVersion ?? "(none)"}");
            stdout.WriteLine($"activeReleaseId: {state.ActiveReleaseId ?? "(none)"}");
            stdout.WriteLine($"previous: {state.PreviousVersion ?? "(none)"}");
            stdout.WriteLine($"pendingTransactionId: {state.PendingTransactionId ?? "(none)"} generation={state.Generation}");
        }
        return 0;
    }

    private static ReleaseTrustStore LoadTrust(RolloutCliOptions options)
    {
        string pem;
        try
        {
            pem = File.ReadAllText(options.PublicKeyFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CliOperationException("E_ROLLOUT_KEY_UNREADABLE", $"The release public key '{options.PublicKeyFile}' could not be read.");
        }
        try
        {
            return new ReleaseTrustStore(new ReleaseVerificationKey(options.KeyId, pem));
        }
        catch (ArgumentException ex)
        {
            throw new CliOperationException("E_ROLLOUT_KEY_INVALID", ex.Message);
        }
    }

    private static void VerifyExpectedVersion(RolloutCliOptions options, ReleaseTrustStore trust)
    {
        if (!SemanticVersion.TryParse(options.ExpectedVersion, out SemanticVersion expected))
            throw new CliOperationException("E_ROLLOUT_VERSION_INVALID", "--version must be a strict SemVer 2.0.0 string.");
        string json;
        try
        {
            FileInfo info = new(options.ManifestPath!);
            if (!info.Exists)
                throw new CliOperationException("E_ROLLOUT_MANIFEST_UNREADABLE", "The release manifest file does not exist.");
            if (info.Length > ReleaseManifestVerifier.DefaultMaxManifestBytes)
                throw new CliOperationException("E_ROLLOUT_MANIFEST_REJECTED", "The release manifest exceeds the supported size; nothing was changed.");
            json = File.ReadAllText(options.ManifestPath!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CliOperationException("E_ROLLOUT_MANIFEST_UNREADABLE", "The release manifest file could not be read; nothing was changed.");
        }
        VerifiedReleaseManifest verified;
        try
        {
            verified = ReleaseManifestVerifier.Verify(json, trust);
        }
        catch (ReleaseManifestException ex)
        {
            throw new CliOperationException("E_ROLLOUT_MANIFEST_REJECTED", $"The release manifest was rejected ({ex.Error}); nothing was changed.");
        }
        if (verified.Manifest.Version != expected)
            throw new CliOperationException("E_ROLLOUT_VERSION_MISMATCH", $"The verified manifest version {verified.Manifest.Version} does not match the requested version {expected}; nothing was changed.");
    }

    private static IRolloutPlatform CreateSystemdPlatform(RolloutCliOptions options)
    {
        Func<RolloutHealthContext, CancellationToken, Task<RolloutHealthDecision>>? healthProbe = options.HealthStateFile is { } stateFile
            ? (context, token) => ProbeHealthAsync(stateFile, options.HealthTimeout, token)
            : null;
        SystemdRolloutOptions systemdOptions = new()
        {
            UnitName = options.UnitName,
            ExecutableRelativePath = options.ExecutableRelativePath,
            SystemctlPath = options.SystemctlPath,
            ActiveSymlinkPath = options.ActiveSymlinkPath,
        };
        return new SystemdRolloutPlatform(systemdOptions, healthProbe: healthProbe);
    }

    internal static async Task<RolloutHealthDecision> ProbeHealthAsync(string stateFile, TimeSpan timeout, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        string detail = "no state observed";
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StatusReport report = StatusCommand.BuildReport(new StatusOptions(false, stateFile), DateTimeOffset.UtcNow);
            if (!report.Stale && report.State == "running")
                return RolloutHealthDecision.Ok;
            detail = $"state={report.State}, reason={report.Reason}";
            if (DateTimeOffset.UtcNow >= deadline) break;
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
        return RolloutHealthDecision.Unhealthy($"The service state file '{stateFile}' did not confirm a recent running service with a matching process within {timeout.TotalSeconds:0}s ({detail}).");
    }

    private static void WriteResultJson(Utf8JsonWriter writer, RolloutResult result, int exitCode, string healthMode)
    {
        writer.WriteStartObject();
        writer.WriteString("schema", ResultSchema);
        writer.WriteNumber("v", SchemaVersion);
        writer.WriteBoolean("ok", result.IsSuccess);
        writer.WriteNumber("exitCode", exitCode);
        writer.WriteString("operation", JsonNamingPolicy.CamelCase.ConvertName(result.Operation.ToString()));
        writer.WriteString("status", JsonNamingPolicy.CamelCase.ConvertName(result.Status.ToString()));
        WriteNullableString(writer, "failedStage", result.FailedStage is { } stage ? JsonNamingPolicy.CamelCase.ConvertName(stage.ToString()) : null);
        WriteNullableString(writer, "failureCode", result.FailureCode is { } code ? JsonNamingPolicy.CamelCase.ConvertName(code.ToString()) : null);
        WriteNullableString(writer, "manifestError", result.ManifestError is { } error ? JsonNamingPolicy.CamelCase.ConvertName(error.ToString()) : null);
        WriteNullableString(writer, "detail", result.Detail);
        WriteNullableString(writer, "targetReleaseId", result.TargetReleaseId);
        WriteNullableString(writer, "targetVersion", result.TargetVersion);
        writer.WriteString("healthProbe", healthMode);
        writer.WritePropertyName("state");
        writer.WriteStartObject();
        WriteStateJson(writer, result.State);
        writer.WriteEndObject();
        writer.WritePropertyName("recovery");
        if (result.Recovery is { } recovery)
        {
            writer.WriteStartObject();
            writer.WriteString("outcome", JsonNamingPolicy.CamelCase.ConvertName(recovery.Outcome.ToString()));
            WriteNullableString(writer, "releaseId", recovery.ReleaseId);
            WriteNullableString(writer, "version", recovery.Version);
            WriteNullableString(writer, "detail", recovery.Detail);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNullValue();
        }
        writer.WritePropertyName("warnings");
        writer.WriteStartArray();
        foreach (string warning in result.Warnings)
            writer.WriteStringValue(warning);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteStateJson(Utf8JsonWriter writer, RolloutState state)
    {
        WriteNullableString(writer, "activeReleaseId", state.ActiveReleaseId);
        WriteNullableString(writer, "activeVersion", state.ActiveVersion);
        WriteNullableString(writer, "activeSha256", state.ActiveSha256);
        WriteNullableString(writer, "previousReleaseId", state.PreviousReleaseId);
        WriteNullableString(writer, "previousVersion", state.PreviousVersion);
        WriteNullableString(writer, "previousSha256", state.PreviousSha256);
        WriteNullableString(writer, "pendingTransactionId", state.PendingTransactionId);
        writer.WriteNumber("generation", state.Generation);
        writer.WriteString("updatedAt", state.UpdatedAt == default ? null : CliJson.UtcTimestamp(state.UpdatedAt));
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static void WriteResultText(TextWriter writer, RolloutResult result, string healthMode)
    {
        writer.WriteLine($"rollout: {JsonNamingPolicy.CamelCase.ConvertName(result.Operation.ToString())} status={JsonNamingPolicy.CamelCase.ConvertName(result.Status.ToString())}");
        if (result.TargetVersion is not null) writer.WriteLine($"target: {result.TargetVersion}");
        writer.WriteLine($"active: {result.State.ActiveVersion ?? "(none)"}");
        writer.WriteLine($"previous: {result.State.PreviousVersion ?? "(none)"}");
        if (result.FailureCode is { } code) writer.WriteLine($"failure: stage={result.FailedStage} code={JsonNamingPolicy.CamelCase.ConvertName(code.ToString())}");
        if (result.ManifestError is { } manifestError) writer.WriteLine($"manifestError: {JsonNamingPolicy.CamelCase.ConvertName(manifestError.ToString())}");
        if (result.Detail is not null) writer.WriteLine($"detail: {result.Detail}");
        if (result.Recovery is { } recovery) writer.WriteLine($"recovery: {JsonNamingPolicy.CamelCase.ConvertName(recovery.Outcome.ToString())} version={recovery.Version ?? "(none)"} {recovery.Detail}");
        foreach (string warning in result.Warnings) writer.WriteLine($"warning: {warning}");
        if (healthMode != "service-state-file") writer.WriteLine($"health: {healthMode}");
    }

    private static RolloutCliOptions Parse(string[] args)
    {
        if (args.Length == 0) throw new CommandLineException("rollout requires a command: upgrade, rollback, recover, bootstrap or status");
        string command = args[0];
        if (command is not ("upgrade" or "rollback" or "recover" or "bootstrap" or "status"))
            throw new CommandLineException($"unknown rollout command '{command}'");

        bool json = false;
        string? root = null;
        string? publicKey = null;
        string? keyId = null;
        string? runtimeId = null;
        string? unit = null;
        string? executable = null;
        string? systemctl = null;
        string? currentLink = null;
        bool currentLinkSpecified = false;
        string? healthStateFile = null;
        bool healthStateFileSpecified = false;
        int healthTimeoutSeconds = 15;
        string? manifest = null;
        string? artifactDirectory = null;
        string? expectedVersion = null;
        string? releaseDirectory = null;

        for (int i = 1; i < args.Length; i++)
        {
            string raw = args[i];
            int equals = raw.IndexOf('=');
            string name = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {name} requires a value");
                return args[++i];
            }
            switch (name)
            {
                case "--json":
                    if (inline is not null) throw new CommandLineException("--json takes no value");
                    json = true;
                    break;
                case "--root":
                    root = NormalizePath(TakeValue(), name);
                    break;
                case "--public-key":
                    publicKey = NormalizePath(TakeValue(), name);
                    break;
                case "--key-id":
                    keyId = TakeValue();
                    break;
                case "--runtime-id":
                    runtimeId = TakeValue();
                    break;
                case "--unit":
                    unit = TakeValue();
                    break;
                case "--executable":
                    executable = TakeValue();
                    break;
                case "--systemctl":
                    systemctl = TakeValue();
                    break;
                case "--current-link":
                    string linkValue = TakeValue();
                    currentLinkSpecified = true;
                    currentLink = linkValue == "none" ? null : NormalizePath(linkValue, name);
                    break;
                case "--health-state-file":
                    string healthValue = TakeValue();
                    healthStateFileSpecified = true;
                    healthStateFile = healthValue == "none" ? null : NormalizePath(healthValue, name);
                    break;
                case "--health-timeout":
                    if (!int.TryParse(TakeValue(), out healthTimeoutSeconds) || healthTimeoutSeconds is < 1 or > 120)
                        throw new CommandLineException("--health-timeout must be an integer from 1 to 120 seconds");
                    break;
                case "--manifest":
                    manifest = NormalizePath(TakeValue(), name);
                    break;
                case "--artifact-dir":
                    artifactDirectory = NormalizePath(TakeValue(), name);
                    break;
                case "--version":
                    expectedVersion = TakeValue();
                    break;
                case "--release-dir":
                    releaseDirectory = NormalizePath(TakeValue(), name);
                    break;
                default:
                    throw new CommandLineException(name.StartsWith('-')
                        ? $"unknown option '{name}' for rollout {command}"
                        : $"unexpected argument for rollout {command}");
            }
        }

        if (command == "upgrade" && (manifest is null || artifactDirectory is null))
            throw new CommandLineException("upgrade requires --manifest PATH and --artifact-dir DIR");
        if (command == "bootstrap" && (expectedVersion is null || releaseDirectory is null))
            throw new CommandLineException("rollout bootstrap requires --version SEMVER and --release-dir DIR");
        if (command != "upgrade" && (manifest is not null || artifactDirectory is not null))
            throw new CommandLineException("--manifest and --artifact-dir are only valid for upgrade");
        if (command != "bootstrap" && releaseDirectory is not null)
            throw new CommandLineException("--release-dir is only valid for rollout bootstrap");
        if (command is not ("upgrade" or "bootstrap") && expectedVersion is not null)
            throw new CommandLineException("--version is only valid for upgrade (expected version) or rollout bootstrap");
        if (expectedVersion is not null && expectedVersion.Length == 0)
            throw new CommandLineException("--version requires a non-empty value");

        string rootPath = root ?? NormalizePath(DefaultRootDirectory(), "--root");
        if (command == "status")
        {
            return new RolloutCliOptions(command, json, rootPath, string.Empty, string.Empty, runtimeId ?? CliProductInfo.RuntimeIdentifier,
                string.Empty, "tsubasa-sharp", string.Empty, null, null, TimeSpan.FromSeconds(15), null, null, null, null);
        }

        string resolvedKeyFile = publicKey ?? "/etc/tsubasa-sharp/release-public.pem";
        string resolvedKeyId = keyId ?? "release";
        string resolvedRuntime = runtimeId ?? CliProductInfo.RuntimeIdentifier;
        string resolvedUnit = unit ?? "tsubasa-sharp.service";
        string resolvedExecutable = executable ?? "tsubasa-sharp";
        string resolvedSystemctl = systemctl ?? "systemctl";
        if (resolvedKeyId.Length == 0) throw new CommandLineException("--key-id requires a non-empty value");
        if (resolvedRuntime.Length == 0) throw new CommandLineException("--runtime-id requires a non-empty value");
        if (resolvedUnit.Length == 0) throw new CommandLineException("--unit requires a non-empty value");
        if (resolvedExecutable.Length == 0) throw new CommandLineException("--executable requires a non-empty value");
        if (resolvedSystemctl.Length == 0) throw new CommandLineException("--systemctl requires a non-empty value");
        string? resolvedLink = currentLinkSpecified
            ? currentLink
            : OperatingSystem.IsLinux() ? "/usr/local/lib/tsubasa-sharp/current" : null;
        string? resolvedHealthFile = healthStateFileSpecified
            ? healthStateFile
            : NormalizePath(StatusCommand.DefaultStateFilePath(), "--health-state-file");

        return new RolloutCliOptions(command, json, rootPath, resolvedKeyFile, resolvedKeyId, resolvedRuntime,
            resolvedUnit, resolvedExecutable, resolvedSystemctl, resolvedLink, resolvedHealthFile,
            TimeSpan.FromSeconds(healthTimeoutSeconds), manifest, artifactDirectory, expectedVersion, releaseDirectory);
    }

    private static string NormalizePath(string value, string option)
    {
        if (value.Length == 0) throw new CommandLineException($"{option} requires a non-empty path");
        try
        {
            return Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CommandLineException($"{option}: path is not valid");
        }
    }

    private sealed class UnusedRolloutPlatform : IRolloutPlatform
    {
        public Task<RolloutPreflightDecision> PreflightAsync(RolloutPreflightContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DrainAsync(RolloutDrainContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task StartAsync(RolloutStartContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<RolloutHealthDecision> HealthCheckAsync(RolloutHealthContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}

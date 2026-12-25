using System.Globalization;
using System.Text.Json;
using TsubasaSharp.Update;

namespace TsubasaSharp.Cli;

/// <summary>Parsed command-line options passed to the update workflow factory.</summary>
internal sealed record UpdateCliOptions
{
    public required string Command { get; init; }
    public bool Json { get; init; }
    public string? FeedUrl { get; init; }
    public required string Channel { get; init; }
    public UpdateAssetKind AssetKind { get; init; }
    public string? UpdatesRoot { get; init; }
    public UpdateTrustStore TrustStore { get; init; } = UpdateTrustStore.Default;
}

/// <summary>
/// Product commands for checking the signed update feed and staging a verified download. This command never
/// installs, extracts or executes an update: success means a file was verified and placed in the private staging store.
/// </summary>
internal static class UpdateCommand
{
    internal const string CheckSchema = "tsubasa-sharp.update.check";
    internal const string StageSchema = "tsubasa-sharp.update.stage";
    internal const int SchemaVersion = 1;
    internal const string PublicKeyEnvironmentVariable = "TSUBASA_UPDATE_PUBLIC_KEY";
    internal const string KeyIdEnvironmentVariable = "TSUBASA_UPDATE_KEY_ID";

    private static readonly string[] HelpLines =
    [
        "tsubasa-sharp update - check and stage signed client updates",
        "Usage:",
        "  tsubasa-sharp update check [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk]",
        "      [--public-key FILE --key-id ID] [--json]",
        "  tsubasa-sharp update download [--feed URL] [--channel CHANNEL] [--asset-kind cli|desktop|installer|apk]",
        "      [--public-key FILE --key-id ID] [--updates-dir DIR] [--json]",
        "  tsubasa-sharp update --help",
        "",
        "  check     Fetch and verify the signed feed, select this device's asset and compare versions.",
        "  download  Do a verified check, then download and stage the selected asset (never install or execute it).",
        "",
        "Feed URL: --feed, else environment variable TSUBASA_UPDATE_FEED. No feed URL is built in and",
        "nothing is fetched automatically at startup. Feed and asset URLs must be HTTPS; redirects are bounded",
        "and an HTTPS request is never redirected to HTTP. The ECDSA P-256 signature and v1 schema are verified",
        "before the version, release notes or asset fields are trusted.",
        "Channel: --channel, else TSUBASA_UPDATE_CHANNEL, else stable. The signed feed must match the channel.",
        "Asset kind: cli (default), desktop, installer or apk. Desktop platform/runtime is detected from this process.",
        "",
        "  --feed URL            Absolute HTTPS update feed URL. URLs and response bodies are never echoed in output.",
        "  --channel CHANNEL     [a-z0-9][a-z0-9-]{0,31}; default stable or TSUBASA_UPDATE_CHANNEL.",
        "  --asset-kind KIND     cli (default), desktop, installer or apk.",
        "  --public-key FILE     check/download: verify with this ECDSA P-256 public key PEM; requires --key-id.",
        "  --key-id ID           check/download: key id expected in the signed feed for --public-key.",
        "  --updates-dir DIR     download only: staging root (default per-user LocalApplicationData/TsubasaSharp/updates).",
        "  --json                Emit one compact JSON object on stdout (errors included). Usage errors stay on stderr.",
        "",
        "Update trust: without trust options the CLI keeps the embedded demo key (tsubasa-demo-2026).",
        "For a feed signed by another key, pass BOTH --public-key FILE and --key-id ID, or set both",
        "TSUBASA_UPDATE_PUBLIC_KEY (file path) and TSUBASA_UPDATE_KEY_ID. FILE must contain exactly one",
        "ECDSA P-256 SubjectPublicKeyInfo PUBLIC KEY PEM block. Private keys, multiple blocks, trailing data",
        "and oversized files are rejected. The key id comes only from this local configuration, never from the feed.",
        "Command-line trust options take precedence over both environment variables. Supplying only one value is",
        "a usage error. The trust store is not printed in output.",
        "",
        "download replaces any same-slot incomplete or old staged file atomically only after size and SHA-256 match",
        "the signed feed. It writes only inside the staging root, persists a non-secret state.json and never executes",
        "or installs the artifact. Use the library's IUpdateInstaller seam for an explicit installer.",
        "",
        "Exit codes:",
        "  check:    0 upToDate, available or noReleaseForPlatform; 1 error or cancelled; 2 usage error.",
        "  download: 0 staged, upToDate or noReleaseForPlatform; 1 error or cancelled; 2 usage error.",
        "  A download with status upToDate/noReleaseForPlatform exits 0 with ok=true, staged=false and no stagedPath.",
        "",
        "JSON schemas (v1):",
        "  tsubasa-sharp.update.check",
        "    schema, v, ok, status (upToDate|available|noReleaseForPlatform|error), currentVersion, latestVersion,",
        "    channel, platform, assetKind, asset (platform, kind, file, sha256, sizeBytes, rid, abis) | null,",
        "    releaseNotes | null, error (code, message) | null",
        "  tsubasa-sharp.update.stage",
        "    schema, v, ok, status (staged|upToDate|noReleaseForPlatform|error), staged, currentVersion, version,",
        "    channel, platform, assetKind, sha256, sizeBytes, stagedAt, stagedPath, statePath, executed (false),",
        "    installed (false), error (code, message) | null",
        "",
        "  Error codes: invalidCurrentVersion, invalidFeed, feedTooLarge, invalidSignature, unknownSigningKey,",
        "  unsupportedSignatureAlgorithm, insecureUri, redirectRejected, httpError, timeout, networkError,",
        "  minimumVersionNotMet, feedNotConfigured, invalidChannel, invalidFeedUrl, channelMismatch, internalError,",
        "  invalidDescriptor, sizeExceedsLimit, sizeMismatch, sizeExceeded, hashMismatch, downloadHttpError,",
        "  downloadTimeout, downloadNetworkError, downloadIoError, cancelled.",
    ];

    /// <summary>
    /// Runs update check or download. The factory seam lets tests inject a custom trust store, HttpClient, version and
    /// platform while still exercising the real command parsing and JSON/text output.
    /// </summary>
    internal static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default,
        Func<UpdateCliOptions, UpdateWorkflow>? workflowFactory = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        if (args.Length == 0) return UsageError(stderr, "update requires a command: check or download.");

        string command = args[0];
        if (command is "--help" or "-h" or "help")
        {
            WriteHelp(stdout);
            return 0;
        }
        if (command is not ("check" or "download"))
        {
            return UsageError(stderr, "update supports only the check and download commands.");
        }
        if (HasHelpFlag(args.AsSpan(1)))
        {
            WriteHelp(stdout);
            return 0;
        }

        bool json = false;
        string? feedValue = null;
        string? channelValue = null;
        string? assetKindValue = null;
        string? updatesDir = null;
        string? publicKeyValue = null;
        string? keyIdValue = null;
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                return UsageError(stderr, "unexpected argument for update " + command + ".");

            int equals = arg.IndexOf('=');
            string option = equals >= 0 ? arg[..equals] : arg;
            string? inlineValue = equals >= 0 ? arg[(equals + 1)..] : null;
            if (option == "--json")
            {
                if (inlineValue is not null) return UsageError(stderr, "option --json does not take a value.");
                json = true;
                continue;
            }
            if (option is not ("--feed" or "--channel" or "--asset-kind" or "--updates-dir" or "--public-key" or "--key-id"))
                return UsageError(stderr, "unknown option " + SafeOptionName(option) + " for update " + command + ".");

            string value;
            if (inlineValue is not null)
            {
                value = inlineValue;
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            else
            {
                return UsageError(stderr, "option " + option + " requires a value.");
            }
            if (value.Length == 0) return UsageError(stderr, "option " + option + " requires a value.");

            switch (option)
            {
                case "--feed": feedValue = value.Trim(); if (feedValue.Length == 0) return UsageError(stderr, "option --feed requires a value."); break;
                case "--channel": channelValue = value.Trim(); break;
                case "--asset-kind": assetKindValue = value.Trim(); break;
                case "--updates-dir": if (string.IsNullOrWhiteSpace(value)) return UsageError(stderr, "option --updates-dir requires a value."); updatesDir = value; break;
                case "--public-key": if (string.IsNullOrWhiteSpace(value)) return UsageError(stderr, "option --public-key requires a value."); publicKeyValue = value.Trim(); break;
                case "--key-id": keyIdValue = value.Trim(); if (keyIdValue.Length == 0) return UsageError(stderr, "option --key-id requires a value."); break;
            }
        }

        if (updatesDir is not null && command != "download")
            return UsageError(stderr, "option --updates-dir is valid only with update download.");

        UpdateAssetKind assetKind = UpdateAssetKind.Cli;
        if (assetKindValue is not null && !UpdatePlatforms.TryParseAssetKind(assetKindValue, out assetKind))
            return UsageError(stderr, "option --asset-kind must be one of: cli, desktop, installer, apk.");

        string channel;
        Func<string, string?> readEnvironment = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        if (channelValue is not null)
        {
            if (!IsValidChannel(channelValue))
                return UsageError(stderr, "option --channel must match [a-z0-9][a-z0-9-]{0,31}.");
            channel = channelValue;
        }
        else
        {
            string? environmentChannel = readEnvironment(UpdateWorkflow.ChannelEnvironmentVariable);
            channel = string.IsNullOrWhiteSpace(environmentChannel) ? UpdateWorkflow.DefaultChannel : environmentChannel.Trim();
        }

        string? feed = feedValue;
        if (feed is null)
        {
            string? environmentFeed = readEnvironment(UpdateWorkflow.FeedEnvironmentVariable);
            feed = string.IsNullOrWhiteSpace(environmentFeed) ? null : environmentFeed.Trim();
        }

        string? publicKeyPath = publicKeyValue;
        string? keyId = keyIdValue;
        if (publicKeyPath is null && keyId is null)
        {
            string? environmentPath = readEnvironment(PublicKeyEnvironmentVariable);
            string? environmentKeyId = readEnvironment(KeyIdEnvironmentVariable);
            publicKeyPath = string.IsNullOrWhiteSpace(environmentPath) ? null : environmentPath.Trim();
            keyId = string.IsNullOrWhiteSpace(environmentKeyId) ? null : environmentKeyId.Trim();
            if ((publicKeyPath is null) != (keyId is null))
                return UsageError(stderr, "TSUBASA_UPDATE_PUBLIC_KEY and TSUBASA_UPDATE_KEY_ID must be set together.");
        }
        else if (publicKeyPath is null || keyId is null)
        {
            return UsageError(stderr, "options --public-key and --key-id must be supplied together.");
        }

        UpdateTrustStore trustStore = UpdateTrustStore.Default;
        if (publicKeyPath is not null)
        {
            try
            {
                trustStore = UpdateTrustAnchorFile.Load(publicKeyPath, keyId!);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                return UsageError(stderr, "the update trust anchor could not be loaded; --public-key must identify a readable file containing one ECDSA P-256 public key PEM and --key-id must be valid. No file contents are shown.");
            }
        }

        var options = new UpdateCliOptions
        {
            Command = command,
            Json = json,
            FeedUrl = feed,
            Channel = channel,
            AssetKind = assetKind,
            UpdatesRoot = updatesDir,
            TrustStore = trustStore,
        };

        try
        {
            UpdateWorkflow workflow = workflowFactory is null
                ? new UpdateWorkflow(new UpdateWorkflowOptions
                {
                    FeedUrl = options.FeedUrl,
                    Channel = options.Channel,
                    AssetKind = options.AssetKind,
                    UpdatesRoot = options.UpdatesRoot,
                    TrustStore = options.TrustStore,
                })
                : workflowFactory(options);
            using (workflow)
            {
                return options.Command == "check"
                    ? await RunCheckAsync(workflow, options, stdout, stderr, cancellationToken).ConfigureAwait(false)
                    : await RunStageAsync(workflow, options, stdout, stderr, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return EmitError(options, stdout, stderr, "cancelled", "The update operation was cancelled before it completed.");
        }
        catch (Exception)
        {
            // Never echo transport exceptions, response bodies, URLs or local paths from unexpected failures.
            return EmitError(options, stdout, stderr, "internalError", "An unexpected update error occurred.");
        }
    }

    private static async Task<int> RunCheckAsync(
        UpdateWorkflow workflow, UpdateCliOptions options, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        UpdateCheckResult result = await workflow.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status == UpdateCheckStatus.Error)
        {
            string code = CheckErrorCode(result.Error);
            string message = SafeMessage(result.Message);
            if (options.Json)
                stdout.WriteLine(FormatCheck(result, options));
            else
                stderr.WriteLine("tsubasa-sharp: update: " + code + ": " + message);
            return 1;
        }

        if (options.Json)
            stdout.WriteLine(FormatCheck(result, options));
        else
            WriteCheckHuman(stdout, result, options);
        return 0;
    }

    private static async Task<int> RunStageAsync(
        UpdateWorkflow workflow, UpdateCliOptions options, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        UpdateStageResult result = await workflow.StageAsync(progress: null, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == UpdateStageOutcome.Error)
        {
            string code = StageErrorCode(result);
            string message = SafeMessage(result.Message);
            if (options.Json)
                stdout.WriteLine(FormatStage(result, options));
            else
                stderr.WriteLine("tsubasa-sharp: update: " + code + ": " + message);
            return 1;
        }

        if (options.Json)
            stdout.WriteLine(FormatStage(result, options));
        else
            WriteStageHuman(stdout, result, options);
        return 0;
    }

    private static int EmitError(UpdateCliOptions options, TextWriter stdout, TextWriter stderr, string code, string message)
    {
        if (!options.Json)
        {
            stderr.WriteLine("tsubasa-sharp: update: " + code + ": " + message);
            return 1;
        }
        string currentVersion = UpdateVersionProvider.TryGetCurrentVersionText() ?? string.Empty;
        UpdatePlatform? platform = UpdatePlatforms.DetectCurrentPlatform();
        string? channel = IsValidChannel(options.Channel) ? options.Channel : null;
        string? platformValue = platform is { } detected ? UpdatePlatforms.ToFeedValue(detected) : null;
        string assetKind = UpdatePlatforms.ToFeedValue(options.AssetKind);
        if (options.Command == "check")
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", CheckSchema);
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", false);
                writer.WriteString("status", "error");
                writer.WriteString("currentVersion", currentVersion);
                WriteNullableString(writer, "latestVersion", null);
                WriteNullableString(writer, "channel", channel);
                WriteNullableString(writer, "platform", platformValue);
                writer.WriteString("assetKind", assetKind);
                writer.WriteNull("asset");
                writer.WriteNull("releaseNotes");
                WriteError(writer, code, message);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", StageSchema);
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", false);
                writer.WriteString("status", "error");
                writer.WriteBoolean("staged", false);
                writer.WriteString("currentVersion", currentVersion);
                WriteNullableString(writer, "version", null);
                WriteNullableString(writer, "channel", channel);
                WriteNullableString(writer, "platform", platformValue);
                writer.WriteString("assetKind", assetKind);
                WriteNullableString(writer, "sha256", null);
                writer.WriteNull("sizeBytes");
                WriteNullableString(writer, "stagedAt", null);
                WriteNullableString(writer, "stagedPath", null);
                WriteNullableString(writer, "statePath", null);
                writer.WriteBoolean("executed", false);
                writer.WriteBoolean("installed", false);
                WriteError(writer, code, message);
                writer.WriteEndObject();
            }));
        }
        return 1;
    }

    private static string FormatCheck(UpdateCheckResult result, UpdateCliOptions options) => CliJson.Write(writer =>
    {
        bool error = result.Status == UpdateCheckStatus.Error;
        writer.WriteStartObject();
        writer.WriteString("schema", CheckSchema);
        writer.WriteNumber("v", SchemaVersion);
        writer.WriteBoolean("ok", !error);
        writer.WriteString("status", CheckStatusValue(result.Status));
        writer.WriteString("currentVersion", result.CurrentVersion);
        WriteNullableString(writer, "latestVersion", result.LatestVersion?.ToString());
        WriteNullableString(writer, "channel", IsValidChannel(options.Channel) ? options.Channel : null);
        WriteNullableString(writer, "platform", result.Platform is { } platform ? UpdatePlatforms.ToFeedValue(platform) : null);
        writer.WriteString("assetKind", UpdatePlatforms.ToFeedValue(options.AssetKind));
        if (!error && result.Asset is { } asset)
        {
            writer.WriteStartObject("asset");
            writer.WriteString("platform", UpdatePlatforms.ToFeedValue(asset.Platform));
            writer.WriteString("kind", UpdatePlatforms.ToFeedValue(asset.Kind));
            writer.WriteString("file", asset.File);
            writer.WriteString("sha256", asset.Sha256);
            writer.WriteNumber("sizeBytes", asset.SizeBytes);
            WriteNullableString(writer, "rid", asset.Rid);
            if (asset.Abis is { } abis)
            {
                writer.WriteStartArray("abis");
                foreach (string abi in abis) writer.WriteStringValue(abi);
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteNull("abis");
            }
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("asset");
        }
        WriteNullableString(writer, "releaseNotes", error ? null : result.Feed?.ReleaseNotes);
        if (error)
            WriteError(writer, CheckErrorCode(result.Error), SafeMessage(result.Message));
        else
            writer.WriteNull("error");
        writer.WriteEndObject();
    });

    private static string FormatStage(UpdateStageResult result, UpdateCliOptions options) => CliJson.Write(writer =>
    {
        bool error = result.Outcome == UpdateStageOutcome.Error || (result.Outcome == UpdateStageOutcome.Staged && result.StagedUpdate is null);
        StagedUpdate? staged = result.Outcome == UpdateStageOutcome.Staged ? result.StagedUpdate : null;
        string? platform = (staged?.Platform ?? result.Check.Platform) is { } p ? UpdatePlatforms.ToFeedValue(p) : null;
        writer.WriteStartObject();
        writer.WriteString("schema", StageSchema);
        writer.WriteNumber("v", SchemaVersion);
        writer.WriteBoolean("ok", !error);
        writer.WriteString("status", StageStatusValue(result.Outcome));
        writer.WriteBoolean("staged", staged is not null);
        writer.WriteString("currentVersion", result.Check.CurrentVersion);
        WriteNullableString(writer, "version", staged?.Version.ToString() ?? result.Check.LatestVersion?.ToString());
        WriteNullableString(writer, "channel", IsValidChannel(options.Channel) ? options.Channel : null);
        WriteNullableString(writer, "platform", platform);
        writer.WriteString("assetKind", UpdatePlatforms.ToFeedValue(staged?.Kind ?? options.AssetKind));
        WriteNullableString(writer, "sha256", staged?.Sha256);
        if (staged is null) writer.WriteNull("sizeBytes"); else writer.WriteNumber("sizeBytes", staged.SizeBytes);
        WriteNullableString(writer, "stagedAt", staged is null ? null : CliJson.UtcTimestamp(staged.StagedAt));
        WriteNullableString(writer, "stagedPath", staged?.AssetPath);
        WriteNullableString(writer, "statePath", staged?.StatePath);
        writer.WriteBoolean("executed", false);
        writer.WriteBoolean("installed", false);
        if (error)
            WriteError(writer, StageErrorCode(result), SafeMessage(result.Message));
        else
            writer.WriteNull("error");
        writer.WriteEndObject();
    });

    private static void WriteCheckHuman(TextWriter stdout, UpdateCheckResult result, UpdateCliOptions options)
    {
        stdout.WriteLine("update: " + CheckStatusValue(result.Status));
        stdout.WriteLine("currentVersion: " + result.CurrentVersion);
        if (result.LatestVersion is { } latest) stdout.WriteLine("latestVersion: " + latest);
        stdout.WriteLine("channel: " + options.Channel);
        stdout.WriteLine("assetKind: " + UpdatePlatforms.ToFeedValue(options.AssetKind));
        if (result.Status != UpdateCheckStatus.Available || result.Asset is not { } asset) return;
        stdout.WriteLine("asset: " + asset.File);
        stdout.WriteLine("sha256: " + asset.Sha256);
        stdout.WriteLine("sizeBytes: " + asset.SizeBytes.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(result.Feed?.ReleaseNotes))
        {
            stdout.WriteLine("releaseNotes:");
            stdout.WriteLine(result.Feed.ReleaseNotes);
        }
        stdout.WriteLine("Run 'tsubasa-sharp update download' with the same feed, channel and asset kind to download and stage the verified asset. Nothing is installed automatically.");
    }

    private static void WriteStageHuman(TextWriter stdout, UpdateStageResult result, UpdateCliOptions options)
    {
        if (result.Outcome == UpdateStageOutcome.Staged && result.StagedUpdate is { } staged)
        {
            stdout.WriteLine("update: staged");
            stdout.WriteLine("currentVersion: " + result.Check.CurrentVersion);
            stdout.WriteLine("version: " + staged.Version);
            stdout.WriteLine("channel: " + options.Channel);
            stdout.WriteLine("platform: " + UpdatePlatforms.ToFeedValue(staged.Platform));
            stdout.WriteLine("assetKind: " + UpdatePlatforms.ToFeedValue(staged.Kind));
            stdout.WriteLine("sha256: " + staged.Sha256);
            stdout.WriteLine("sizeBytes: " + staged.SizeBytes.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine("stagedAt: " + CliJson.UtcTimestamp(staged.StagedAt));
            stdout.WriteLine("stagedPath: " + staged.AssetPath);
            stdout.WriteLine("statePath: " + staged.StatePath);
            stdout.WriteLine("executed: false");
            stdout.WriteLine("installed: false");
            stdout.WriteLine("The verified asset is staged only. Nothing was installed or executed; no files outside the staging root were replaced.");
            return;
        }

        stdout.WriteLine("update: " + StageStatusValue(result.Outcome));
        stdout.WriteLine("currentVersion: " + result.Check.CurrentVersion);
        if (result.Check.LatestVersion is { } version) stdout.WriteLine("version: " + version);
        stdout.WriteLine("channel: " + options.Channel);
        stdout.WriteLine("assetKind: " + UpdatePlatforms.ToFeedValue(options.AssetKind));
        stdout.WriteLine("No verified update was staged. Nothing was installed or executed.");
    }

    private static void WriteError(Utf8JsonWriter writer, string code, string message)
    {
        writer.WriteStartObject("error");
        writer.WriteString("code", code);
        writer.WriteString("message", message);
        writer.WriteEndObject();
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is null) writer.WriteNull(propertyName); else writer.WriteString(propertyName, value);
    }

    private static string SafeMessage(string? message) =>
        string.IsNullOrWhiteSpace(message) ? "The update operation failed." : message;

    private static string CheckStatusValue(UpdateCheckStatus status) => status switch
    {
        UpdateCheckStatus.UpToDate => "upToDate",
        UpdateCheckStatus.Available => "available",
        UpdateCheckStatus.NoReleaseForPlatform => "noReleaseForPlatform",
        UpdateCheckStatus.Error => "error",
        _ => "error",
    };

    private static string StageStatusValue(UpdateStageOutcome outcome) => outcome switch
    {
        UpdateStageOutcome.Staged => "staged",
        UpdateStageOutcome.UpToDate => "upToDate",
        UpdateStageOutcome.NoReleaseForPlatform => "noReleaseForPlatform",
        UpdateStageOutcome.Error => "error",
        _ => "error",
    };

    private static string CheckErrorCode(UpdateCheckError error) => error switch
    {
        UpdateCheckError.InvalidCurrentVersion => "invalidCurrentVersion",
        UpdateCheckError.InvalidFeed => "invalidFeed",
        UpdateCheckError.FeedTooLarge => "feedTooLarge",
        UpdateCheckError.InvalidSignature => "invalidSignature",
        UpdateCheckError.UnknownSigningKey => "unknownSigningKey",
        UpdateCheckError.UnsupportedSignatureAlgorithm => "unsupportedSignatureAlgorithm",
        UpdateCheckError.InsecureUri => "insecureUri",
        UpdateCheckError.RedirectRejected => "redirectRejected",
        UpdateCheckError.HttpError => "httpError",
        UpdateCheckError.Timeout => "timeout",
        UpdateCheckError.NetworkError => "networkError",
        UpdateCheckError.MinimumVersionNotMet => "minimumVersionNotMet",
        UpdateCheckError.FeedNotConfigured => "feedNotConfigured",
        UpdateCheckError.InvalidChannel => "invalidChannel",
        UpdateCheckError.InvalidFeedUrl => "invalidFeedUrl",
        UpdateCheckError.ChannelMismatch => "channelMismatch",
        UpdateCheckError.InternalError => "internalError",
        _ => "internalError",
    };

    private static string DownloadErrorCode(UpdateDownloadError error) => error switch
    {
        UpdateDownloadError.InvalidDescriptor => "invalidDescriptor",
        UpdateDownloadError.InsecureUri => "insecureUri",
        UpdateDownloadError.SizeExceedsLimit => "sizeExceedsLimit",
        UpdateDownloadError.SizeMismatch => "sizeMismatch",
        UpdateDownloadError.SizeExceeded => "sizeExceeded",
        UpdateDownloadError.HashMismatch => "hashMismatch",
        UpdateDownloadError.HttpError => "downloadHttpError",
        UpdateDownloadError.RedirectRejected => "redirectRejected",
        UpdateDownloadError.Timeout => "downloadTimeout",
        UpdateDownloadError.NetworkError => "downloadNetworkError",
        UpdateDownloadError.IoError => "downloadIoError",
        _ => "internalError",
    };

    private static string StageErrorCode(UpdateStageResult result)
    {
        if (result.DownloadError is { } downloadError && result.Check.Error == UpdateCheckError.None)
            return DownloadErrorCode(downloadError);
        if (result.Check.Error != UpdateCheckError.None) return CheckErrorCode(result.Check.Error);
        return "internalError";
    }

    private static bool HasHelpFlag(ReadOnlySpan<string> args)
    {
        foreach (string arg in args)
            if (arg is "--help" or "-h" or "help") return true;
        return false;
    }

    private static bool IsValidChannel(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32) return false;
        if (!IsLowerAlphaNumeric(value[0])) return false;
        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!IsLowerAlphaNumeric(c) && c != '-') return false;
        }
        return true;
    }

    private static bool IsLowerAlphaNumeric(char c) => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    private static string SafeOptionName(string option)
    {
        if (option.Length <= 40 && option.StartsWith("--", StringComparison.Ordinal))
        {
            bool safe = true;
            for (int i = 2; i < option.Length; i++)
            {
                char c = option[i];
                if (!IsLowerAlphaNumeric(c) && c != '-') { safe = false; break; }
            }
            if (safe) return option;
        }
        return "--...";
    }

    private static int UsageError(TextWriter stderr, string message)
    {
        stderr.WriteLine("tsubasa-sharp: " + message);
        stderr.WriteLine("Try 'tsubasa-sharp update --help'.");
        return 2;
    }

    internal static void WriteHelp(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        foreach (string line in HelpLines) writer.WriteLine(line);
    }
}

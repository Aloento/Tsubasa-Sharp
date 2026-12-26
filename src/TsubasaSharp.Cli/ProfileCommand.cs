using System.Globalization;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Share;

namespace TsubasaSharp.Cli;

internal sealed record ProfileOptions(
    string Subcommand,
    bool Json,
    string? Directory,
    string? Id,
    string? UriText,
    string? FilePath,
    bool Overwrite,
    bool ShareUri,
    ClientPreset Preset = ClientPresets.DefaultPreset,
    string? ServerHost = null,
    int? ServerPort = null,
    string? Name = null,
    string? LookName = null,
    CarrierSelectionMode? Carrier = null,
    string? PasswordEnvironmentVariable = null);

/// <summary>
/// Local multi-profile management over the same <see cref="ClientProfileCatalog"/> used by the GUI.
/// Profile files hold only a password environment-variable reference; secrets are never persisted or printed.
/// </summary>
internal static class ProfileCommand
{
    public const string ErrorSchema = "tsubasa-sharp.profile.error";
    public const int SchemaVersion = 1;

    // ShareExport validates ShareProfile.Password even though it never includes or hashes it. Secret-free
    // profile exports therefore use this non-secret placeholder and never read an environment secret.
    private const string RedactedExportPassword = "not-a-secret-placeholder-for-redacted-export";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string DefaultProfileCatalogDirectory()
    {
        if (ElevationDataDirectory.TryResolveProcessOverride(out string elevatedDataDirectory))
            return Path.Combine(elevatedDataDirectory, "profiles");

        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        return Path.Combine(root, "TsubasaSharp", "profiles");
    }

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        ProfileOptions options = Parse(args);
        string directory = ResolveDirectory(options.Directory);
        var catalog = new ClientProfileCatalog(directory);
        try
        {
            return options.Subcommand switch
            {
                "list" => await ListAsync(options, catalog, stdout, ct).ConfigureAwait(false),
                "show" => await ShowAsync(options, catalog, stdout, ct).ConfigureAwait(false),
                "use" => await UseAsync(options, catalog, stdout, ct).ConfigureAwait(false),
                "delete" => await DeleteAsync(options, catalog, stdout, stderr, ct).ConfigureAwait(false),
                "import" => await ImportAsync(options, catalog, stdout, ct).ConfigureAwait(false),
                "create" => await CreateAsync(options, catalog, stdout, ct).ConfigureAwait(false),
                "export" => await ExportAsync(options, catalog, stdout, stderr, ct).ConfigureAwait(false),
                _ => throw new CommandLineException("unknown profile subcommand"),
            };
        }
        catch (CliOperationException ex)
        {
            WriteFailure(stdout, stderr, options.Json, options.Subcommand, ex.Code, ex.Message);
            return 1;
        }
        catch (ClientProfileCatalogException ex)
        {
            (string code, string message) = DescribeCatalogError(ex);
            WriteFailure(stdout, stderr, options.Json, options.Subcommand, code, message);
            return 1;
        }
        catch (ShareUriException ex)
        {
            WriteFailure(stdout, stderr, options.Json, options.Subcommand, "E_PROFILE_SHARE_" + ex.Error, ex.Message);
            return 1;
        }
        catch (OperationCanceledException)
        {
            WriteFailure(stdout, stderr, options.Json, options.Subcommand, "E_PROFILE_CANCELLED", "The profile operation was cancelled.");
            return 1;
        }
    }

    private static async Task<int> ListAsync(ProfileOptions options, ClientProfileCatalog catalog, TextWriter stdout, CancellationToken ct)
    {
        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync(ct).ConfigureAwait(false);
        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.profile.list");
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WriteString("directory", catalog.DirectoryPath);
                writer.WritePropertyName("active");
                WriteActiveObject(writer, snapshot.Active);
                writer.WritePropertyName("profiles");
                writer.WriteStartArray();
                foreach (ClientProfileCatalogEntry entry in snapshot.ValidEntries)
                    WriteProfileObject(writer, entry.Id!, entry.Profile!, IsActive(snapshot.Active, entry.Id));
                writer.WriteEndArray();
                writer.WritePropertyName("invalid");
                writer.WriteStartArray();
                foreach (ClientProfileCatalogEntry entry in snapshot.InvalidEntries)
                {
                    writer.WriteStartObject();
                    WriteNullableString(writer, "id", entry.Id);
                    writer.WriteString("fileName", entry.FileName);
                    WriteNullableString(writer, "error", entry.Error?.ToString());
                    WriteNullableString(writer, "storeError", entry.StoreError?.ToString());
                    WriteNullableString(writer, "message", entry.ErrorMessage);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }));
        }
        else
        {
            WriteListText(stdout, catalog.DirectoryPath, snapshot);
        }
        return 0;
    }

    private static async Task<int> ShowAsync(ProfileOptions options, ClientProfileCatalog catalog, TextWriter stdout, CancellationToken ct)
    {
        if (options.Id is null)
        {
            ClientProfileActiveState active = await catalog.GetActiveAsync(ct).ConfigureAwait(false);
            if (active.Status == ClientProfileActiveStatus.None)
            {
                WriteShowNone(stdout, options.Json);
                return 0;
            }
            if (!active.IsActive)
                throw new CliOperationException(ActiveErrorCode(active.Status), active.Message ?? "The active profile pointer is not usable.");
            WriteShow(stdout, options.Json, active.Id!, active.Profile!, active, activeProfile: true);
            return 0;
        }

        ClientProfileActiveState current = await catalog.GetActiveAsync(ct).ConfigureAwait(false);
        ClientProfile profile = await catalog.ReadAsync(options.Id, ct).ConfigureAwait(false);
        WriteShow(stdout, options.Json, options.Id, profile, current, IsActive(current, options.Id));
        return 0;
    }

    private static async Task<int> UseAsync(ProfileOptions options, ClientProfileCatalog catalog, TextWriter stdout, CancellationToken ct)
    {
        string id = options.Id!;
        await catalog.SetActiveIdAsync(id, ct).ConfigureAwait(false);
        ClientProfileActiveState active = await catalog.GetActiveAsync(ct).ConfigureAwait(false);
        if (!active.IsActive || !string.Equals(active.Id, id, StringComparison.Ordinal) || active.Profile is null)
            throw new CliOperationException("E_PROFILE_ACTIVE_VERIFY_FAILED", "The active profile pointer could not be verified after it was saved.");

        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.profile.use");
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WritePropertyName("profile");
                WriteProfileObject(writer, id, active.Profile, active: true);
                writer.WritePropertyName("active");
                WriteActiveObject(writer, active);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine($"Active profile set to '{id}' ({active.Profile.Name}). Existing client sessions are unaffected.");
        }
        return 0;
    }

    private static async Task<int> DeleteAsync(ProfileOptions options, ClientProfileCatalog catalog, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string id = options.Id!;
        ClientProfileActiveState before = await catalog.GetActiveAsync(ct).ConfigureAwait(false);
        bool existed = await catalog.DeleteAsync(id, ct).ConfigureAwait(false);
        if (!existed)
            throw new CliOperationException("E_PROFILE_NOT_FOUND", $"Profile '{id}' does not exist.");

        ClientProfileActiveState after = await catalog.GetActiveAsync(ct).ConfigureAwait(false);
        bool wasActive = string.Equals(before.Id, id, StringComparison.Ordinal);
        string? warning = wasActive
            ? $"Profile '{id}' was the active profile; the active pointer was left unchanged and now reports missing profile. Run 'tsubasa-sharp profile use ID' to choose another profile."
            : null;
        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.profile.delete");
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WriteString("id", id);
                writer.WriteBoolean("deleted", true);
                writer.WriteBoolean("wasActive", wasActive);
                writer.WritePropertyName("active");
                WriteActiveObject(writer, after);
                WriteNullableString(writer, "warning", warning);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine($"Deleted profile '{id}'.");
            if (warning is not null) stderr.WriteLine("tsubasa-sharp: warning: " + warning);
        }
        return 0;
    }

    private static async Task<int> ImportAsync(ProfileOptions options, ClientProfileCatalog catalog, TextWriter stdout, CancellationToken ct)
    {
        ShareImportResult imported = options.UriText is not null
            ? ShareImport.ImportText(options.UriText)
            : ShareImport.ImportFile(options.FilePath!);
        if (!imported.Success)
        {
            string code = imported.Error == ShareImportError.InvalidUri
                ? "E_SHARE_URI_" + imported.UriError.ToString()
                : "E_SHARE_IMPORT_" + imported.Error.ToString();
            throw new CliOperationException(code, imported.Message);
        }

        ShareProfile share = imported.Profile!;
        ClientProfile profile;
        try
        {
            // The URI's password is validated above but is deliberately not saved or copied into the profile.
            profile = share.ToClientProfile();
        }
        catch (Exception ex) when (ex is ShareUriException or ClientProfileValidationException)
        {
            throw new CliOperationException("E_PROFILE_IMPORT_MAPPING_FAILED", "The share profile could not be mapped to a valid client profile.");
        }

        string id = options.Id ?? Slugify(profile.Name);
        if (!ClientProfileCatalog.IsValidId(id))
            throw new CliOperationException("E_PROFILE_INVALID_ID", "Profile id must match [a-z0-9][a-z0-9-]{0,39} and must not be a reserved Windows device name.");
        if (!options.Overwrite && await catalog.ExistsAsync(id, ct).ConfigureAwait(false))
            throw new CliOperationException("E_PROFILE_EXISTS", $"Profile '{id}' already exists; pass --overwrite to replace it or --id to import under another id.");

        await catalog.SaveAsync(id, profile, ct).ConfigureAwait(false);
        bool activated = false;
        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync(ct).ConfigureAwait(false);
        if (snapshot.Active.Status == ClientProfileActiveStatus.None)
        {
            await catalog.SetActiveIdAsync(id, ct).ConfigureAwait(false);
            activated = true;
            snapshot = await catalog.LoadAsync(ct).ConfigureAwait(false);
        }
        bool isActive = IsActive(snapshot.Active, id);

        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.profile.import");
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WritePropertyName("profile");
                WriteProfileObject(writer, id, profile, isActive);
                writer.WriteBoolean("activated", activated);
                writer.WriteBoolean("passwordStored", false);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine($"Imported profile '{id}' ({profile.Name}).");
            if (activated) stdout.WriteLine($"Made '{id}' the active profile because no active profile was set.");
            else if (isActive) stdout.WriteLine($"'{id}' is the active profile.");
            stdout.WriteLine($"The share password was not saved or printed. Set environment variable {profile.PasswordEnvironmentVariable} to the share password before starting a client.");
        }
        return 0;
    }

    private static async Task<int> CreateAsync(ProfileOptions options, ClientProfileCatalog catalog, TextWriter stdout, CancellationToken ct)
    {
        ClientProfile profile;
        try
        {
            profile = ClientPresets.Create(options.Preset, options.ServerHost!, options.ServerPort!.Value,
                name: options.Name, passwordEnvironmentVariable: options.PasswordEnvironmentVariable ?? ShareProfile.DefaultPasswordEnvironmentVariable,
                carrier: options.Carrier, lookName: options.LookName);
        }
        catch (ClientProfileValidationException ex)
        {
            throw new CliOperationException("E_PROFILE_PRESET_INVALID", "The preset could not create a valid profile: " + ex.Message);
        }

        string id = options.Id ?? Slugify(profile.Name);
        if (!ClientProfileCatalog.IsValidId(id))
            throw new CliOperationException("E_PROFILE_INVALID_ID", "Profile id must match [a-z0-9][a-z0-9-]{0,39} and must not be a reserved Windows device name.");
        if (!options.Overwrite && await catalog.ExistsAsync(id, ct).ConfigureAwait(false))
            throw new CliOperationException("E_PROFILE_EXISTS", $"Profile '{id}' already exists; pass --overwrite to replace it or --id to create another id.");

        await catalog.SaveAsync(id, profile, ct).ConfigureAwait(false);
        bool activated = false;
        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync(ct).ConfigureAwait(false);
        if (snapshot.Active.Status == ClientProfileActiveStatus.None)
        {
            await catalog.SetActiveIdAsync(id, ct).ConfigureAwait(false);
            activated = true;
            snapshot = await catalog.LoadAsync(ct).ConfigureAwait(false);
        }
        bool isActive = IsActive(snapshot.Active, id);
        string presetId = ClientPresets.ToId(options.Preset);

        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.profile.create");
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WriteString("preset", presetId);
                writer.WritePropertyName("profile");
                WriteProfileObject(writer, id, profile, isActive);
                writer.WriteBoolean("activated", activated);
                writer.WriteBoolean("passwordStored", false);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine($"Created profile '{id}' ({profile.Name}) using preset '{presetId}'.");
            if (activated) stdout.WriteLine($"Made '{id}' the active profile because no active profile was set.");
            else if (isActive) stdout.WriteLine($"'{id}' is the active profile.");
            stdout.WriteLine($"The password was not saved or printed. Set environment variable {profile.PasswordEnvironmentVariable} to the share password before starting a client.");
        }
        return 0;
    }

    private static async Task<int> ExportAsync(ProfileOptions options, ClientProfileCatalog catalog, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        string id = options.Id!;
        ClientProfile profile = await catalog.ReadAsync(id, ct).ConfigureAwait(false);
        if (options.ShareUri)
        {
            string? password = Environment.GetEnvironmentVariable(profile.PasswordEnvironmentVariable);
            if (string.IsNullOrEmpty(password))
                throw new CliOperationException("E_PROFILE_PASSWORD_MISSING", $"Environment variable {profile.PasswordEnvironmentVariable} is not set; set it to a valid share password before exporting a share URI.");
            ShareUriError passwordError = ValidateSharePassword(password);
            if (passwordError != ShareUriError.None)
                throw new CliOperationException("E_PROFILE_PASSWORD_INVALID", $"Environment variable {profile.PasswordEnvironmentVariable} does not contain a valid share password ({passwordError}).");

            string uri;
            try
            {
                uri = ShareUriCodec.Encode(ToShareProfile(profile, password));
            }
            catch (ShareUriException ex)
            {
                throw new CliOperationException("E_PROFILE_EXPORT_" + ex.Error, "The stored profile cannot be exported as a share URI (" + ex.Error + ").");
            }

            // Keep stdout machine-readable as exactly the URI; the warning does not become part of the secret output.
            stderr.WriteLine("warning: " + ShareUriCodec.SecretWarning);
            stdout.WriteLine(uri);
            return 0;
        }

        string exported;
        try
        {
            ShareProfile share = ToShareProfile(profile, RedactedExportPassword);
            exported = options.Json ? ShareExport.ToJson(share) : ShareExport.ToText(share);
        }
        catch (ShareUriException ex)
        {
            throw new CliOperationException("E_PROFILE_EXPORT_" + ex.Error, "The stored profile cannot be exported in the share schema (" + ex.Error + ").");
        }
        stdout.WriteLine(exported);
        return 0;
    }

    private static ShareProfile ToShareProfile(ClientProfile profile, string password) => new()
    {
        Name = profile.Name,
        ServerHost = profile.ServerHost,
        ServerPort = profile.ServerPort,
        FecGeneration = profile.FecGeneration,
        FecRepairs = profile.FecRepairs,
        Harq = profile.Harq,
        Reorder = profile.Reorder,
        ObfsPrefix = profile.ObfsPrefix,
        Carrier = profile.Carrier,
        UpstreamStreams = profile.UpstreamStreams,
        LookName = profile.LookName,
        PasswordEnvironmentVariable = profile.PasswordEnvironmentVariable,
        Password = password,
    };

    private static ShareUriError ValidateSharePassword(string password)
    {
        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(password);
        }
        catch (EncoderFallbackException)
        {
            return ShareUriError.InvalidPassword;
        }
        if (byteCount < ShareProfile.MinPasswordBytes) return ShareUriError.PasswordTooShort;
        if (byteCount > ShareProfile.MaxPasswordBytes) return ShareUriError.PasswordTooLong;
        foreach (char c in password)
        {
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return ShareUriError.ControlCharacter;
        }
        return ShareUriError.None;
    }

    private static string ObfsPrefixText(ObfsPrefix value) => value switch
    {
        ObfsPrefix.Off => "off",
        ObfsPrefix.Tls => "tls",
        ObfsPrefix.Random => "random",
        _ => "invalid",
    };

    private static string CarrierText(CarrierSelectionMode value) => value switch
    {
        CarrierSelectionMode.Udp => "udp",
        CarrierSelectionMode.FakeTcp => "fake-tcp",
        CarrierSelectionMode.Auto => "auto",
        _ => "invalid",
    };

    private static void WriteListText(TextWriter writer, string directory, ClientProfileCatalogSnapshot snapshot)
    {
        writer.WriteLine("Profile directory: " + directory);
        writer.WriteLine("Active profile: " + snapshot.Active.Status switch
        {
            ClientProfileActiveStatus.None => "none",
            ClientProfileActiveStatus.Active => snapshot.Active.Id!,
            ClientProfileActiveStatus.MissingProfile => $"ERROR missing profile '{snapshot.Active.Id}' ({Sanitize(snapshot.Active.Message)})",
            ClientProfileActiveStatus.InvalidProfile => $"ERROR invalid profile '{snapshot.Active.Id}' ({Sanitize(snapshot.Active.Message)})",
            ClientProfileActiveStatus.InvalidActiveFile => $"ERROR invalid active pointer ({Sanitize(snapshot.Active.Message)})",
            _ => "ERROR",
        });
        if (snapshot.ValidEntries.Count == 0) writer.WriteLine("No valid profiles.");
        foreach (ClientProfileCatalogEntry entry in snapshot.ValidEntries)
        {
            ClientProfile profile = entry.Profile!;
            bool active = IsActive(snapshot.Active, entry.Id);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{(active ? "*" : " ")} {entry.Id}\t{profile.Name}\t{FormatEndpoint(profile.ServerHost, profile.ServerPort)}\tenv={profile.PasswordEnvironmentVariable}\tfec={profile.FecGeneration}/{profile.FecRepairs}\tharq={(profile.Harq ? "true" : "false")}\treorder={(profile.Reorder ? "true" : "false")}\tobfs={ObfsPrefixText(profile.ObfsPrefix)}\tcarrier={CarrierText(profile.Carrier)}\tupstreamStreams={(profile.UpstreamStreams ? "true" : "false")}\tlookName={profile.LookName ?? "none"}"));
        }
        if (snapshot.InvalidEntries.Count > 0)
        {
            writer.WriteLine($"Invalid profile files: {snapshot.InvalidEntries.Count.ToString(CultureInfo.InvariantCulture)}");
            foreach (ClientProfileCatalogEntry entry in snapshot.InvalidEntries)
            {
                writer.WriteLine($"  ! {Sanitize(entry.FileName)}: {entry.Error?.ToString() ?? "InvalidProfileFile"}: {Sanitize(entry.ErrorMessage)}");
            }
        }
    }

    private static void WriteShowNone(TextWriter stdout, bool json)
    {
        if (json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.profile.show");
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WriteBoolean("active", false);
                writer.WriteNull("profile");
                writer.WriteString("activeStatus", "none");
                writer.WriteNull("activeId");
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine("No active profile is set.");
        }
    }

    private static void WriteShow(TextWriter stdout, bool json, string id, ClientProfile profile, ClientProfileActiveState pointer, bool activeProfile)
    {
        if (json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.profile.show");
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WriteBoolean("active", activeProfile);
                writer.WritePropertyName("profile");
                WriteProfileObject(writer, id, profile, activeProfile);
                writer.WriteString("activeStatus", ActiveStatusText(pointer.Status));
                WriteNullableString(writer, "activeId", pointer.Id);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine($"Profile: {id}{(activeProfile ? " (active)" : string.Empty)}");
            stdout.WriteLine("Name: " + profile.Name);
            stdout.WriteLine("Server: " + FormatEndpoint(profile.ServerHost, profile.ServerPort));
            stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"FEC: generation={profile.FecGeneration}, repairs={profile.FecRepairs}, harq={(profile.Harq ? "true" : "false")}"));
            stdout.WriteLine("Reorder: " + (profile.Reorder ? "true" : "false"));
            stdout.WriteLine("ObfsPrefix: " + ObfsPrefixText(profile.ObfsPrefix));
            stdout.WriteLine("Carrier: " + CarrierText(profile.Carrier));
            stdout.WriteLine("UpstreamStreams: " + (profile.UpstreamStreams ? "true" : "false"));
            stdout.WriteLine("LookName: " + (profile.LookName ?? "none"));
            stdout.WriteLine("Password environment variable: " + profile.PasswordEnvironmentVariable);
            stdout.WriteLine("Password: <redacted>");
        }
    }

    private static void WriteProfileObject(Utf8JsonWriter writer, string id, ClientProfile profile, bool active)
    {
        writer.WriteStartObject();
        writer.WriteString("id", id);
        writer.WriteString("name", profile.Name);
        writer.WriteString("serverHost", profile.ServerHost);
        writer.WriteNumber("serverPort", profile.ServerPort);
        writer.WriteString("passwordEnvironmentVariable", profile.PasswordEnvironmentVariable);
        writer.WriteNumber("fecGeneration", profile.FecGeneration);
        writer.WriteNumber("fecRepairs", profile.FecRepairs);
        writer.WriteBoolean("harq", profile.Harq);
        writer.WriteBoolean("reorder", profile.Reorder);
        writer.WriteString("obfsPrefix", ObfsPrefixText(profile.ObfsPrefix));
        writer.WriteString("carrier", CarrierText(profile.Carrier));
        writer.WriteBoolean("upstreamStreams", profile.UpstreamStreams);
        WriteNullableString(writer, "lookName", profile.LookName);
        writer.WriteBoolean("active", active);
        writer.WriteEndObject();
    }

    private static void WriteActiveObject(Utf8JsonWriter writer, ClientProfileActiveState active)
    {
        writer.WriteStartObject();
        writer.WriteString("status", ActiveStatusText(active.Status));
        WriteNullableString(writer, "id", active.Id);
        WriteNullableString(writer, "message", active.Message);
        writer.WriteEndObject();
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static string ActiveStatusText(ClientProfileActiveStatus status) => status switch
    {
        ClientProfileActiveStatus.None => "none",
        ClientProfileActiveStatus.Active => "active",
        ClientProfileActiveStatus.MissingProfile => "missingProfile",
        ClientProfileActiveStatus.InvalidProfile => "invalidProfile",
        ClientProfileActiveStatus.InvalidActiveFile => "invalidActiveFile",
        _ => "invalid",
    };

    private static string ActiveErrorCode(ClientProfileActiveStatus status) => status switch
    {
        ClientProfileActiveStatus.MissingProfile => "E_PROFILE_ACTIVE_MISSING",
        ClientProfileActiveStatus.InvalidProfile => "E_PROFILE_ACTIVE_INVALID",
        ClientProfileActiveStatus.InvalidActiveFile => "E_PROFILE_ACTIVE_INVALID_FILE",
        _ => "E_PROFILE_ACTIVE_INVALID",
    };

    private static bool IsActive(ClientProfileActiveState active, string? id) =>
        active.Status == ClientProfileActiveStatus.Active && id is not null && string.Equals(active.Id, id, StringComparison.Ordinal);

    private static string FormatEndpoint(string host, int port) =>
        host.Contains(':', StringComparison.Ordinal) ? $"[{host}]:{port.ToString(CultureInfo.InvariantCulture)}" : $"{host}:{port.ToString(CultureInfo.InvariantCulture)}";

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
            builder.Append(char.IsControl(c) ? '?' : c);
        return builder.ToString();
    }

    /// <summary>Same suggested catalog id as the GUI share-import flow.</summary>
    internal static string Slugify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "profile";
        var builder = new StringBuilder();
        bool dashPending = false;
        foreach (char c in name.Trim().ToLowerInvariant())
        {
            bool simple = c is (>= 'a' and <= 'z') or (>= '0' and <= '9');
            if (!simple)
            {
                dashPending = true;
                continue;
            }
            if (dashPending && builder.Length > 0 && builder.Length < ClientProfileCatalog.MaxIdLength - 1)
                builder.Append('-');
            dashPending = false;
            if (builder.Length < ClientProfileCatalog.MaxIdLength)
                builder.Append(c);
        }
        string result = builder.ToString().Trim('-');
        if (result.Length == 0) result = "profile";
        if (!ClientProfileCatalog.IsValidId(result)) result = "profile";
        return result;
    }

    private static string ResolveDirectory(string? directory)
    {
        string candidate = string.IsNullOrEmpty(directory) ? DefaultProfileCatalogDirectory() : directory;
        try
        {
            return Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CommandLineException("--dir: the profile catalog directory path is not valid");
        }
    }

    private static (string Code, string Message) DescribeCatalogError(ClientProfileCatalogException ex) => ex.Error switch
    {
        ClientProfileCatalogError.InvalidId => ("E_PROFILE_INVALID_ID", ex.Message),
        ClientProfileCatalogError.ProfileNotFound => ("E_PROFILE_NOT_FOUND", ex.Message),
        ClientProfileCatalogError.InvalidProfile => ("E_PROFILE_INVALID", ex.Message),
        ClientProfileCatalogError.ProfileLimitReached => ("E_PROFILE_LIMIT_REACHED", ex.Message),
        ClientProfileCatalogError.InvalidProfileFile => ("E_PROFILE_INVALID_PROFILE_FILE", ex.Message),
        ClientProfileCatalogError.ActiveProfileMissing => ("E_PROFILE_ACTIVE_MISSING", ex.Message),
        ClientProfileCatalogError.ActiveProfileInvalid => ("E_PROFILE_ACTIVE_INVALID", ex.Message),
        ClientProfileCatalogError.InvalidActiveFile => ("E_PROFILE_ACTIVE_INVALID_FILE", ex.Message),
        ClientProfileCatalogError.IoFailure => ("E_PROFILE_IO_FAILURE", ex.Message),
        _ => ("E_PROFILE_CATALOG_" + ex.Error, ex.Message),
    };

    public static ProfileOptions Parse(string[] args)
    {
        if (args.Length == 0)
            throw new CommandLineException("profile requires a subcommand; supported: list, show, use (activate), delete, import, export, create");
        string subcommand = args[0] == "activate" ? "use" : args[0];
        if (subcommand is not ("list" or "show" or "use" or "delete" or "import" or "export" or "create"))
            throw new CommandLineException("unknown profile subcommand; supported: list, show, use (activate), delete, import, export, create");

        bool json = false;
        bool overwrite = false;
        bool shareUri = false;
        bool sawIdOption = false;
        bool sawUri = false;
        bool sawFile = false;
        bool sawPreset = false;
        bool sawServer = false;
        bool sawName = false;
        bool sawLookName = false;
        bool sawCarrier = false;
        bool sawEnvironment = false;
        string? directory = null;
        string? idOption = null;
        string? positionalId = null;
        string? uriText = null;
        string? filePath = null;
        string? presetText = null;
        string? serverText = null;
        string? nameText = null;
        string? lookNameText = null;
        string? carrierText = null;
        string? environmentText = null;

        for (int i = 1; i < args.Length; i++)
        {
            string raw = args[i];
            if (!raw.StartsWith("--", StringComparison.Ordinal))
            {
                if (raw.StartsWith('-', StringComparison.Ordinal)) throw new CommandLineException($"unknown option '{raw}' for profile {subcommand}");
                if (positionalId is not null) throw new CommandLineException($"unexpected argument for profile {subcommand}");
                positionalId = raw;
                continue;
            }
            int equals = raw.IndexOf('=', StringComparison.Ordinal);
            string option = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {option} requires a value");
                return args[++i];
            }
            void TakeNoValue()
            {
                if (inline is not null) throw new CommandLineException($"{option} takes no value");
            }

            switch (option)
            {
                case "--json": TakeNoValue(); json = true; break;
                case "--overwrite": TakeNoValue(); overwrite = true; break;
                case "--share-uri": TakeNoValue(); shareUri = true; break;
                case "--dir":
                    directory = TakeValue();
                    if (directory.Length == 0) throw new CommandLineException("--dir requires a non-empty value");
                    break;
                case "--id":
                    idOption = TakeValue(); sawIdOption = true;
                    if (idOption.Length == 0) throw new CommandLineException("--id requires a non-empty value");
                    break;
                case "--uri": uriText = TakeValue(); sawUri = true; break;
                case "--file":
                    filePath = TakeValue(); sawFile = true;
                    if (filePath.Length == 0) throw new CommandLineException("--file requires a non-empty path");
                    break;
                case "--preset":
                    presetText = TakeValue(); sawPreset = true;
                    break;
                case "--server":
                    serverText = TakeValue(); sawServer = true;
                    break;
                case "--name":
                    nameText = TakeValue(); sawName = true;
                    break;
                case "--look-name":
                    lookNameText = TakeValue(); sawLookName = true;
                    break;
                case "--carrier":
                    carrierText = TakeValue(); sawCarrier = true;
                    break;
                case "--env":
                    environmentText = TakeValue(); sawEnvironment = true;
                    break;
                default: throw new CommandLineException($"unknown option '{option}' for profile {subcommand}");
            }
        }

        if (sawIdOption && subcommand is not ("import" or "create")) throw new CommandLineException($"option --id is not valid for profile {subcommand}");
        if (overwrite && subcommand is not ("import" or "create")) throw new CommandLineException($"option --overwrite is not valid for profile {subcommand}");
        if ((sawUri || sawFile) && subcommand != "import")
            throw new CommandLineException($"option {(sawUri ? "--uri" : "--file")} is not valid for profile {subcommand}");
        if (shareUri && subcommand != "export") throw new CommandLineException($"option --share-uri is not valid for profile {subcommand}");
        if (sawPreset && subcommand != "create") throw new CommandLineException($"option --preset is not valid for profile {subcommand}");
        if (sawServer && subcommand != "create") throw new CommandLineException($"option --server is not valid for profile {subcommand}");
        if (sawName && subcommand != "create") throw new CommandLineException($"option --name is not valid for profile {subcommand}");
        if (sawLookName && subcommand != "create") throw new CommandLineException($"option --look-name is not valid for profile {subcommand}");
        if (sawCarrier && subcommand != "create") throw new CommandLineException($"option --carrier is not valid for profile {subcommand}");
        if (sawEnvironment && subcommand != "create") throw new CommandLineException($"option --env is not valid for profile {subcommand}");

        switch (subcommand)
        {
            case "list":
                if (positionalId is not null) throw new CommandLineException("unexpected argument for profile list");
                break;
            case "show":
                break;
            case "use":
            case "delete":
            case "export":
                if (positionalId is null) throw new CommandLineException($"profile {subcommand} requires a profile ID");
                break;
            case "import":
                if (positionalId is not null) throw new CommandLineException("profile import takes the profile ID with --id, not as a positional argument");
                if (sawUri == sawFile) throw new CommandLineException("profile import requires exactly one of --uri or --file");
                break;
            case "create":
                if (positionalId is not null) throw new CommandLineException("profile create takes the profile ID with --id, not as a positional argument");
                if (serverText is null) throw new CommandLineException("profile create requires --server HOST:PORT");
                break;
        }
        if (subcommand == "export" && shareUri && json)
            throw new CommandLineException("profile export --share-uri cannot be combined with --json; the share URI is secret output and JSON exports are secret-free");

        ClientPreset preset = ClientPresets.DefaultPreset;
        string? serverHost = null;
        int? serverPort = null;
        CarrierSelectionMode? carrier = null;
        if (subcommand == "create")
        {
            if (!ClientPresets.TryParse(presetText ?? ClientPresets.RecommendedId, out preset))
                throw new CommandLineException("--preset: expected recommended, upstream-compatible or basic");
            if (carrierText is not null)
            {
                carrier = carrierText.ToLowerInvariant() switch
                {
                    "auto" => CarrierSelectionMode.Auto,
                    "udp" => CarrierSelectionMode.Udp,
                    "fake-tcp" => CarrierSelectionMode.FakeTcp,
                    _ => throw new CommandLineException("--carrier: expected auto, udp or fake-tcp"),
                };
            }
            (serverHost, int parsedPort) = ParseCreateServer(serverText!);
            serverPort = parsedPort;
            try
            {
                ClientPresets.Create(preset, serverHost, parsedPort, name: nameText,
                    passwordEnvironmentVariable: environmentText ?? ShareProfile.DefaultPasswordEnvironmentVariable,
                    carrier: carrier, lookName: lookNameText);
            }
            catch (ClientProfileValidationException ex)
            {
                throw new CommandLineException(ex.Message);
            }
        }

        return new ProfileOptions(subcommand, json, directory, positionalId ?? idOption, uriText, filePath, overwrite, shareUri,
            Preset: preset, ServerHost: serverHost, ServerPort: serverPort, Name: nameText, LookName: lookNameText,
            Carrier: carrier, PasswordEnvironmentVariable: environmentText);
    }

    private static (string Host, int Port) ParseCreateServer(string value)
    {
        const string Error = "--server: expected HOST:PORT (bracket IPv6 literals, for example [::1]:443)";
        if (string.IsNullOrWhiteSpace(value)) throw new CommandLineException(Error);
        string host;
        string portText;
        if (value.StartsWith('[', StringComparison.Ordinal))
        {
            int close = value.IndexOf(']', StringComparison.Ordinal);
            if (close <= 1 || close + 1 >= value.Length || value[close + 1] != ':') throw new CommandLineException(Error);
            host = value[1..close];
            portText = value[(close + 2)..];
        }
        else
        {
            int colon = value.LastIndexOf(':');
            if (colon <= 0 || colon == value.Length - 1) throw new CommandLineException(Error);
            host = value[..colon];
            portText = value[(colon + 1)..];
            if (host.Contains(':', StringComparison.Ordinal)) throw new CommandLineException(Error);
        }
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new CommandLineException("--server: port must be an integer in 1..65535");
        if (!ShareHost.TryNormalize(host, out string normalized) || normalized == "*")
            throw new CommandLineException("--server: host must be an IPv4 address, IPv6 literal or DNS name");
        return (normalized, port);
    }

    private static void WriteFailure(TextWriter stdout, TextWriter stderr, bool json, string command, string code, string message)
    {
        if (json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", ErrorSchema);
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", false);
                writer.WriteString("command", command);
                writer.WriteString("code", code);
                writer.WriteString("message", message);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stderr.WriteLine($"tsubasa-sharp: {code}: {message}");
        }
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage:");
        writer.WriteLine("  tsubasa-sharp profile list [--json] [--dir PATH]");
        writer.WriteLine("  tsubasa-sharp profile show [ID] [--json] [--dir PATH]");
        writer.WriteLine("  tsubasa-sharp profile use ID [--json] [--dir PATH]");
        writer.WriteLine("  tsubasa-sharp profile activate ID [--json] [--dir PATH]    (alias of use)");
        writer.WriteLine("  tsubasa-sharp profile delete ID [--json] [--dir PATH]");
        writer.WriteLine("  tsubasa-sharp profile import (--uri TEXT | --file PATH) [--id ID] [--overwrite] [--json] [--dir PATH]");
        writer.WriteLine("  tsubasa-sharp profile create --server HOST:PORT [--preset recommended|upstream-compatible|basic] [--name NAME]");
        writer.WriteLine("                                    [--look-name NAME] [--carrier auto|udp|fake-tcp] [--env ENV] [--id ID] [--overwrite] [--json] [--dir PATH]");
        writer.WriteLine("  tsubasa-sharp profile export ID [--json | --share-uri] [--dir PATH]");
        writer.WriteLine("");
        writer.WriteLine("Profiles live in the same version-1 ClientProfileCatalog as the GUI (default: the current user's TsubasaSharp/profiles directory).");
        writer.WriteLine("--dir PATH selects another catalog directory. Profile files contain only a password environment-variable reference; plaintext passwords are never saved.");
        writer.WriteLine("");
        writer.WriteLine("list       Lists valid profiles (id, name, endpoint, env, FEC, HARQ, reorder, obfs, carrier, upstreamStreams, lookName) and invalid profile files; marks the active profile with '*'.");
        writer.WriteLine("json       schema=tsubasa-sharp.profile.list, v=1, ok=true, directory, active {status,id,message}, profiles [profile objects], invalid [entries].");
        writer.WriteLine("           active.status is none, active, missingProfile, invalidProfile or invalidActiveFile; an unusable active pointer is reported but list still exits 0.");
        writer.WriteLine("show       With no ID, shows the active profile. With an ID, shows that profile and whether it is active. No active pointer is a successful 'none' result; a broken active pointer exits 1.");
        writer.WriteLine("           json schema=tsubasa-sharp.profile.show, v=1, ok=true, active (bool), profile (object or null), activeStatus, activeId.");
        writer.WriteLine("use        Validates the profile and atomically persists the active pointer. It does not start, stop, or restart any client process; socks5 --profile PATH uses its explicit file.");
        writer.WriteLine("           json schema=tsubasa-sharp.profile.use, v=1, ok=true, profile, active {status,id,message}.");
        writer.WriteLine("delete     Deletes the profile file. If it was active, the pointer is intentionally left unchanged (matching the catalog/GUI) and now reports missingProfile.");
        writer.WriteLine("           json schema=tsubasa-sharp.profile.delete, v=1, ok=true, id, deleted, wasActive, active {status,id,message}, warning.");
        writer.WriteLine("import     Decodes exactly one share URI or UTF-8 share file with ShareImport. The profile id defaults to the GUI's slug of the share name; --id overrides it.");
        writer.WriteLine("           Existing ids require --overwrite. If no active profile is set, the imported id becomes active. The share password is never saved, printed, or put in JSON; set the profile's environment variable yourself.");
        writer.WriteLine("           json schema=tsubasa-sharp.profile.import, v=1, ok=true, profile, activated, passwordStored=false.");
        writer.WriteLine("create     Creates a profile from a named preset without reading, generating, saving, or printing a password. --preset defaults to recommended.");
        writer.WriteLine("           recommended: carrier auto, FEC generation=16 repairs=0, harq=false, reorder=false, obfsPrefix=tls (TLS-record outer obfuscation).");
        writer.WriteLine("           With --look-name NAME (a DNS name, not an IP address), QUIC look replaces outer obfuscation: obfsPrefix=off and the look name is saved.");
        writer.WriteLine("           Look runs over UDP only; --carrier auto stays on UDP for look, and fake-tcp cannot be combined with --look-name. Client profiles do not store a PQ policy;");
        writer.WriteLine("           setup server --preset recommended defaults to requiring hybrid PQ, while look handshakes are inherently hybrid PQ.");
        writer.WriteLine("           upstream-compatible (alias basic): explicit baseline opt-out: obfsPrefix=off, no look name, carrier auto, FEC 16/0, harq=false, reorder=false.");
        writer.WriteLine("           --carrier overrides the preset carrier. --name defaults to recommended-v1 or basic-v1. --env defaults to TSUBASA_PASSWORD.");
        writer.WriteLine("           The profile id defaults to the GUI slug of its name; --id overrides it. Existing ids require --overwrite.");
        writer.WriteLine("           If no active profile is set, the created id becomes active. FEC, HARQ, and reorder remain baseline compatibility fields for relay stream mode.");
        writer.WriteLine("           json schema=tsubasa-sharp.profile.create, v=1, ok=true, preset, profile, activated, passwordStored=false.");
        writer.WriteLine("export     Default and --json are secret-free ShareExport text/JSON (schema tsubasa-sharp.share.export, containsSecret=false, password never present) and do not read any secret.");
        writer.WriteLine("           --share-uri is SECRET OUTPUT: it reads the profile's password environment variable, prints a warning to stderr, and writes the full share URI (contains the password) to stdout.");
        writer.WriteLine("           --share-uri cannot be combined with --json. Missing/invalid environment passwords fail without echoing the value.");
        writer.WriteLine("");
        writer.WriteLine("Profile objects contain id, name, serverHost, serverPort, passwordEnvironmentVariable, fecGeneration, fecRepairs, harq, reorder, obfsPrefix, carrier, upstreamStreams, lookName, active.");
        writer.WriteLine("carrier is auto, udp or fake-tcp; upstreamStreams selects the upstream Tsubasa stream layer instead of TSMS/1; lookName is the optional QUIC look server name (null/none when off).");
        writer.WriteLine("Import and export preserve all three fields: share URIs/JSON exports include carrier, upstreamStreams (when true) and lookName (when set), and old URIs/exports without them still parse.");
        writer.WriteLine("Operational failures exit 1: non-JSON prints 'tsubasa-sharp: CODE: message' to stderr; --json prints schema tsubasa-sharp.profile.error, v=1, ok=false, command, code, message to stdout.");
        writer.WriteLine("Usage errors exit 2. Codes include E_PROFILE_INVALID_ID, E_PROFILE_NOT_FOUND, E_PROFILE_EXISTS, E_PROFILE_PASSWORD_MISSING, E_PROFILE_PASSWORD_INVALID,");
        writer.WriteLine("E_PROFILE_ACTIVE_MISSING, E_PROFILE_ACTIVE_INVALID, E_PROFILE_ACTIVE_INVALID_FILE, E_PROFILE_INVALID_PROFILE_FILE, E_PROFILE_LIMIT_REACHED, E_PROFILE_IO_FAILURE,");
        writer.WriteLine("E_PROFILE_PRESET_INVALID, E_SHARE_IMPORT_<ImportError>, E_SHARE_URI_<UriError> for import, and E_PROFILE_EXPORT_<UriError> when a stored profile cannot use the share schema.");
    }
}

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TsubasaSharp.Rollout;

internal enum RolloutJournalOperation
{
    Upgrade,
    Rollback,
}

internal sealed record RolloutJournal
{
    public required string TransactionId { get; init; }

    public required RolloutJournalOperation Operation { get; init; }

    public required string FromReleaseId { get; init; }

    public required string TargetReleaseId { get; init; }

    public required string BackupId { get; init; }

    public required RolloutState StateBefore { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

internal sealed record RolloutBackupMetadata
{
    public required string BackupId { get; init; }

    public required string ReleaseId { get; init; }

    public required string Version { get; init; }

    public required string Sha256 { get; init; }

    public required string PayloadDigest { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Reads and atomically replaces the rollout ledger, journal and backup metadata.</summary>
internal sealed class RolloutStore(RolloutLayout layout)
{
    private const string StateSchema = "tsubasa.rollout-state";
    private const string JournalSchema = "tsubasa.rollout-transaction";
    private const string BackupSchema = "tsubasa.release-backup";
    private const int SchemaVersion = 1;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        MaxDepth = 16,
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] StateFields =
    [
        "activeReleaseId", "activeVersion", "activeSha256",
        "previousReleaseId", "previousVersion", "previousSha256", "previousBackupId",
        "pendingTransactionId", "generation", "updatedAt",
    ];

    public RolloutLayout Layout { get; } = layout;

    public bool JournalExists => File.Exists(Layout.TransactionFilePath);

    public RolloutState ReadState()
    {
        var path = Layout.StateFilePath;
        if (!File.Exists(path))
        {
            return RolloutState.Empty;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RolloutStateException("The rollout state file could not be read.", ex);
        }

        using var document = ParseDocument(bytes, "rollout state");
        return ParseState(document.RootElement, "rollout state", requireSchema: true);
    }

    public void WriteState(RolloutState state)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", StateSchema);
            writer.WriteNumber("schemaVersion", SchemaVersion);
            WriteStateFields(writer, state);
            writer.WriteEndObject();
        }

        AtomicWrite(Layout.StateFilePath, buffer.WrittenSpan);
    }

    public RolloutJournal ReadJournal()
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(Layout.TransactionFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RolloutStateException("The transaction journal could not be read.", ex);
        }

        using var document = ParseDocument(bytes, "transaction journal");
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new RolloutStateException("The transaction journal must be a JSON object.");
        }

        var properties = ReadUniqueObject(root, "transaction journal");
        RequireSchema(properties, JournalSchema, "transaction journal");
        var transactionId = RequireString(properties, "transactionId", "transaction journal");
        RequireId(transactionId, "transaction journal transaction id");
        var operation = RequireString(properties, "operation", "transaction journal");
        var fromReleaseId = RequireString(properties, "fromReleaseId", "transaction journal");
        var targetReleaseId = RequireString(properties, "targetReleaseId", "transaction journal");
        var backupId = RequireString(properties, "backupId", "transaction journal");
        RequireId(fromReleaseId, "journal from release id");
        RequireId(targetReleaseId, "journal target release id");
        RequireId(backupId, "journal backup id");
        if (string.Equals(fromReleaseId, targetReleaseId, StringComparison.Ordinal))
        {
            throw new RolloutStateException("The transaction journal records the same source and target release.");
        }

        if (!properties.TryGetValue("stateBefore", out var stateBeforeElement))
        {
            throw new RolloutStateException("The transaction journal is missing stateBefore.");
        }

        var stateBefore = ParseState(stateBeforeElement, "journal stateBefore", requireSchema: false);
        if (!string.Equals(stateBefore.ActiveReleaseId, fromReleaseId, StringComparison.Ordinal))
        {
            throw new RolloutStateException("The transaction journal source release does not match stateBefore.");
        }

        if (stateBefore.PendingTransactionId is not null)
        {
            throw new RolloutStateException("The transaction journal stateBefore must not contain a pending transaction.");
        }

        RolloutJournalOperation parsedOperation;
        switch (operation)
        {
            case "upgrade":
                parsedOperation = RolloutJournalOperation.Upgrade;
                break;
            case "rollback":
                parsedOperation = RolloutJournalOperation.Rollback;
                break;
            default:
                throw new RolloutStateException($"The transaction journal operation '{operation}' is not recognized.");
        }

        var createdAt = RequireTimestamp(properties, "createdAt", "transaction journal");
        EnsureOnlyKeys(properties, ["schema", "schemaVersion", "transactionId", "operation", "fromReleaseId", "targetReleaseId", "backupId", "stateBefore", "createdAt"], "transaction journal");
        return new RolloutJournal
        {
            TransactionId = transactionId,
            Operation = parsedOperation,
            FromReleaseId = fromReleaseId,
            TargetReleaseId = targetReleaseId,
            BackupId = backupId,
            StateBefore = stateBefore,
            CreatedAt = createdAt,
        };
    }

    public void WriteJournal(RolloutJournal journal)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", JournalSchema);
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("transactionId", journal.TransactionId);
            writer.WriteString("operation", journal.Operation == RolloutJournalOperation.Upgrade ? "upgrade" : "rollback");
            writer.WriteString("fromReleaseId", journal.FromReleaseId);
            writer.WriteString("targetReleaseId", journal.TargetReleaseId);
            writer.WriteString("backupId", journal.BackupId);
            writer.WritePropertyName("stateBefore");
            writer.WriteStartObject();
            WriteStateFields(writer, journal.StateBefore);
            writer.WriteEndObject();
            writer.WriteString("createdAt", journal.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        AtomicWrite(Layout.TransactionFilePath, buffer.WrittenSpan);
    }

    public bool TryDeleteJournal()
    {
        try
        {
            if (File.Exists(Layout.TransactionFilePath))
            {
                File.Delete(Layout.TransactionFilePath);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public RolloutBackupMetadata ReadBackupMetadata(string backupId)
    {
        if (!PathRules.IsSafeId(backupId))
        {
            throw new RolloutStateException("The backup id is not a safe path segment.");
        }

        var path = Path.Combine(Layout.GetBackupDirectory(backupId), "backup.json");
        byte[] bytes;
        try
        {
            if (!File.Exists(path))
            {
                throw new RolloutStateException($"The backup metadata for '{backupId}' is missing.");
            }

            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RolloutStateException($"The backup metadata for '{backupId}' could not be read.", ex);
        }

        using var document = ParseDocument(bytes, "backup metadata");
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new RolloutStateException("Backup metadata must be a JSON object.");
        }

        var properties = ReadUniqueObject(root, "backup metadata");
        RequireSchema(properties, BackupSchema, "backup metadata");
        EnsureOnlyKeys(properties, ["schema", "schemaVersion", "backupId", "releaseId", "version", "sha256", "payloadDigest", "createdAt"], "backup metadata");
        var storedBackupId = RequireString(properties, "backupId", "backup metadata");
        var releaseId = RequireString(properties, "releaseId", "backup metadata");
        var version = RequireString(properties, "version", "backup metadata");
        var sha256 = RequireString(properties, "sha256", "backup metadata");
        var payloadDigest = RequireString(properties, "payloadDigest", "backup metadata");
        var createdAt = RequireTimestamp(properties, "createdAt", "backup metadata");
        if (!string.Equals(storedBackupId, backupId, StringComparison.Ordinal))
        {
            throw new RolloutStateException("The backup metadata belongs to a different backup id.");
        }

        RequireId(releaseId, "backup release id");
        if (!SemanticVersion.TryParse(version, out _))
        {
            throw new RolloutStateException("The backup metadata contains an invalid version.");
        }

        if (!PathRules.IsLowerHexSha256(sha256) || !PathRules.IsLowerHexSha256(payloadDigest))
        {
            throw new RolloutStateException("The backup metadata contains an invalid SHA-256 digest.");
        }

        return new RolloutBackupMetadata
        {
            BackupId = backupId,
            ReleaseId = releaseId,
            Version = version,
            Sha256 = sha256,
            PayloadDigest = payloadDigest,
            CreatedAt = createdAt,
        };
    }

    public static byte[] SerializeBackupMetadata(RolloutBackupMetadata metadata)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", BackupSchema);
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("backupId", metadata.BackupId);
            writer.WriteString("releaseId", metadata.ReleaseId);
            writer.WriteString("version", metadata.Version);
            writer.WriteString("sha256", metadata.Sha256);
            writer.WriteString("payloadDigest", metadata.PayloadDigest);
            writer.WriteString("createdAt", metadata.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public void AtomicWrite(string destinationPath, ReadOnlySpan<byte> content)
    {
        Directory.CreateDirectory(Layout.StagingDirectory);
        var parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var tempPath = Path.Combine(Layout.StagingDirectory, "write-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    /// <summary>Deletes leftover staging entries. Callers must hold the layout lock.</summary>
    public void CleanupStaging()
    {
        if (!Directory.Exists(Layout.StagingDirectory))
        {
            return;
        }

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(Layout.StagingDirectory))
            {
                FileSystemOps.TryDeleteDirectory(directory);
            }

            foreach (var file in Directory.EnumerateFiles(Layout.StagingDirectory))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void WriteStateFields(Utf8JsonWriter writer, RolloutState state)
    {
        if (state.ActiveReleaseId is not null)
        {
            writer.WriteString("activeReleaseId", state.ActiveReleaseId);
            writer.WriteString("activeVersion", state.ActiveVersion);
            writer.WriteString("activeSha256", state.ActiveSha256);
        }

        if (state.PreviousReleaseId is not null)
        {
            writer.WriteString("previousReleaseId", state.PreviousReleaseId);
            writer.WriteString("previousVersion", state.PreviousVersion);
            writer.WriteString("previousSha256", state.PreviousSha256);
            writer.WriteString("previousBackupId", state.PreviousBackupId);
        }

        if (state.PendingTransactionId is not null)
        {
            writer.WriteString("pendingTransactionId", state.PendingTransactionId);
        }

        writer.WriteNumber("generation", state.Generation);
        writer.WriteString("updatedAt", state.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
    }

    private static RolloutState ParseState(JsonElement element, string context, bool requireSchema)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new RolloutStateException($"The {context} must be a JSON object.");
        }

        var properties = ReadUniqueObject(element, context);
        if (requireSchema)
        {
            RequireSchema(properties, StateSchema, context);
        }

        var allowed = new List<string>(StateFields);
        if (requireSchema)
        {
            allowed.Add("schema");
            allowed.Add("schemaVersion");
        }

        EnsureOnlyKeys(properties, allowed, context);
        var activeReleaseId = OptionalString(properties, "activeReleaseId", context);
        var activeVersion = OptionalString(properties, "activeVersion", context);
        var activeSha256 = OptionalString(properties, "activeSha256", context);
        var previousReleaseId = OptionalString(properties, "previousReleaseId", context);
        var previousVersion = OptionalString(properties, "previousVersion", context);
        var previousSha256 = OptionalString(properties, "previousSha256", context);
        var previousBackupId = OptionalString(properties, "previousBackupId", context);
        var pendingTransactionId = OptionalString(properties, "pendingTransactionId", context);

        var hasActive = activeReleaseId is not null || activeVersion is not null || activeSha256 is not null;
        var hasAnyPrevious = previousReleaseId is not null || previousVersion is not null || previousSha256 is not null || previousBackupId is not null;
        if (hasActive)
        {
            if (activeReleaseId is null || activeVersion is null || activeSha256 is null)
            {
                throw new RolloutStateException($"The {context} has an incomplete active release.");
            }

            RequireId(activeReleaseId, context + " active release id");
            if (!SemanticVersion.TryParse(activeVersion, out _))
            {
                throw new RolloutStateException($"The {context} has an invalid active version.");
            }

            if (!PathRules.IsLowerHexSha256(activeSha256))
            {
                throw new RolloutStateException($"The {context} has an invalid active artifact digest.");
            }
        }

        if (hasAnyPrevious)
        {
            if (previousReleaseId is null || previousVersion is null || previousSha256 is null || previousBackupId is null)
            {
                throw new RolloutStateException($"The {context} has an incomplete previous release.");
            }

            RequireId(previousReleaseId, context + " previous release id");
            RequireId(previousBackupId, context + " previous backup id");
            if (!SemanticVersion.TryParse(previousVersion, out _))
            {
                throw new RolloutStateException($"The {context} has an invalid previous version.");
            }

            if (!PathRules.IsLowerHexSha256(previousSha256))
            {
                throw new RolloutStateException($"The {context} has an invalid previous artifact digest.");
            }

            if (!hasActive)
            {
                throw new RolloutStateException($"The {context} has a previous release without an active release.");
            }

            if (string.Equals(previousReleaseId, activeReleaseId, StringComparison.Ordinal))
            {
                throw new RolloutStateException($"The {context} records the active release as its own previous release.");
            }
        }

        if (pendingTransactionId is not null)
        {
            RequireId(pendingTransactionId, context + " pending transaction id");
            if (!hasActive)
            {
                throw new RolloutStateException($"The {context} has a pending transaction without an active release.");
            }
        }

        if (!properties.TryGetValue("generation", out var generationElement) || generationElement.ValueKind != JsonValueKind.Number ||
            !generationElement.TryGetInt64(out var generation) || generation < 0)
        {
            throw new RolloutStateException($"The {context} has a missing or invalid generation.");
        }

        var updatedAt = RequireTimestamp(properties, "updatedAt", context);
        return new RolloutState
        {
            ActiveReleaseId = activeReleaseId,
            ActiveVersion = activeVersion,
            ActiveSha256 = activeSha256,
            PreviousReleaseId = previousReleaseId,
            PreviousVersion = previousVersion,
            PreviousSha256 = previousSha256,
            PreviousBackupId = previousBackupId,
            PendingTransactionId = pendingTransactionId,
            Generation = generation,
            UpdatedAt = updatedAt,
        };
    }

    private static JsonDocument ParseDocument(byte[] bytes, string context)
    {
        try
        {
            return JsonDocument.Parse(bytes, DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new RolloutStateException($"The {context} is not valid JSON: {ex.Message}", ex);
        }
    }

    private static Dictionary<string, JsonElement> ReadUniqueObject(JsonElement element, string context)
    {
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
            {
                throw new RolloutStateException($"The {context} contains duplicate property '{property.Name}'.");
            }
        }

        return properties;
    }

    private static void EnsureOnlyKeys(Dictionary<string, JsonElement> properties, IReadOnlyList<string> allowed, string context)
    {
        foreach (var name in properties.Keys)
        {
            if (!allowed.Contains(name, StringComparer.Ordinal))
            {
                throw new RolloutStateException($"The {context} contains unknown property '{name}'.");
            }
        }
    }

    private static void RequireSchema(Dictionary<string, JsonElement> properties, string expectedSchema, string context)
    {
        if (!properties.TryGetValue("schema", out var schemaElement) || schemaElement.ValueKind != JsonValueKind.String ||
            !string.Equals(schemaElement.GetString(), expectedSchema, StringComparison.Ordinal))
        {
            throw new RolloutStateException($"The {context} has an unsupported schema.");
        }

        if (!properties.TryGetValue("schemaVersion", out var versionElement) || versionElement.ValueKind != JsonValueKind.Number ||
            !versionElement.TryGetInt32(out var version) || version != SchemaVersion)
        {
            throw new RolloutStateException($"The {context} has an unsupported schema version.");
        }
    }

    private static string RequireString(Dictionary<string, JsonElement> properties, string name, string context)
    {
        if (!properties.TryGetValue(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw new RolloutStateException($"The {context} is missing the string property '{name}'.");
        }

        return element.GetString()!;
    }

    private static string? OptionalString(Dictionary<string, JsonElement> properties, string name, string context)
    {
        if (!properties.TryGetValue(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new RolloutStateException($"The {context} property '{name}' must be a string or null.");
        }

        return element.GetString();
    }

    private static DateTimeOffset RequireTimestamp(Dictionary<string, JsonElement> properties, string name, string context)
    {
        var text = RequireString(properties, name, context);
        if (!text.EndsWith('Z') ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ||
            value.Offset != TimeSpan.Zero)
        {
            throw new RolloutStateException($"The {context} property '{name}' must be an ISO 8601 UTC timestamp.");
        }

        return value;
    }

    private static void RequireId(string value, string what)
    {
        if (!PathRules.IsSafeId(value))
        {
            throw new RolloutStateException($"The {what} is not a safe identifier.");
        }
    }
}

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Share;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliProfileCommandTests
{
    private const string TestPassphrase = "profile-test-password-0123456789abcdef";
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(30);

    private static string CliPath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");

    [Fact]
    public async Task Import_PersistsEnvironmentReferenceOnly_AndColdReloadFindsActiveProfile()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string envName = UniqueEnvName();
        ShareProfile share = CreateShare("Office Node", envName, TestPassphrase);
        string uriFile = Path.Combine(dir.Path, "share.txt");
        string uri = ShareUriCodec.Encode(share);
        await File.WriteAllTextAsync(uriFile, uri + "\n");

        CommandResult imported = await RunProfileAsync("import", "--file", uriFile, "--dir", catalogDir, "--json");
        Assert.Equal(0, imported.ExitCode);
        Assert.Equal(string.Empty, imported.Stderr);
        Assert.DoesNotContain(TestPassphrase, imported.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, imported.Stdout, StringComparison.Ordinal);
        JsonElement importRoot = ParseJson(imported.Stdout);
        Assert.Equal("tsubasa-sharp.profile.import", importRoot.GetProperty("schema").GetString());
        Assert.True(importRoot.GetProperty("ok").GetBoolean());
        Assert.True(importRoot.GetProperty("activated").GetBoolean());
        Assert.False(importRoot.GetProperty("passwordStored").GetBoolean());
        JsonElement importedProfile = importRoot.GetProperty("profile");
        Assert.Equal("office-node", importedProfile.GetProperty("id").GetString());
        Assert.Equal("Office Node", importedProfile.GetProperty("name").GetString());
        Assert.Equal("example.com", importedProfile.GetProperty("serverHost").GetString());
        Assert.Equal(443, importedProfile.GetProperty("serverPort").GetInt32());
        Assert.Equal(envName, importedProfile.GetProperty("passwordEnvironmentVariable").GetString());
        Assert.Equal(16, importedProfile.GetProperty("fecGeneration").GetInt32());
        Assert.Equal(8, importedProfile.GetProperty("fecRepairs").GetInt32());
        Assert.True(importedProfile.GetProperty("harq").GetBoolean());
        Assert.True(importedProfile.GetProperty("reorder").GetBoolean());
        Assert.Equal("tls", importedProfile.GetProperty("obfsPrefix").GetString());
        Assert.True(importedProfile.GetProperty("active").GetBoolean());

        string profilePath = Path.Combine(catalogDir, "office-node.profile.json");
        Assert.True(File.Exists(profilePath));
        string persisted = await File.ReadAllTextAsync(profilePath);
        Assert.DoesNotContain(TestPassphrase, persisted, StringComparison.Ordinal);
        Assert.DoesNotContain(uri, persisted, StringComparison.Ordinal);
        Assert.DoesNotContain("\"password\":", persisted, StringComparison.Ordinal);
        Assert.Contains("\"passwordEnvironmentVariable\": \"" + envName + "\"", persisted, StringComparison.Ordinal);
        Assert.Contains("\"obfsPrefix\": \"tls\"", persisted, StringComparison.Ordinal);

        // A separate catalog instance models a cold reload with no in-memory secret store.
        var reloaded = new ClientProfileCatalog(catalogDir);
        ClientProfileCatalogSnapshot snapshot = await reloaded.LoadAsync();
        ClientProfileCatalogEntry only = Assert.Single(snapshot.ValidEntries);
        Assert.Equal("office-node", only.Id);
        Assert.Equal(ClientProfileActiveStatus.Active, snapshot.Active.Status);
        Assert.Equal("office-node", snapshot.Active.Id);
        Assert.Equal(envName, only.Profile!.PasswordEnvironmentVariable);
        Assert.True(only.Profile.Harq);
        Assert.True(only.Profile.Reorder);
        Assert.Equal(ObfsPrefix.Tls, only.Profile.ObfsPrefix);
        Assert.Empty(snapshot.InvalidEntries);

        CommandResult jsonExport = await RunProfileAsync("export", "office-node", "--dir", catalogDir, "--json");
        Assert.Equal(0, jsonExport.ExitCode);
        Assert.Equal(string.Empty, jsonExport.Stderr);
        Assert.True(ShareExport.TryVerifyJson(jsonExport.Stdout.Trim(), out ShareExportError exportError), exportError.ToString());
        Assert.DoesNotContain(TestPassphrase, jsonExport.Stdout, StringComparison.Ordinal);
        JsonElement exportRoot = ParseJson(jsonExport.Stdout);
        Assert.Equal(ShareExport.Schema, exportRoot.GetProperty("schema").GetString());
        Assert.False(exportRoot.GetProperty("containsSecret").GetBoolean());
    }

    [Fact]
    public async Task ExplicitCarrier_IsPreservedByImportListShowExportAndShareUri()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string envName = UniqueEnvName();
        Environment.SetEnvironmentVariable(envName, TestPassphrase);
        try
        {
            ShareProfile share = CreateShare("Carrier Node", envName, TestPassphrase, carrier: CarrierSelectionMode.FakeTcp);
            CommandResult imported = await RunProfileAsync("import", "--uri", ShareUriCodec.Encode(share), "--dir", catalogDir, "--json");
            Assert.Equal(0, imported.ExitCode);
            Assert.Equal(string.Empty, imported.Stderr);
            Assert.Equal("fake-tcp", ParseJson(imported.Stdout).GetProperty("profile").GetProperty("carrier").GetString());
            ClientProfile persisted = await new ClientProfileCatalog(catalogDir).ReadAsync("carrier-node");
            Assert.Equal(CarrierSelectionMode.FakeTcp, persisted.Carrier);

            CommandResult list = await RunProfileAsync("list", "--dir", catalogDir, "--json");
            Assert.Equal(0, list.ExitCode);
            Assert.Equal("fake-tcp", ParseJson(list.Stdout).GetProperty("profiles")[0].GetProperty("carrier").GetString());
            CommandResult humanList = await RunProfileAsync("list", "--dir", catalogDir);
            Assert.Equal(0, humanList.ExitCode);
            Assert.Contains("carrier=fake-tcp", humanList.Stdout, StringComparison.Ordinal);

            CommandResult show = await RunProfileAsync("show", "carrier-node", "--dir", catalogDir, "--json");
            Assert.Equal(0, show.ExitCode);
            Assert.Equal("fake-tcp", ParseJson(show.Stdout).GetProperty("profile").GetProperty("carrier").GetString());
            CommandResult humanShow = await RunProfileAsync("show", "carrier-node", "--dir", catalogDir);
            Assert.Equal(0, humanShow.ExitCode);
            Assert.Contains("Carrier: fake-tcp", humanShow.Stdout, StringComparison.Ordinal);

            CommandResult jsonExport = await RunProfileAsync("export", "carrier-node", "--dir", catalogDir, "--json");
            Assert.Equal(0, jsonExport.ExitCode);
            Assert.Equal(string.Empty, jsonExport.Stderr);
            Assert.True(ShareExport.TryVerifyJson(jsonExport.Stdout.Trim(), out ShareExportError exportError), exportError.ToString());
            JsonElement exportRoot = ParseJson(jsonExport.Stdout);
            Assert.Equal(ShareExport.SchemaVersion, exportRoot.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("fake-tcp", exportRoot.GetProperty("profile").GetProperty("carrier").GetString());
            Assert.DoesNotContain(TestPassphrase, jsonExport.Stdout, StringComparison.Ordinal);

            CommandResult textExport = await RunProfileAsync("export", "carrier-node", "--dir", catalogDir);
            Assert.Equal(0, textExport.ExitCode);
            Assert.Contains("Carrier: fake-tcp", textExport.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(TestPassphrase, textExport.Stdout, StringComparison.Ordinal);

            CommandResult shareUri = await RunProfileAsync("export", "carrier-node", "--share-uri", "--dir", catalogDir);
            Assert.Equal(0, shareUri.ExitCode);
            Assert.Contains("warning:", shareUri.Stderr, StringComparison.Ordinal);
            Assert.True(ShareUriCodec.TryDecode(shareUri.Stdout.Trim(), out ShareProfile? decoded, out ShareUriError uriError), uriError.ToString());
            Assert.NotNull(decoded);
            Assert.Equal(CarrierSelectionMode.FakeTcp, decoded.Carrier);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task Use_AndAlias_PersistActivePointer_AcrossCatalogInstances_AndListShowReflectIt()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string envName = UniqueEnvName();
        var catalog = new ClientProfileCatalog(catalogDir);
        await catalog.SaveAsync("alpha", CreateProfile("Alpha", envName));
        await catalog.SaveAsync("beta", CreateProfile("Beta", envName));

        CommandResult use = await RunProfileAsync("use", "beta", "--dir", catalogDir, "--json");
        Assert.Equal(0, use.ExitCode);
        Assert.Equal(string.Empty, use.Stderr);
        JsonElement useRoot = ParseJson(use.Stdout);
        Assert.Equal("tsubasa-sharp.profile.use", useRoot.GetProperty("schema").GetString());
        Assert.True(useRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("beta", useRoot.GetProperty("profile").GetProperty("id").GetString());
        Assert.True(useRoot.GetProperty("profile").GetProperty("active").GetBoolean());
        Assert.Equal("active", useRoot.GetProperty("active").GetProperty("status").GetString());
        Assert.Equal("beta", useRoot.GetProperty("active").GetProperty("id").GetString());

        ClientProfileActiveState coldActive = await new ClientProfileCatalog(catalogDir).GetActiveAsync();
        Assert.Equal(ClientProfileActiveStatus.Active, coldActive.Status);
        Assert.Equal("beta", coldActive.Id);
        Assert.Equal("Beta", coldActive.Profile!.Name);

        CommandResult list = await RunProfileAsync("list", "--dir", catalogDir, "--json");
        Assert.Equal(0, list.ExitCode);
        JsonElement listRoot = ParseJson(list.Stdout);
        Assert.Equal("tsubasa-sharp.profile.list", listRoot.GetProperty("schema").GetString());
        Assert.Equal(Path.GetFullPath(catalogDir), listRoot.GetProperty("directory").GetString());
        Assert.Equal("active", listRoot.GetProperty("active").GetProperty("status").GetString());
        JsonElement[] profiles = listRoot.GetProperty("profiles").EnumerateArray().ToArray();
        Assert.Equal(new[] { "alpha", "beta" }, profiles.Select(p => p.GetProperty("id").GetString()).ToArray());
        Assert.False(profiles[0].GetProperty("active").GetBoolean());
        Assert.True(profiles[1].GetProperty("active").GetBoolean());
        Assert.Equal(0, listRoot.GetProperty("invalid").GetArrayLength());
        Assert.DoesNotContain(TestPassphrase, list.Stdout, StringComparison.Ordinal);

        CommandResult humanList = await RunProfileAsync("list", "--dir", catalogDir);
        Assert.Equal(0, humanList.ExitCode);
        Assert.Contains("Active profile: beta", humanList.Stdout, StringComparison.Ordinal);
        Assert.Contains("* beta\tBeta\texample.com:443", humanList.Stdout, StringComparison.Ordinal);
        Assert.Contains(" alpha\tAlpha\texample.com:443", humanList.Stdout, StringComparison.Ordinal);
        Assert.Contains("env=" + envName, humanList.Stdout, StringComparison.Ordinal);

        CommandResult show = await RunProfileAsync("show", "--dir", catalogDir, "--json");
        Assert.Equal(0, show.ExitCode);
        JsonElement showRoot = ParseJson(show.Stdout);
        Assert.True(showRoot.GetProperty("active").GetBoolean());
        Assert.Equal("active", showRoot.GetProperty("activeStatus").GetString());
        Assert.Equal("beta", showRoot.GetProperty("activeId").GetString());
        Assert.Equal("beta", showRoot.GetProperty("profile").GetProperty("id").GetString());

        CommandResult alias = await RunProfileAsync("activate", "alpha", "--dir", catalogDir);
        Assert.Equal(0, alias.ExitCode);
        Assert.Equal(string.Empty, alias.Stderr);
        Assert.Contains("Active profile set to 'alpha' (Alpha)", alias.Stdout, StringComparison.Ordinal);
        ClientProfileActiveState aliasActive = await new ClientProfileCatalog(catalogDir).GetActiveAsync();
        Assert.Equal("alpha", aliasActive.Id);

        CommandResult humanShow = await RunProfileAsync("show", "--dir", catalogDir);
        Assert.Equal(0, humanShow.ExitCode);
        Assert.Contains("Profile: alpha (active)", humanShow.Stdout, StringComparison.Ordinal);
        Assert.Contains("Password environment variable: " + envName, humanShow.Stdout, StringComparison.Ordinal);
        Assert.Contains("Password: <redacted>", humanShow.Stdout, StringComparison.Ordinal);
        CommandResult showOther = await RunProfileAsync("show", "beta", "--dir", catalogDir, "--json");
        Assert.Equal(0, showOther.ExitCode);
        JsonElement otherRoot = ParseJson(showOther.Stdout);
        Assert.False(otherRoot.GetProperty("active").GetBoolean());
        Assert.Equal("active", otherRoot.GetProperty("activeStatus").GetString());
        Assert.Equal("alpha", otherRoot.GetProperty("activeId").GetString());
        Assert.Equal("beta", otherRoot.GetProperty("profile").GetProperty("id").GetString());
    }

    [Fact]
    public async Task ShowAndList_ReportEmptyAndBrokenActivePointers_DeleteLeavesPointerUnchanged()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        var catalog = new ClientProfileCatalog(catalogDir);
        string envName = UniqueEnvName();

        CommandResult emptyList = await RunProfileAsync("list", "--dir", catalogDir, "--json");
        Assert.Equal(0, emptyList.ExitCode);
        JsonElement emptyRoot = ParseJson(emptyList.Stdout);
        Assert.Equal("none", emptyRoot.GetProperty("active").GetProperty("status").GetString());
        Assert.Equal(0, emptyRoot.GetProperty("profiles").GetArrayLength());
        CommandResult emptyShow = await RunProfileAsync("show", "--dir", catalogDir, "--json");
        Assert.Equal(0, emptyShow.ExitCode);
        JsonElement emptyShowRoot = ParseJson(emptyShow.Stdout);
        Assert.False(emptyShowRoot.GetProperty("active").GetBoolean());
        Assert.Equal(JsonValueKind.Null, emptyShowRoot.GetProperty("profile").ValueKind);
        Assert.Equal("none", emptyShowRoot.GetProperty("activeStatus").GetString());
        CommandResult emptyHumanShow = await RunProfileAsync("show", "--dir", catalogDir);
        Assert.Equal(0, emptyHumanShow.ExitCode);
        Assert.Equal("No active profile is set.\n", emptyHumanShow.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal));

        CommandResult missingUse = await RunProfileAsync("use", "missing", "--dir", catalogDir, "--json");
        Assert.Equal(1, missingUse.ExitCode);
        Assert.Equal(string.Empty, missingUse.Stderr);
        AssertError(ParseJson(missingUse.Stdout), "use", "E_PROFILE_NOT_FOUND");
        CommandResult missingDelete = await RunProfileAsync("delete", "missing", "--dir", catalogDir);
        Assert.Equal(1, missingDelete.ExitCode);
        Assert.Equal(string.Empty, missingDelete.Stdout);
        Assert.Contains("E_PROFILE_NOT_FOUND", missingDelete.Stderr, StringComparison.Ordinal);
        CommandResult invalidId = await RunProfileAsync("use", "../escape", "--dir", catalogDir, "--json");
        Assert.Equal(1, invalidId.ExitCode);
        AssertError(ParseJson(invalidId.Stdout), "use", "E_PROFILE_INVALID_ID");

        await catalog.SaveAsync("good", CreateProfile("Good", envName));
        await File.WriteAllTextAsync(Path.Combine(catalogDir, ClientProfileCatalog.ActiveFileName), "BAD ID\n");
        CommandResult invalidPointerList = await RunProfileAsync("list", "--dir", catalogDir, "--json");
        Assert.Equal(0, invalidPointerList.ExitCode);
        Assert.Equal("invalidActiveFile", ParseJson(invalidPointerList.Stdout).GetProperty("active").GetProperty("status").GetString());
        CommandResult invalidPointerShow = await RunProfileAsync("show", "--dir", catalogDir, "--json");
        Assert.Equal(1, invalidPointerShow.ExitCode);
        AssertError(ParseJson(invalidPointerShow.Stdout), "show", "E_PROFILE_ACTIVE_INVALID_FILE");

        await catalog.SetActiveIdAsync("good");
        CommandResult deleteActive = await RunProfileAsync("delete", "good", "--dir", catalogDir, "--json");
        Assert.Equal(0, deleteActive.ExitCode);
        Assert.Equal(string.Empty, deleteActive.Stderr);
        JsonElement deleteRoot = ParseJson(deleteActive.Stdout);
        Assert.Equal("tsubasa-sharp.profile.delete", deleteRoot.GetProperty("schema").GetString());
        Assert.True(deleteRoot.GetProperty("wasActive").GetBoolean());
        Assert.Equal("missingProfile", deleteRoot.GetProperty("active").GetProperty("status").GetString());
        Assert.Equal("good", deleteRoot.GetProperty("active").GetProperty("id").GetString());
        Assert.Contains("profile use ID", deleteRoot.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.False(await catalog.ExistsAsync("good"));

        var reloaded = new ClientProfileCatalog(catalogDir);
        ClientProfileCatalogSnapshot afterDelete = await reloaded.LoadAsync();
        Assert.Equal(ClientProfileActiveStatus.MissingProfile, afterDelete.Active.Status);
        Assert.Equal("good", afterDelete.Active.Id);
        CommandResult listAfterDelete = await RunProfileAsync("list", "--dir", catalogDir, "--json");
        Assert.Equal(0, listAfterDelete.ExitCode);
        Assert.Equal("missingProfile", ParseJson(listAfterDelete.Stdout).GetProperty("active").GetProperty("status").GetString());
        CommandResult showAfterDelete = await RunProfileAsync("show", "--dir", catalogDir, "--json");
        Assert.Equal(1, showAfterDelete.ExitCode);
        AssertError(ParseJson(showAfterDelete.Stdout), "show", "E_PROFILE_ACTIVE_MISSING");

        await catalog.SaveAsync("gone", CreateProfile("Gone", envName));
        await catalog.SetActiveIdAsync("gone");
        CommandResult deleteText = await RunProfileAsync("delete", "gone", "--dir", catalogDir);
        Assert.Equal(0, deleteText.ExitCode);
        Assert.Contains("Deleted profile 'gone'.", deleteText.Stdout, StringComparison.Ordinal);
        Assert.Contains("warning:", deleteText.Stderr, StringComparison.Ordinal);
        Assert.Contains("profile use ID", deleteText.Stderr, StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(catalogDir, "corrupt.profile.json"), "not-json");
        await File.WriteAllTextAsync(Path.Combine(catalogDir, ClientProfileCatalog.ActiveFileName), "corrupt\n");
        CommandResult corruptList = await RunProfileAsync("list", "--dir", catalogDir, "--json");
        Assert.Equal(0, corruptList.ExitCode);
        JsonElement corruptRoot = ParseJson(corruptList.Stdout);
        Assert.Equal("invalidProfile", corruptRoot.GetProperty("active").GetProperty("status").GetString());
        JsonElement badEntry = Assert.Single(corruptRoot.GetProperty("invalid").EnumerateArray());
        Assert.Equal("corrupt", badEntry.GetProperty("id").GetString());
        Assert.Equal("InvalidProfileFile", badEntry.GetProperty("error").GetString());
        CommandResult corruptShow = await RunProfileAsync("show", "--dir", catalogDir, "--json");
        Assert.Equal(1, corruptShow.ExitCode);
        AssertError(ParseJson(corruptShow.Stdout), "show", "E_PROFILE_ACTIVE_INVALID");
        CommandResult corruptListText = await RunProfileAsync("list", "--dir", catalogDir);
        Assert.Equal(0, corruptListText.ExitCode);
        Assert.Contains("ERROR invalid profile 'corrupt'", corruptListText.Stdout, StringComparison.Ordinal);
        Assert.Contains("Invalid profile files: 1", corruptListText.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_IsSecretFreeByDefault_AndShareUriReadsEnvironmentWithoutLeakingToStderr()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string envName = UniqueEnvName();
        var catalog = new ClientProfileCatalog(catalogDir);
        await catalog.SaveAsync("office", CreateProfile("Office", envName));
        Environment.SetEnvironmentVariable(envName, null);
        try
        {
            CommandResult plain = await RunProfileAsync("export", "office", "--dir", catalogDir);
            Assert.Equal(0, plain.ExitCode);
            Assert.Equal(string.Empty, plain.Stderr);
            Assert.Contains("Tsubasa-Sharp share profile (secret-free)", plain.Stdout, StringComparison.Ordinal);
            Assert.Contains("Password: <redacted>", plain.Stdout, StringComparison.Ordinal);
            Assert.Contains("not an encrypted backup", plain.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(TestPassphrase, plain.Stdout, StringComparison.Ordinal);

            CommandResult jsonWithoutSecret = await RunProfileAsync("export", "office", "--dir", catalogDir, "--json");
            Assert.Equal(0, jsonWithoutSecret.ExitCode);
            Assert.Equal(string.Empty, jsonWithoutSecret.Stderr);
            Assert.True(ShareExport.TryVerifyJson(jsonWithoutSecret.Stdout.Trim(), out ShareExportError verifyError), verifyError.ToString());
            Assert.DoesNotContain(TestPassphrase, jsonWithoutSecret.Stdout, StringComparison.Ordinal);
            using (JsonDocument doc = JsonDocument.Parse(jsonWithoutSecret.Stdout))
            {
                Assert.False(doc.RootElement.GetProperty("containsSecret").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("encrypted").GetBoolean());
                Assert.Equal(envName, doc.RootElement.GetProperty("profile").GetProperty("passwordEnvironmentVariable").GetString());
                Assert.False(doc.RootElement.GetProperty("profile").TryGetProperty("password", out _));
                Assert.False(doc.RootElement.GetProperty("profile").TryGetProperty("secret", out _));
            }

            CommandResult missing = await RunProfileAsync("export", "office", "--share-uri", "--dir", catalogDir);
            Assert.Equal(1, missing.ExitCode);
            Assert.Equal(string.Empty, missing.Stdout);
            Assert.Contains("E_PROFILE_PASSWORD_MISSING", missing.Stderr, StringComparison.Ordinal);
            Assert.Contains(envName, missing.Stderr, StringComparison.Ordinal);

            Environment.SetEnvironmentVariable(envName, "tiny-secret");
            CommandResult tooShort = await RunProfileAsync("export", "office", "--share-uri", "--dir", catalogDir);
            Assert.Equal(1, tooShort.ExitCode);
            Assert.Equal(string.Empty, tooShort.Stdout);
            Assert.Contains("E_PROFILE_PASSWORD_INVALID", tooShort.Stderr, StringComparison.Ordinal);
            Assert.Contains("PasswordTooShort", tooShort.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("tiny-secret", tooShort.Stderr, StringComparison.Ordinal);

            Environment.SetEnvironmentVariable(envName, TestPassphrase);
            CommandResult uriResult = await RunProfileAsync("export", "office", "--share-uri", "--dir", catalogDir);
            Assert.Equal(0, uriResult.ExitCode);
            Assert.Contains("warning:", uriResult.Stderr, StringComparison.Ordinal);
            Assert.Contains(ShareUriCodec.SecretWarning, uriResult.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(TestPassphrase, uriResult.Stderr, StringComparison.Ordinal);
            string[] lines = uriResult.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal).Trim().Split('\n');
            Assert.Single(lines);
            Assert.StartsWith("tsubasa-sharp://v1/share?", lines[0], StringComparison.Ordinal);
            ShareImportResult decoded = ShareImport.ImportText(lines[0]);
            Assert.True(decoded.Success, decoded.Message);
            Assert.Equal(TestPassphrase, decoded.Profile!.Password);
            Assert.Equal("Office", decoded.Profile.Name);
            Assert.Equal(envName, decoded.Profile.PasswordEnvironmentVariable);
            Assert.Equal(16, decoded.Profile.FecGeneration);
            Assert.Equal(8, decoded.Profile.FecRepairs);
            Assert.True(decoded.Profile.Harq);
            Assert.True(decoded.Profile.Reorder);
            Assert.Equal(ObfsPrefix.Tls, decoded.Profile.ObfsPrefix);

            CommandResult jsonWithSecret = await RunProfileAsync("export", "office", "--dir", catalogDir, "--json");
            Assert.Equal(0, jsonWithSecret.ExitCode);
            Assert.Equal(jsonWithoutSecret.Stdout, jsonWithSecret.Stdout);
            Assert.DoesNotContain(TestPassphrase, jsonWithSecret.Stdout, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task Import_HandlesCollisionsOverwriteCustomIdSlugAndInvalidInputs()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string envName = UniqueEnvName();
        string uriFile = Path.Combine(dir.Path, "share.txt");
        ShareProfile first = CreateShare("Node One", envName, TestPassphrase);
        await File.WriteAllTextAsync(uriFile, ShareUriCodec.Encode(first));

        CommandResult custom = await RunProfileAsync("import", "--file", uriFile, "--id", "custom-node", "--dir", catalogDir, "--json");
        Assert.Equal(0, custom.ExitCode);
        JsonElement customRoot = ParseJson(custom.Stdout);
        Assert.Equal("custom-node", customRoot.GetProperty("profile").GetProperty("id").GetString());
        Assert.True(customRoot.GetProperty("activated").GetBoolean());
        Assert.Equal("custom-node", (await new ClientProfileCatalog(catalogDir).GetActiveAsync()).Id);

        CommandResult collision = await RunProfileAsync("import", "--file", uriFile, "--id", "custom-node", "--dir", catalogDir, "--json");
        Assert.Equal(1, collision.ExitCode);
        Assert.Equal(string.Empty, collision.Stderr);
        AssertError(ParseJson(collision.Stdout), "import", "E_PROFILE_EXISTS");
        var check = new ClientProfileCatalog(catalogDir);
        Assert.Equal(443, (await check.ReadAsync("custom-node")).ServerPort);

        ShareProfile updated = CreateShare("Node One", envName, TestPassphrase, port: 8443, fecRepairs: 3);
        await File.WriteAllTextAsync(uriFile, ShareUriCodec.Encode(updated));
        CommandResult overwrite = await RunProfileAsync("import", "--file", uriFile, "--id", "custom-node", "--overwrite", "--dir", catalogDir, "--json");
        Assert.Equal(0, overwrite.ExitCode);
        JsonElement overwriteRoot = ParseJson(overwrite.Stdout);
        Assert.False(overwriteRoot.GetProperty("activated").GetBoolean());
        Assert.True(overwriteRoot.GetProperty("profile").GetProperty("active").GetBoolean());
        var reloaded = new ClientProfileCatalog(catalogDir);
        ClientProfile afterOverwrite = await reloaded.ReadAsync("custom-node");
        Assert.Equal(8443, afterOverwrite.ServerPort);
        Assert.Equal(3, afterOverwrite.FecRepairs);
        Assert.Equal("custom-node", (await reloaded.GetActiveAsync()).Id);

        // Default ids use the same slug as the GUI; an existing active profile does not get replaced.
        await File.WriteAllTextAsync(uriFile, ShareUriCodec.Encode(first));
        CommandResult slugged = await RunProfileAsync("import", "--file", uriFile, "--dir", catalogDir, "--json");
        Assert.Equal(0, slugged.ExitCode);
        JsonElement slugRoot = ParseJson(slugged.Stdout);
        Assert.Equal("node-one", slugRoot.GetProperty("profile").GetProperty("id").GetString());
        Assert.False(slugRoot.GetProperty("activated").GetBoolean());
        Assert.Equal("custom-node", (await new ClientProfileCatalog(catalogDir).GetActiveAsync()).Id);

        string invalidUri = "not-a-share-uri";
        CommandResult badUri = await RunProfileAsync("import", "--uri", invalidUri, "--dir", catalogDir, "--json");
        Assert.Equal(1, badUri.ExitCode);
        Assert.Equal(string.Empty, badUri.Stderr);
        AssertError(ParseJson(badUri.Stdout), "import", "E_SHARE_URI_InvalidScheme");
        Assert.DoesNotContain(invalidUri, badUri.Stdout, StringComparison.Ordinal);
        CommandResult missingFile = await RunProfileAsync("import", "--file", Path.Combine(dir.Path, "absent.txt"), "--dir", catalogDir, "--json");
        Assert.Equal(1, missingFile.ExitCode);
        AssertError(ParseJson(missingFile.Stdout), "import", "E_SHARE_IMPORT_IoFailure");
        string plainUriFile = Path.Combine(dir.Path, "plain.txt");
        await File.WriteAllTextAsync(plainUriFile, "not-a-share-uri");
        CommandResult plainBadUri = await RunProfileAsync("import", "--file", plainUriFile, "--dir", catalogDir);
        Assert.Equal(1, plainBadUri.ExitCode);
        Assert.Equal(string.Empty, plainBadUri.Stdout);
        Assert.Contains("E_SHARE_URI_InvalidScheme", plainBadUri.Stderr, StringComparison.Ordinal);

        string emptyCatalog = Path.Combine(dir.Path, "empty-profiles");
        ShareProfile unicode = CreateShare("节点一", envName, TestPassphrase);
        await File.WriteAllTextAsync(uriFile, ShareUriCodec.Encode(unicode));
        CommandResult fallback = await RunProfileAsync("import", "--file", uriFile, "--dir", emptyCatalog, "--json");
        Assert.Equal(0, fallback.ExitCode);
        Assert.Equal("profile", ParseJson(fallback.Stdout).GetProperty("profile").GetProperty("id").GetString());
        Assert.Equal("profile", (await new ClientProfileCatalog(emptyCatalog).GetActiveAsync()).Id);
    }

    [Fact]
    public void Parse_RejectsMisuseAndSlugifyMapsNamesLikeGui()
    {
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(Array.Empty<string>()));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "unknown" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "use" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "show", "one", "two" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "list", "--id", "one" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "use", "one", "--overwrite" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "use", "one", "--uri", "x" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "export", "one", "--share-uri", "--json" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "import", "--uri", "x", "--file", "y" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "import", "--dir", "where" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "list", "--json=true" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "list", "--dir" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "use", "one", "--dir", "" }));

        ProfileOptions alias = ProfileCommand.Parse(new[] { "activate", "one", "--dir", "where" });
        Assert.Equal("use", alias.Subcommand);
        Assert.Equal("one", alias.Id);
        Assert.Equal("where", alias.Directory);
        ProfileOptions imported = ProfileCommand.Parse(new[] { "import", "--uri=x", "--id", "custom", "--overwrite", "--json" });
        Assert.Equal("import", imported.Subcommand);
        Assert.Equal("x", imported.UriText);
        Assert.Equal("custom", imported.Id);
        Assert.True(imported.Overwrite);
        Assert.True(imported.Json);

        Assert.Equal("office-node", ProfileCommand.Slugify("  Office Node  "));
        Assert.Equal("a-b", ProfileCommand.Slugify("A__b!"));
        Assert.Equal("profile", ProfileCommand.Slugify("节点一"));
        Assert.Equal("profile", ProfileCommand.Slugify(""));
        Assert.Equal(40, ProfileCommand.Slugify(new string('a', 80)).Length);
    }

    [Fact]
    public async Task CliProcess_ProfileRouting_PersistsAcrossProcesses_AndExitCodesAreStable()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string envName = UniqueEnvName();
        string uriFile = Path.Combine(dir.Path, "share.txt");
        await File.WriteAllTextAsync(uriFile, ShareUriCodec.Encode(CreateShare("Process Node", envName, TestPassphrase)));

        CliProcessResult imported = await RunCliAsync(new[] { "profile", "import", "--file", uriFile, "--dir", catalogDir, "--json" });
        Assert.Equal(0, imported.ExitCode);
        Assert.Equal(string.Empty, imported.Stderr);
        Assert.DoesNotContain(TestPassphrase, imported.Stdout, StringComparison.Ordinal);
        Assert.Equal("process-node", ParseJson(imported.Stdout).GetProperty("profile").GetProperty("id").GetString());

        // This is a second CLI process: only the persisted catalog carries state forward.
        CliProcessResult listed = await RunCliAsync(new[] { "profile", "list", "--dir", catalogDir, "--json" });
        Assert.Equal(0, listed.ExitCode);
        Assert.Equal(string.Empty, listed.Stderr);
        JsonElement listRoot = ParseJson(listed.Stdout);
        Assert.Equal("active", listRoot.GetProperty("active").GetProperty("status").GetString());
        Assert.Equal("process-node", listRoot.GetProperty("active").GetProperty("id").GetString());
        JsonElement profile = Assert.Single(listRoot.GetProperty("profiles").EnumerateArray());
        Assert.Equal("Process Node", profile.GetProperty("name").GetString());
        Assert.True(profile.GetProperty("active").GetBoolean());

        CliProcessResult shown = await RunCliAsync(new[] { "profile", "show", "--dir", catalogDir, "--json" });
        Assert.Equal(0, shown.ExitCode);
        Assert.Equal("process-node", ParseJson(shown.Stdout).GetProperty("profile").GetProperty("id").GetString());

        CliProcessResult badSubcommand = await RunCliAsync(new[] { "profile", "nonsense" });
        Assert.Equal(2, badSubcommand.ExitCode);
        Assert.Equal(string.Empty, badSubcommand.Stdout);
        Assert.Contains("unknown profile subcommand", badSubcommand.Stderr, StringComparison.Ordinal);
        Assert.Contains("Try 'tsubasa-sharp profile --help'.", badSubcommand.Stderr, StringComparison.Ordinal);

        CliProcessResult missingId = await RunCliAsync(new[] { "profile", "use" });
        Assert.Equal(2, missingId.ExitCode);
        Assert.Equal(string.Empty, missingId.Stdout);
        Assert.Contains("requires a profile ID", missingId.Stderr, StringComparison.Ordinal);

        CliProcessResult combined = await RunCliAsync(new[] { "profile", "export", "process-node", "--share-uri", "--json", "--dir", catalogDir });
        Assert.Equal(2, combined.ExitCode);
        Assert.Equal(string.Empty, combined.Stdout);
        Assert.Contains("cannot be combined with --json", combined.Stderr, StringComparison.Ordinal);

        CliProcessResult badUri = await RunCliAsync(new[] { "profile", "import", "--uri", "not-a-share-uri", "--dir", catalogDir, "--json" });
        Assert.Equal(1, badUri.ExitCode);
        Assert.Equal(string.Empty, badUri.Stderr);
        AssertError(ParseJson(badUri.Stdout), "import", "E_SHARE_URI_InvalidScheme");
        Assert.DoesNotContain("not-a-share-uri", badUri.Stdout, StringComparison.Ordinal);

        CliProcessResult missingUse = await RunCliAsync(new[] { "profile", "use", "missing", "--dir", catalogDir });
        Assert.Equal(1, missingUse.ExitCode);
        Assert.Equal(string.Empty, missingUse.Stdout);
        Assert.Contains("E_PROFILE_NOT_FOUND", missingUse.Stderr, StringComparison.Ordinal);

        CliProcessResult help = await RunCliAsync(new[] { "profile", "--help" });
        Assert.Equal(0, help.ExitCode);
        Assert.Equal(string.Empty, help.Stderr);
        Assert.Contains("profile export ID [--json | --share-uri]", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("--share-uri is SECRET OUTPUT", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp.profile.error", help.Stdout, StringComparison.Ordinal);

        CliProcessResult generalHelp = await RunCliAsync(new[] { "--help" });
        Assert.Equal(0, generalHelp.ExitCode);
        Assert.Contains("tsubasa-sharp profile <list|show|use|delete|import|export|create>", generalHelp.Stdout, StringComparison.Ordinal);
    }

    private static void AssertError(JsonElement root, string command, string code)
    {
        Assert.Equal(ProfileCommand.ErrorSchema, root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(command, root.GetProperty("command").GetString());
        Assert.Equal(code, root.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("message").GetString()));
        AssertJsonPropertyNames(root, "schema", "v", "ok", "command", "code", "message");
    }

    private static void AssertJsonPropertyNames(JsonElement element, params string[] expected)
    {
        string[] actual = element.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        string[] wanted = expected.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(wanted, actual);
    }

    private static JsonElement ParseJson(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Create_DefaultRecommended_PersistsAndRoundTripsSharing()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string envName = UniqueEnvName();

        CommandResult created = await RunProfileAsync("create", "--server", "EXAMPLE.com:443", "--dir", catalogDir, "--env", envName, "--json");

        Assert.Equal(0, created.ExitCode);
        Assert.Equal(string.Empty, created.Stderr);
        JsonElement root = ParseJson(created.Stdout);
        Assert.Equal("tsubasa-sharp.profile.create", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("recommended", root.GetProperty("preset").GetString());
        Assert.True(root.GetProperty("activated").GetBoolean());
        Assert.False(root.GetProperty("passwordStored").GetBoolean());
        JsonElement profile = root.GetProperty("profile");
        Assert.Equal("recommended-v1", profile.GetProperty("id").GetString());
        Assert.Equal("recommended-v1", profile.GetProperty("name").GetString());
        Assert.Equal("example.com", profile.GetProperty("serverHost").GetString());
        Assert.Equal(443, profile.GetProperty("serverPort").GetInt32());
        Assert.Equal(envName, profile.GetProperty("passwordEnvironmentVariable").GetString());
        Assert.Equal(16, profile.GetProperty("fecGeneration").GetInt32());
        Assert.Equal(0, profile.GetProperty("fecRepairs").GetInt32());
        Assert.False(profile.GetProperty("harq").GetBoolean());
        Assert.False(profile.GetProperty("reorder").GetBoolean());
        Assert.Equal("tls", profile.GetProperty("obfsPrefix").GetString());
        Assert.Equal("auto", profile.GetProperty("carrier").GetString());
        Assert.False(profile.GetProperty("upstreamStreams").GetBoolean());
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("lookName").ValueKind);
        Assert.True(profile.GetProperty("active").GetBoolean());
        Assert.DoesNotContain("\"password\":", created.Stdout, StringComparison.Ordinal);

        string persisted = await File.ReadAllTextAsync(Path.Combine(catalogDir, "recommended-v1.profile.json"));
        Assert.DoesNotContain("\"password\":", persisted, StringComparison.Ordinal);
        Assert.Contains("\"obfsPrefix\": \"tls\"", persisted, StringComparison.Ordinal);
        var catalog = new ClientProfileCatalog(catalogDir);
        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        Assert.Equal("recommended-v1", snapshot.Active.Id);
        Assert.Equal(ClientPresets.Create(ClientPreset.Recommended, "example.com", 443, passwordEnvironmentVariable: envName), snapshot.ValidEntries.Single().Profile);

        CommandResult export = await RunProfileAsync("export", "recommended-v1", "--dir", catalogDir, "--json");
        Assert.Equal(0, export.ExitCode);
        Assert.Equal(string.Empty, export.Stderr);
        Assert.True(ShareExport.TryVerifyJson(export.Stdout.Trim(), out ShareExportError exportError), exportError.ToString());
        Assert.True(ShareExport.TryReadJson(export.Stdout.Trim(), out ShareExportProfile? exported, out exportError), exportError.ToString());
        Assert.Equal(ObfsPrefix.Tls, exported!.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, exported.Carrier);
        Assert.Null(exported.LookName);

        string? oldValue = Environment.GetEnvironmentVariable(envName);
        try
        {
            Environment.SetEnvironmentVariable(envName, TestPassphrase);
            CommandResult uriResult = await RunProfileAsync("export", "recommended-v1", "--share-uri", "--dir", catalogDir);
            Assert.Equal(0, uriResult.ExitCode);
            Assert.Contains("secret", uriResult.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(TestPassphrase, uriResult.Stderr, StringComparison.Ordinal);
            ShareImportResult imported = ShareImport.ImportText(uriResult.Stdout.Trim());
            Assert.True(imported.Success, imported.Message);
            ShareProfile share = imported.Profile!;
            Assert.Equal(TestPassphrase, share.Password);
            Assert.Equal("recommended-v1", share.Name);
            Assert.Equal("example.com", share.ServerHost);
            Assert.Equal(443, share.ServerPort);
            Assert.Equal(envName, share.PasswordEnvironmentVariable);
            Assert.Equal(ObfsPrefix.Tls, share.ObfsPrefix);
            Assert.Equal(CarrierSelectionMode.Auto, share.Carrier);
            Assert.Equal(16, share.FecGeneration);
            Assert.Equal(0, share.FecRepairs);
            Assert.False(share.Harq);
            Assert.False(share.Reorder);
            Assert.Null(share.LookName);
            Assert.Equal(snapshot.ValidEntries.Single().Profile, share.ToClientProfile());
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, oldValue);
        }
    }

    [Fact]
    public async Task Create_RecommendedLookAndBasicAlias_PreserveFieldsAndExistingActiveProfile()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");

        CommandResult look = await RunProfileAsync("create", "--server", "[2001:DB8::7]:8443", "--name", "Look Node", "--look-name", "edge.example.com", "--dir", catalogDir, "--json");

        Assert.Equal(0, look.ExitCode);
        Assert.Equal(string.Empty, look.Stderr);
        JsonElement lookRoot = ParseJson(look.Stdout);
        Assert.Equal("recommended", lookRoot.GetProperty("preset").GetString());
        Assert.True(lookRoot.GetProperty("activated").GetBoolean());
        JsonElement lookProfile = lookRoot.GetProperty("profile");
        Assert.Equal("look-node", lookProfile.GetProperty("id").GetString());
        Assert.Equal("Look Node", lookProfile.GetProperty("name").GetString());
        Assert.Equal("2001:db8::7", lookProfile.GetProperty("serverHost").GetString());
        Assert.Equal(8443, lookProfile.GetProperty("serverPort").GetInt32());
        Assert.Equal("off", lookProfile.GetProperty("obfsPrefix").GetString());
        Assert.Equal("auto", lookProfile.GetProperty("carrier").GetString());
        Assert.Equal("edge.example.com", lookProfile.GetProperty("lookName").GetString());
        Assert.Equal(16, lookProfile.GetProperty("fecGeneration").GetInt32());
        Assert.Equal(0, lookProfile.GetProperty("fecRepairs").GetInt32());
        Assert.False(lookProfile.GetProperty("harq").GetBoolean());
        Assert.False(lookProfile.GetProperty("reorder").GetBoolean());
        ClientProfile expectedLook = ClientPresets.Create(ClientPreset.Recommended, "2001:db8::7", 8443, name: "Look Node", lookName: "edge.example.com");
        var catalog = new ClientProfileCatalog(catalogDir);
        Assert.Equal(expectedLook, (await catalog.LoadAsync()).ValidEntries.Single().Profile);

        CommandResult lookExport = await RunProfileAsync("export", "look-node", "--dir", catalogDir, "--json");
        Assert.Equal(0, lookExport.ExitCode);
        Assert.True(ShareExport.TryReadJson(lookExport.Stdout.Trim(), out ShareExportProfile? exportedLook, out ShareExportError exportError), exportError.ToString());
        Assert.Equal("edge.example.com", exportedLook!.LookName);
        Assert.Equal(ObfsPrefix.Off, exportedLook.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, exportedLook.Carrier);

        CommandResult baseline = await RunProfileAsync("create", "--server", "vpn.example.com:443", "--preset", "basic", "--dir", catalogDir, "--json");
        Assert.Equal(0, baseline.ExitCode);
        Assert.Equal(string.Empty, baseline.Stderr);
        JsonElement baselineRoot = ParseJson(baseline.Stdout);
        Assert.Equal("upstream-compatible", baselineRoot.GetProperty("preset").GetString());
        Assert.False(baselineRoot.GetProperty("activated").GetBoolean());
        Assert.Equal("basic-v1", baselineRoot.GetProperty("profile").GetProperty("id").GetString());
        Assert.Equal("off", baselineRoot.GetProperty("profile").GetProperty("obfsPrefix").GetString());
        Assert.Equal("auto", baselineRoot.GetProperty("profile").GetProperty("carrier").GetString());
        Assert.Equal(JsonValueKind.Null, baselineRoot.GetProperty("profile").GetProperty("lookName").ValueKind);
        ClientProfileCatalogSnapshot afterBaseline = await catalog.LoadAsync();
        Assert.Equal("look-node", afterBaseline.Active.Id);
        Assert.Equal(ClientPresets.Create(ClientPreset.UpstreamCompatible, "vpn.example.com", 443), afterBaseline.ValidEntries.Single(entry => entry.Id == "basic-v1").Profile);

        CommandResult duplicate = await RunProfileAsync("create", "--preset", "upstream-compatible", "--server", "127.0.0.1:443", "--dir", catalogDir, "--json");
        Assert.Equal(1, duplicate.ExitCode);
        Assert.Equal(string.Empty, duplicate.Stderr);
        Assert.Equal("E_PROFILE_EXISTS", ParseJson(duplicate.Stdout).GetProperty("code").GetString());
        Assert.Equal("look-node", (await catalog.GetActiveAsync()).Id);

        CommandResult overwrite = await RunProfileAsync("create", "--preset", "upstream-compatible", "--server", "127.0.0.1:443", "--overwrite", "--dir", catalogDir, "--json");
        Assert.Equal(0, overwrite.ExitCode);
        Assert.False(ParseJson(overwrite.Stdout).GetProperty("activated").GetBoolean());
        Assert.Equal(ClientPresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443), await catalog.ReadAsync("basic-v1"));
        Assert.Equal("look-node", (await catalog.GetActiveAsync()).Id);
    }

    [Fact]
    public void Parse_CreateValidatesPresetOptionsAndAcceptsCanonicalServers()
    {
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "create" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "create", "--server", "example.com" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "create", "--server", "example.com:443", "--preset", "legacy" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "create", "--server", "example.com:443", "--carrier", "quic" }));
        // Preset compatibility and field validation are operation errors in CreateAsync,
        // not parser usage errors; see Create_InvalidPresetOptions_ReportJsonOperationErrorAndWriteNothing.
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "create", "node", "--server", "example.com:443" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "create", "--server", "example.com:0" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "list", "--preset", "recommended" }));
        Assert.Throws<CommandLineException>(() => ProfileCommand.Parse(new[] { "show", "one", "--server", "example.com:443" }));

        ProfileOptions defaults = ProfileCommand.Parse(new[] { "create", "--server=EXAMPLE.com:443" });
        Assert.Equal("create", defaults.Subcommand);
        Assert.Equal("example.com", defaults.ServerHost);
        Assert.Equal(443, defaults.ServerPort);
        Assert.Equal(ClientPreset.Recommended, defaults.Preset);
        Assert.Null(defaults.Name);
        Assert.Null(defaults.LookName);
        Assert.Null(defaults.Carrier);

        ProfileOptions explicitOptions = ProfileCommand.Parse(new[] { "create", "--server", "[2001:db8::1]:8443", "--preset", "upstream-compatible", "--name", "X", "--carrier", "udp", "--id", "custom", "--overwrite", "--json" });
        Assert.Equal("2001:db8::1", explicitOptions.ServerHost);
        Assert.Equal(8443, explicitOptions.ServerPort);
        Assert.Equal(ClientPreset.UpstreamCompatible, explicitOptions.Preset);
        Assert.Equal("X", explicitOptions.Name);
        Assert.Equal(CarrierSelectionMode.Udp, explicitOptions.Carrier);
        Assert.Equal("custom", explicitOptions.Id);
        Assert.True(explicitOptions.Overwrite);
        Assert.True(explicitOptions.Json);
    }

    [Fact]
    public async Task CliProcess_CreateReportsInvalidPresetAsOperationErrorWithoutWritingCatalog()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        CliProcessResult result = await RunCliAsync(new[]
        {
            "profile", "create", "--server", "example.com:443", "--preset", "upstream-compatible",
            "--look-name", "edge.example.com", "--dir", catalogDir,
        });
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("E_PROFILE_PRESET_INVALID", result.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(catalogDir));
    }

    [Fact]
    public async Task Create_InvalidPresetOptions_ReportJsonOperationErrorAndWriteNothing()
    {
        using var dir = new TempDir();
        string catalogDir = Path.Combine(dir.Path, "profiles");
        string[][] invalid =
        [
            ["create", "--server", "example.com:443", "--look-name", "192.0.2.1", "--dir", catalogDir, "--json"],
            ["create", "--server", "example.com:443", "--look-name", "edge.example.com", "--carrier", "fake-tcp", "--dir", catalogDir, "--json"],
            ["create", "--server", "example.com:443", "--preset", "upstream-compatible", "--look-name", "edge.example.com", "--dir", catalogDir, "--json"],
            ["create", "--server", "example.com:443", "--env", "lowercase", "--dir", catalogDir, "--json"],
            ["create", "--server", "example.com:443", "--name", " bad ", "--dir", catalogDir, "--json"],
        ];
        foreach (string[] args in invalid)
        {
            CommandResult result = await RunProfileAsync(args);
            Assert.Equal(1, result.ExitCode);
            Assert.Equal(string.Empty, result.Stderr);
            using JsonDocument error = JsonDocument.Parse(result.Stdout);
            Assert.Equal("tsubasa-sharp.profile.error", error.RootElement.GetProperty("schema").GetString());
            Assert.False(error.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("create", error.RootElement.GetProperty("command").GetString());
            Assert.Equal("E_PROFILE_PRESET_INVALID", error.RootElement.GetProperty("code").GetString());
            Assert.False(Directory.Exists(catalogDir));
        }
    }


    private static string UniqueEnvName() => "TSUBASA_PROFILE_TEST_" + Guid.NewGuid().ToString("N").ToUpperInvariant();

    private static ShareProfile CreateShare(string name, string envName, string password, int port = 443, int fecRepairs = 8, CarrierSelectionMode carrier = CarrierSelectionMode.Auto) => new()
    {
        Name = name,
        ServerHost = "example.com",
        ServerPort = port,
        FecGeneration = 16,
        FecRepairs = fecRepairs,
        Harq = true,
        Reorder = true,
        ObfsPrefix = ObfsPrefix.Tls,
        Carrier = carrier,
        PasswordEnvironmentVariable = envName,
        Password = password,
    };

    private static ClientProfile CreateProfile(string name, string envName) => new()
    {
        Name = name,
        ServerHost = "example.com",
        ServerPort = 443,
        PasswordEnvironmentVariable = envName,
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = true,
        Reorder = true,
        ObfsPrefix = ObfsPrefix.Tls,
    };

    private static async Task<CommandResult> RunProfileAsync(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exitCode = await ProfileCommand.RunAsync(args, stdout, stderr);
        return new CommandResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task<CliProcessResult> RunCliAsync(string[] args)
    {
        using Process process = Process.Start(CreateStartInfo(args)) ?? throw new InvalidOperationException("failed to spawn CLI");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(CliTimeout);
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw new TimeoutException($"CLI did not exit within {CliTimeout}: {string.Join(' ', args)}");
        }
        return new CliProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static ProcessStartInfo CreateStartInfo(string[] args)
    {
        if (!File.Exists(CliPath)) throw new InvalidOperationException($"CLI host not found next to the test assembly: {CliPath}");
        var info = new ProcessStartInfo(CliPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        if (!info.Environment.TryGetValue("DOTNET_ROOT", out string? dotnetRoot) || string.IsNullOrEmpty(dotnetRoot))
        {
            string? discovered = FindDotnetRoot();
            if (discovered is not null) info.Environment["DOTNET_ROOT"] = discovered;
        }
        return info;
    }

    private static string? FindDotnetRoot()
    {
        string hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        string? hostDirectory = string.IsNullOrEmpty(hostPath) ? null : Path.GetDirectoryName(hostPath);
        if (hostDirectory is not null && File.Exists(Path.Combine(hostDirectory, hostName))) return hostDirectory;
        string? processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        if (processDirectory is not null && File.Exists(Path.Combine(processDirectory, hostName))) return processDirectory;
        string userDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return File.Exists(Path.Combine(userDirectory, hostName)) ? userDirectory : null;
    }

    private sealed record CommandResult(int ExitCode, string Stdout, string Stderr);
    private sealed record CliProcessResult(int ExitCode, string Stdout, string Stderr);

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = Directory.CreateTempSubdirectory("tsubasa-profile-cli-").FullName;
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

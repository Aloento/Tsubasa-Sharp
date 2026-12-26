namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientProfileCatalogTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    public static TheoryData<string?> InvalidIds => new()
    {
        null,
        "",
        " ",
        "Upper",
        "-leading",
        "trailing space ",
        "has space",
        "a/b",
        "a\\b",
        "..",
        "../escape",
        "a..b",
        "a_b",
        "a.b",
        "café",
        "a\nb",
        "con",
        "prn",
        "aux",
        "nul",
        "com1",
        "com9",
        "com0",
        "lpt1",
        "lpt9",
        "lpt0",
        new string('a', ClientProfileCatalog.MaxIdLength + 1),
    };

    public static TheoryData<string> ValidIds => new()
    {
        "a",
        "0",
        "a-",
        "a-b-c",
        "com10",
        "console",
        "con-x",
        "nul-helper",
        "profile-01",
        new string('a', ClientProfileCatalog.MaxIdLength),
    };

    public static TheoryData<string> InvalidActiveFileContents => new()
    {
        "",
        "not a valid id\n",
        "alpha\nextra\n",
        "alpha beta\n",
        "../alpha\n",
        "Alpha\n",
        "con\n",
        new string('a', ClientProfileCatalog.MaxIdLength + 1) + "\n",
    };

    private static ClientProfile Profile(string name) => ClientProfile.Basic with { Name = name };

    private static string ProfilePath(ClientProfileCatalog catalog, string id) =>
        Path.Combine(catalog.DirectoryPath, id + ClientProfileCatalog.ProfileFileSuffix);

    private static void WriteUtf8(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string[] FileNames(ClientProfileCatalog catalog) =>
        Directory.GetFiles(catalog.DirectoryPath)
            .Select(static path => Path.GetFileName(path)!)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public async Task SaveThenRead_RoundTrips_AndWritesVersionOneEnvelope()
    {
        var catalog = new ClientProfileCatalog(_temp.File("nested", "profiles"));
        ClientProfile profile = ClientProfile.DefaultLossy with
        {
            Name = "Résumé 中文",
            ServerHost = "2001:db8::1",
            ServerPort = 65535,
            PasswordEnvironmentVariable = "CUSTOM_PASSWORD_2",
            FecGeneration = 1,
            FecRepairs = 0,
            Harq = false,
            Reorder = true,
            ObfsPrefix = ObfsPrefix.Tls,
        };

        Assert.Equal(Path.GetFullPath(_temp.File("nested", "profiles")), catalog.DirectoryPath);
        Assert.False(Directory.Exists(catalog.DirectoryPath));

        ClientProfileCatalogSnapshot empty = await catalog.LoadAsync();
        Assert.Empty(empty.Entries);
        Assert.Equal(ClientProfileActiveStatus.None, empty.Active.Status);
        Assert.False(Directory.Exists(catalog.DirectoryPath));

        await catalog.SaveAsync("default", profile);

        Assert.True(Directory.Exists(catalog.DirectoryPath));
        Assert.True(await catalog.ExistsAsync("default"));
        Assert.Equal(profile, await catalog.ReadAsync("default"));

        string path = ProfilePath(catalog, "default");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            JsonElement root = document.RootElement;
            Assert.Equal(ProfileStore.Schema, root.GetProperty("schema").GetString());
            Assert.Equal(1, root.GetProperty("version").GetInt32());
            Assert.Equal(3, root.EnumerateObject().Count());
            JsonElement embedded = root.GetProperty("profile");
            Assert.Equal(11, embedded.EnumerateObject().Count());
            Assert.Equal("auto", embedded.GetProperty("carrier").GetString());
            Assert.False(embedded.GetProperty("upstreamStreams").GetBoolean());
            Assert.Equal("tls", embedded.GetProperty("obfsPrefix").GetString());
            Assert.Equal("CUSTOM_PASSWORD_2", embedded.GetProperty("passwordEnvironmentVariable").GetString());
            Assert.False(embedded.TryGetProperty("password", out _));
        }

        Assert.Equal(new[] { "default.profile.json" }, FileNames(catalog));

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        ClientProfileCatalogEntry entry = Assert.Single(snapshot.Entries);
        Assert.Equal("default", entry.Id);
        Assert.Equal("default.profile.json", entry.FileName);
        Assert.Equal(profile.Name, entry.DisplayName);
        Assert.Equal(profile, entry.Profile);
        Assert.True(entry.IsValid);
        Assert.Null(entry.Error);
        Assert.Null(entry.StoreError);
        Assert.Null(entry.ErrorMessage);
        Assert.Single(snapshot.ValidEntries);
        Assert.Empty(snapshot.InvalidEntries);
        Assert.Equal(ClientProfileActiveStatus.None, snapshot.Active.Status);
        Assert.Null(snapshot.ActiveId);
    }

    [Fact]
    public async Task Save_OverwritesExistingProfile_WithoutTempLeftovers()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        ClientProfile first = Profile("First") with { ServerPort = 1001 };
        ClientProfile second = Profile("Second") with
        {
            ServerPort = 1002,
            FecRepairs = 4,
            Harq = true,
            ObfsPrefix = ObfsPrefix.Random,
        };

        await catalog.SaveAsync("alpha", first);
        await catalog.SaveAsync("alpha", second);

        Assert.Equal(second, await catalog.ReadAsync("alpha"));
        ClientProfileCatalogEntry entry = Assert.Single((await catalog.LoadAsync()).ValidEntries);
        Assert.Equal("Second", entry.DisplayName);
        Assert.Equal(new[] { "alpha.profile.json" }, FileNames(catalog));
        Assert.DoesNotContain(
            Directory.GetFiles(catalog.DirectoryPath),
            static path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

        File.WriteAllText(ProfilePath(catalog, "alpha"), "{ broken", new UTF8Encoding(false));
        await catalog.SaveAsync("alpha", first);

        Assert.Equal(first, await catalog.ReadAsync("alpha"));
        Assert.Equal(new[] { "alpha.profile.json" }, FileNames(catalog));
        Assert.False(File.Exists(ProfilePath(catalog, "alpha") + ".tmp"));
    }

    [Fact]
    public async Task Load_SortsValidEntriesByDisplayNameThenId_CaseInsensitively()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("e", Profile("charlie"));
        await catalog.SaveAsync("b", Profile("Bravo"));
        await catalog.SaveAsync("a", Profile("alpha"));
        await catalog.SaveAsync("f", Profile("Bravo"));
        await catalog.SaveAsync("d", Profile("Alpha"));
        await catalog.SaveAsync("c", Profile("alpha"));

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();

        string[] expected = ["d", "a", "c", "b", "f", "e"];
        Assert.Equal(expected, snapshot.ValidEntries.Select(static entry => entry.Id).ToArray());
        Assert.Equal(expected, snapshot.Entries.Select(static entry => entry.Id).ToArray());
        Assert.Empty(snapshot.InvalidEntries);
    }

    [Fact]
    public async Task Load_IsolatesCorruptAndInvalidFiles_AndKeepsValidProfiles()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("good", Profile("Good"));
        string goodDocument = File.ReadAllText(ProfilePath(catalog, "good"), Encoding.UTF8);

        WriteUtf8(ProfilePath(catalog, "corrupt"), "{ broken");
        WriteUtf8(
            ProfilePath(catalog, "version2"),
            goodDocument.Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal));
        WriteUtf8(
            ProfilePath(catalog, "invalid-values"),
            goodDocument.Replace("\"harq\": false", "\"harq\": true", StringComparison.Ordinal));
        WriteUtf8(ProfilePath(catalog, "UPPER"), goodDocument);
        WriteUtf8(Path.Combine(catalog.DirectoryPath, "notes.txt"), "ignored");
        WriteUtf8(Path.Combine(catalog.DirectoryPath, "sub", "nested.profile.json"), goodDocument);
        Directory.CreateDirectory(Path.Combine(catalog.DirectoryPath, "dir.profile.json"));

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();

        ClientProfileCatalogEntry valid = Assert.Single(snapshot.ValidEntries);
        Assert.Equal("good", valid.Id);
        Assert.Equal("Good", valid.Profile!.Name);
        Assert.Equal(4, snapshot.InvalidEntries.Count);
        Assert.Equal(
            snapshot.ValidEntries.Concat(snapshot.InvalidEntries).Select(static entry => entry.FileName),
            snapshot.Entries.Select(static entry => entry.FileName));
        Assert.Equal(
            new[] { "UPPER.profile.json", "corrupt.profile.json", "invalid-values.profile.json", "version2.profile.json" },
            snapshot.InvalidEntries.Select(static entry => entry.FileName).ToArray());

        Dictionary<string, ClientProfileCatalogEntry> byFile = snapshot.InvalidEntries.ToDictionary(static entry => entry.FileName);
        ClientProfileCatalogEntry corrupt = byFile["corrupt.profile.json"];
        Assert.Equal("corrupt", corrupt.Id);
        Assert.False(corrupt.IsValid);
        Assert.Null(corrupt.Profile);
        Assert.Null(corrupt.DisplayName);
        Assert.Equal(ClientProfileCatalogError.InvalidProfileFile, corrupt.Error);
        Assert.Equal(ProfileStoreError.InvalidJson, corrupt.StoreError);
        Assert.False(string.IsNullOrWhiteSpace(corrupt.ErrorMessage));
        Assert.DoesNotContain("{ broken", corrupt.ErrorMessage!);

        ClientProfileCatalogEntry version = byFile["version2.profile.json"];
        Assert.Equal(ClientProfileCatalogError.InvalidProfileFile, version.Error);
        Assert.Equal(ProfileStoreError.UnsupportedVersion, version.StoreError);

        ClientProfileCatalogEntry invalidValues = byFile["invalid-values.profile.json"];
        Assert.Equal(ClientProfileCatalogError.InvalidProfileFile, invalidValues.Error);
        Assert.Equal(ProfileStoreError.InvalidProfile, invalidValues.StoreError);

        ClientProfileCatalogEntry upper = byFile["UPPER.profile.json"];
        Assert.Null(upper.Id);
        Assert.Equal(ClientProfileCatalogError.InvalidId, upper.Error);
        Assert.Null(upper.StoreError);
        Assert.Equal("UPPER.profile.json", upper.FileName);

        Assert.DoesNotContain(snapshot.Entries, static entry => entry.FileName == "notes.txt");
        Assert.DoesNotContain(snapshot.Entries, static entry => entry.FileName == "nested.profile.json");
        Assert.DoesNotContain(snapshot.Entries, static entry => entry.FileName == "dir.profile.json");

        Assert.Equal("Good", (await catalog.ReadAsync("good")).Name);
        Assert.True(await catalog.ExistsAsync("corrupt"));
        ClientProfileCatalogException readError = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.ReadAsync("corrupt"));
        Assert.Equal(ClientProfileCatalogError.InvalidProfileFile, readError.Error);
        Assert.Equal(ProfileStoreError.InvalidJson, readError.StoreError);
    }

    [Theory]
    [MemberData(nameof(InvalidIds))]
    public async Task Save_InvalidId_ThrowsTypedError_AndCreatesNothing(string? id)
    {
        Assert.False(ClientProfileCatalog.IsValidId(id));
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));

        ClientProfileCatalogException error = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.SaveAsync(id!, Profile("Valid")));

        Assert.Equal(ClientProfileCatalogError.InvalidId, error.Error);
        Assert.Null(error.StoreError);
        Assert.False(Directory.Exists(catalog.DirectoryPath));
    }

    [Theory]
    [MemberData(nameof(ValidIds))]
    public async Task Save_ValidId_IsAccepted(string id)
    {
        Assert.True(ClientProfileCatalog.IsValidId(id));
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));

        await catalog.SaveAsync(id, Profile("Valid"));

        Assert.True(await catalog.ExistsAsync(id));
        Assert.True(File.Exists(ProfilePath(catalog, id)));
        Assert.Equal("Valid", (await catalog.ReadAsync(id)).Name);
        Assert.Equal(id, Assert.Single((await catalog.LoadAsync()).ValidEntries).Id);
    }

    [Fact]
    public async Task InvalidIds_CannotTraverseOutOfCatalog_OrUseWindowsDeviceNames()
    {
        var catalog = new ClientProfileCatalog(_temp.File("catalog"));
        string[] hostile =
        [
            "../escape",
            "..\\escape",
            "a/../../escape",
            "CON",
            "nul",
            "com1",
            "x y",
            "x.y",
        ];

        foreach (string id in hostile)
        {
            Assert.Equal(
                ClientProfileCatalogError.InvalidId,
                (await Assert.ThrowsAsync<ClientProfileCatalogException>(() => catalog.SaveAsync(id, Profile("Escape")))).Error);
            Assert.Equal(
                ClientProfileCatalogError.InvalidId,
                (await Assert.ThrowsAsync<ClientProfileCatalogException>(() => catalog.ReadAsync(id))).Error);
            Assert.Equal(
                ClientProfileCatalogError.InvalidId,
                (await Assert.ThrowsAsync<ClientProfileCatalogException>(() => catalog.ExistsAsync(id))).Error);
            Assert.Equal(
                ClientProfileCatalogError.InvalidId,
                (await Assert.ThrowsAsync<ClientProfileCatalogException>(() => catalog.DeleteAsync(id))).Error);
            Assert.Equal(
                ClientProfileCatalogError.InvalidId,
                (await Assert.ThrowsAsync<ClientProfileCatalogException>(() => catalog.SetActiveIdAsync(id))).Error);
        }

        Assert.False(Directory.Exists(catalog.DirectoryPath));
        Assert.Empty(Directory.GetFiles(_temp.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Save_InvalidProfile_ThrowsTypedError_AndLeavesExistingFileUntouched()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        byte[] original = File.ReadAllBytes(ProfilePath(catalog, "alpha"));
        ClientProfile invalid = Profile("Broken") with { FecRepairs = 0, Harq = true };

        ClientProfileCatalogException error = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.SaveAsync("alpha", invalid));

        Assert.Equal(ClientProfileCatalogError.InvalidProfile, error.Error);
        Assert.Null(error.StoreError);
        ClientProfileValidationException validation = Assert.IsType<ClientProfileValidationException>(error.InnerException);
        Assert.Equal(nameof(ClientProfile.FecRepairs), validation.Field);
        Assert.Equal(original, File.ReadAllBytes(ProfilePath(catalog, "alpha")));
        Assert.Equal("Alpha", (await catalog.ReadAsync("alpha")).Name);

        var fresh = new ClientProfileCatalog(_temp.File("fresh"));
        ClientProfileCatalogException freshError = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => fresh.SaveAsync("alpha", invalid));
        Assert.Equal(ClientProfileCatalogError.InvalidProfile, freshError.Error);
        Assert.False(Directory.Exists(fresh.DirectoryPath));

        await Assert.ThrowsAsync<ArgumentNullException>(() => catalog.SaveAsync("alpha", null!));
    }

    [Fact]
    public async Task Save_EnforcesProfileLimit_CountsCorruptFiles_AndAllowsOverwriteAtCap()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("seed", Profile("Seed"));
        byte[] seedBytes = File.ReadAllBytes(ProfilePath(catalog, "seed"));
        for (int i = 1; i < ClientProfileCatalog.MaxProfiles; i++)
        {
            File.WriteAllBytes(ProfilePath(catalog, "profile-" + i.ToString("D2")), seedBytes);
        }

        File.WriteAllText(ProfilePath(catalog, "profile-01"), "{ broken", new UTF8Encoding(false));

        ClientProfileCatalogException full = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.SaveAsync("overflow", Profile("Overflow")));
        Assert.Equal(ClientProfileCatalogError.ProfileLimitReached, full.Error);
        Assert.False(File.Exists(ProfilePath(catalog, "overflow")));

        ClientProfile updated = Profile("Seed updated");
        await catalog.SaveAsync("seed", updated);
        Assert.Equal(updated, await catalog.ReadAsync("seed"));

        await catalog.SaveAsync("profile-01", Profile("Repaired"));
        Assert.Equal("Repaired", (await catalog.ReadAsync("profile-01")).Name);

        Assert.True(await catalog.DeleteAsync("profile-01"));
        await catalog.SaveAsync("overflow", Profile("Overflow"));
        Assert.True(await catalog.ExistsAsync("overflow"));
    }

    [Fact]
    public async Task Save_WhenTargetPathIsDirectory_FailsWithTypedError_AndLeavesNoTempOrDamagedProfiles()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        string blockedPath = ProfilePath(catalog, "blocked");
        Directory.CreateDirectory(blockedPath);

        ClientProfileCatalogException error = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.SaveAsync("blocked", Profile("Blocked")));

        Assert.Equal(ClientProfileCatalogError.IoFailure, error.Error);
        Assert.Equal(ProfileStoreError.IoFailure, error.StoreError);
        Assert.True(Directory.Exists(blockedPath));
        Assert.False(File.Exists(blockedPath));
        Assert.Equal(new[] { "alpha.profile.json" }, FileNames(catalog));
        Assert.DoesNotContain(
            Directory.GetFiles(catalog.DirectoryPath),
            static path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Alpha", (await catalog.ReadAsync("alpha")).Name);

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        Assert.Single(snapshot.ValidEntries);
        Assert.Empty(snapshot.InvalidEntries);
    }

    [Fact]
    public async Task ActiveProfile_SetPersistsAcrossInstances_AndClearReturnsToNone()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        await catalog.SaveAsync("beta", Profile("Beta"));

        Assert.Null(await catalog.GetActiveIdAsync());
        ClientProfileActiveState none = await catalog.GetActiveAsync();
        Assert.Equal(ClientProfileActiveStatus.None, none.Status);
        Assert.Null(none.Id);
        Assert.Null(none.Profile);
        Assert.Null(none.Error);
        Assert.False(none.IsError);
        Assert.False(none.IsActive);

        await catalog.SetActiveIdAsync("beta");

        Assert.Equal("beta", await catalog.GetActiveIdAsync());
        ClientProfileActiveState active = await catalog.GetActiveAsync();
        Assert.Equal(ClientProfileActiveStatus.Active, active.Status);
        Assert.True(active.IsActive);
        Assert.False(active.IsError);
        Assert.Equal("beta", active.Id);
        Assert.Equal("Beta", active.Profile!.Name);
        Assert.Null(active.Error);
        Assert.Equal("beta\n", File.ReadAllText(catalog.ActiveFilePath, new UTF8Encoding(false)));
        Assert.DoesNotContain(
            Directory.GetFiles(catalog.DirectoryPath),
            static path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

        var second = new ClientProfileCatalog(catalog.DirectoryPath);
        Assert.Equal("beta", await second.GetActiveIdAsync());
        ClientProfileCatalogSnapshot snapshot = await second.LoadAsync();
        Assert.Equal("beta", snapshot.ActiveId);
        Assert.Equal(ClientProfileActiveStatus.Active, snapshot.Active.Status);
        Assert.Equal("Beta", snapshot.Active.Profile!.Name);
        Assert.Equal(2, snapshot.ValidEntries.Count);
        Assert.DoesNotContain(snapshot.Entries, static entry => entry.FileName == ClientProfileCatalog.ActiveFileName);
        Assert.Equal(new[] { "active-profile", "alpha.profile.json", "beta.profile.json" }, FileNames(catalog));

        await catalog.SetActiveIdAsync("alpha");
        Assert.Equal("alpha", await second.GetActiveIdAsync());

        await catalog.ClearActiveAsync();
        Assert.Null(await second.GetActiveIdAsync());
        Assert.Equal(ClientProfileActiveStatus.None, (await second.GetActiveAsync()).Status);
        await catalog.ClearActiveAsync();
        Assert.False(File.Exists(catalog.ActiveFilePath));
    }

    [Fact]
    public async Task SetActive_RequiresAnExistingLoadableProfile_AndDoesNotWriteActiveFileOnFailure()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));

        ClientProfileCatalogException missing = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.SetActiveIdAsync("missing"));
        Assert.Equal(ClientProfileCatalogError.ProfileNotFound, missing.Error);
        Assert.False(File.Exists(catalog.ActiveFilePath));

        ClientProfileCatalogException invalidId = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.SetActiveIdAsync("UPPER"));
        Assert.Equal(ClientProfileCatalogError.InvalidId, invalidId.Error);

        WriteUtf8(ProfilePath(catalog, "broken"), "{ broken");
        ClientProfileCatalogException corrupt = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.SetActiveIdAsync("broken"));
        Assert.Equal(ClientProfileCatalogError.InvalidProfileFile, corrupt.Error);
        Assert.Equal(ProfileStoreError.InvalidJson, corrupt.StoreError);
        Assert.False(File.Exists(catalog.ActiveFilePath));
        Assert.Null(await catalog.GetActiveIdAsync());

        await catalog.SetActiveIdAsync("alpha");
        Assert.Equal("alpha", await catalog.GetActiveIdAsync());
    }

    [Fact]
    public async Task ActiveProfile_DeletedOrMissingTarget_IsReportedAsMissingProfile_NotSilentlySwitched()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        await catalog.SaveAsync("beta", Profile("Beta"));
        await catalog.SetActiveIdAsync("alpha");

        Assert.True(await catalog.DeleteAsync("alpha"));

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        Assert.Equal("beta", Assert.Single(snapshot.ValidEntries).Id);
        Assert.Empty(snapshot.InvalidEntries);
        Assert.Equal("alpha", snapshot.ActiveId);
        Assert.Equal(ClientProfileActiveStatus.MissingProfile, snapshot.Active.Status);
        Assert.Equal(ClientProfileCatalogError.ActiveProfileMissing, snapshot.Active.Error);
        Assert.Null(snapshot.Active.StoreError);
        Assert.Null(snapshot.Active.Profile);
        Assert.True(snapshot.Active.IsError);
        Assert.False(snapshot.Active.IsActive);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.Active.Message));
        Assert.Equal("alpha\n", File.ReadAllText(catalog.ActiveFilePath, new UTF8Encoding(false)));

        ClientProfileCatalogException error = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.GetActiveIdAsync());
        Assert.Equal(ClientProfileCatalogError.ActiveProfileMissing, error.Error);
        Assert.Null(error.StoreError);

        var second = new ClientProfileCatalog(catalog.DirectoryPath);
        ClientProfileActiveState state = await second.GetActiveAsync();
        Assert.Equal(ClientProfileActiveStatus.MissingProfile, state.Status);
        Assert.Equal("alpha", state.Id);
    }

    [Fact]
    public async Task ActiveProfile_CorruptTarget_IsReportedAsInvalidProfile_AndCanBeRepaired()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        await catalog.SaveAsync("beta", Profile("Beta"));
        await catalog.SetActiveIdAsync("alpha");
        WriteUtf8(ProfilePath(catalog, "alpha"), "{ broken");

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        Assert.Equal("beta", Assert.Single(snapshot.ValidEntries).Id);
        ClientProfileCatalogEntry invalid = Assert.Single(snapshot.InvalidEntries);
        Assert.Equal("alpha", invalid.Id);
        Assert.Equal(ClientProfileCatalogError.InvalidProfileFile, invalid.Error);
        Assert.Equal(ProfileStoreError.InvalidJson, invalid.StoreError);
        Assert.Equal("alpha", snapshot.ActiveId);
        Assert.Equal(ClientProfileActiveStatus.InvalidProfile, snapshot.Active.Status);
        Assert.Equal(ClientProfileCatalogError.ActiveProfileInvalid, snapshot.Active.Error);
        Assert.Equal(ProfileStoreError.InvalidJson, snapshot.Active.StoreError);
        Assert.Null(snapshot.Active.Profile);

        ClientProfileCatalogException error = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.GetActiveIdAsync());
        Assert.Equal(ClientProfileCatalogError.ActiveProfileInvalid, error.Error);
        Assert.Equal(ProfileStoreError.InvalidJson, error.StoreError);

        await catalog.SetActiveIdAsync("beta");
        Assert.Equal("beta", await catalog.GetActiveIdAsync());
        ClientProfileCatalogSnapshot repaired = await catalog.LoadAsync();
        Assert.Equal(ClientProfileActiveStatus.Active, repaired.Active.Status);
        Assert.Equal("Beta", repaired.Active.Profile!.Name);
    }

    [Theory]
    [MemberData(nameof(InvalidActiveFileContents))]
    public async Task ActiveFile_InvalidContent_IsReported_AndDoesNotHideValidProfiles(string content)
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        WriteUtf8(catalog.ActiveFilePath, content);

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        Assert.Equal("alpha", Assert.Single(snapshot.ValidEntries).Id);
        Assert.Empty(snapshot.InvalidEntries);
        Assert.Equal(ClientProfileActiveStatus.InvalidActiveFile, snapshot.Active.Status);
        Assert.Null(snapshot.ActiveId);
        Assert.Null(snapshot.Active.Id);
        Assert.Null(snapshot.Active.Profile);
        Assert.Equal(ClientProfileCatalogError.InvalidActiveFile, snapshot.Active.Error);
        Assert.True(snapshot.Active.IsError);
        Assert.False(string.IsNullOrWhiteSpace(snapshot.Active.Message));

        ClientProfileCatalogException error = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.GetActiveIdAsync());
        Assert.Equal(ClientProfileCatalogError.InvalidActiveFile, error.Error);

        await catalog.SetActiveIdAsync("alpha");
        Assert.Equal("alpha", await catalog.GetActiveIdAsync());
    }

    [Fact]
    public async Task ActiveFile_InvalidUtf8OrOversized_IsReportedAsInvalidActiveFile()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));

        File.WriteAllBytes(catalog.ActiveFilePath, new byte[] { 0xFF, 0xFE, 0xFD });
        ClientProfileActiveState invalidBytes = await catalog.GetActiveAsync();
        Assert.Equal(ClientProfileActiveStatus.InvalidActiveFile, invalidBytes.Status);
        Assert.Equal(ClientProfileCatalogError.InvalidActiveFile, invalidBytes.Error);

        WriteUtf8(catalog.ActiveFilePath, new string('a', ClientProfileCatalog.MaxActiveFileBytes + 1));
        ClientProfileActiveState oversized = await catalog.GetActiveAsync();
        Assert.Equal(ClientProfileActiveStatus.InvalidActiveFile, oversized.Status);
        Assert.Equal(ClientProfileCatalogError.InvalidActiveFile, oversized.Error);
        Assert.Equal("Alpha", (await catalog.ReadAsync("alpha")).Name);
    }

    [Fact]
    public async Task ActiveFile_CrLfTerminatedId_IsAccepted()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        WriteUtf8(catalog.ActiveFilePath, "alpha\r\n");

        Assert.Equal("alpha", await catalog.GetActiveIdAsync());
        Assert.Equal(ClientProfileActiveStatus.Active, (await catalog.GetActiveAsync()).Status);
    }

    [Fact]
    public async Task NoActiveFile_ReturnsNullAndNone_WithoutCreatingDirectory()
    {
        var catalog = new ClientProfileCatalog(_temp.File("absent"));

        Assert.Null(await catalog.GetActiveIdAsync());
        ClientProfileActiveState state = await catalog.GetActiveAsync();
        Assert.Equal(ClientProfileActiveStatus.None, state.Status);
        Assert.Null(state.Id);
        Assert.False(state.IsError);
        Assert.False(state.IsActive);

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        Assert.Empty(snapshot.Entries);
        Assert.Empty(snapshot.ValidEntries);
        Assert.Empty(snapshot.InvalidEntries);
        Assert.Equal(ClientProfileActiveStatus.None, snapshot.Active.Status);
        Assert.Null(snapshot.ActiveId);
        Assert.False(Directory.Exists(catalog.DirectoryPath));
    }

    [Fact]
    public async Task Delete_RemovesProfileAndReportsWhetherAFileExisted()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        Assert.True(await catalog.ExistsAsync("alpha"));

        Assert.True(await catalog.DeleteAsync("alpha"));
        Assert.False(await catalog.ExistsAsync("alpha"));
        Assert.False(await catalog.DeleteAsync("alpha"));
        Assert.Empty(Directory.GetFiles(catalog.DirectoryPath));

        ClientProfileCatalogException missing = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.ReadAsync("alpha"));
        Assert.Equal(ClientProfileCatalogError.ProfileNotFound, missing.Error);

        WriteUtf8(ProfilePath(catalog, "corrupt"), "{ broken");
        Assert.True(await catalog.DeleteAsync("corrupt"));
        Assert.False(File.Exists(ProfilePath(catalog, "corrupt")));

        ClientProfileCatalogException invalid = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.DeleteAsync("BAD"));
        Assert.Equal(ClientProfileCatalogError.InvalidId, invalid.Error);
    }

    [Fact]
    public async Task Read_CorruptProfile_ThrowsTypedError_WithStoreCode()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        await catalog.SaveAsync("alpha", Profile("Alpha"));
        WriteUtf8(ProfilePath(catalog, "alpha"), "not json");

        Assert.True(await catalog.ExistsAsync("alpha"));
        ClientProfileCatalogException error = await Assert.ThrowsAsync<ClientProfileCatalogException>(
            () => catalog.ReadAsync("alpha"));
        Assert.Equal(ClientProfileCatalogError.InvalidProfileFile, error.Error);
        Assert.Equal(ProfileStoreError.InvalidJson, error.StoreError);
        Assert.IsType<ProfileStoreException>(error.InnerException);
        Assert.DoesNotContain("not json", error.Message);
    }

    [Fact]
    public async Task Cancellation_PreCanceledToken_IsObservedByEveryOperation()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.SaveAsync("alpha", Profile("Alpha"), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.LoadAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.ExistsAsync("alpha", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.ReadAsync("alpha", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.DeleteAsync("alpha", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.GetActiveAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.GetActiveIdAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.SetActiveIdAsync("alpha", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.ClearActiveAsync(cts.Token));

        Assert.False(Directory.Exists(catalog.DirectoryPath));
    }

    [Fact]
    public async Task ConcurrentSaves_AllSucceed_AndLoadReturnsThemAll()
    {
        var catalog = new ClientProfileCatalog(_temp.File("profiles"));

        Task[] saves = Enumerable.Range(0, 12)
            .Select(i => catalog.SaveAsync("p" + i.ToString("D2"), Profile("Profile " + i.ToString("D2"))))
            .ToArray();
        await Task.WhenAll(saves);

        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        Assert.Equal(12, snapshot.ValidEntries.Count);
        Assert.Equal(
            Enumerable.Range(0, 12).Select(i => "p" + i.ToString("D2")).ToArray(),
            snapshot.ValidEntries.Select(static entry => entry.Id).ToArray());
        Assert.Empty(snapshot.InvalidEntries);
    }

    [Fact]
    public void Constructor_RejectsMissingOrInvalidDirectory()
    {
        Assert.Throws<ArgumentNullException>(() => new ClientProfileCatalog(null!));
        Assert.ThrowsAny<ArgumentException>(() => new ClientProfileCatalog(" "));
        Assert.ThrowsAny<ArgumentException>(() => new ClientProfileCatalog(""));
    }
}

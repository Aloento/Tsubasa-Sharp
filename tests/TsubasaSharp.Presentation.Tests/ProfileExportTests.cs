using System.Text;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using TsubasaSharp.Share;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ProfileExportTests
{
    private const string FixtureSecret = "ProfileExportSecret-0123456789-ABCDEFGHIJ";
    private const string OtherFixtureSecret = "ProfileExportOther-9876543210-ZYXWVUTSRQ";

    private static string UniqueEnvName() => "TSUBASA_EXPORT_TEST_" + Guid.NewGuid().ToString("N").ToUpperInvariant();

    private static ClientProfile ProfileFor(
        string name = "Home node",
        string host = "home.example.com",
        int port = 8443,
        string? env = null,
        ObfsPrefix obfs = ObfsPrefix.Tls,
        CarrierSelectionMode carrier = CarrierSelectionMode.Auto) =>
        TestData.Profile(name: name, host: host, port: port, env: env ?? UniqueEnvName(), generation: 16, repairs: 8,
            harq: true, reorder: true, obfs: obfs, carrier: carrier);

    private sealed class Fixture : IDisposable
    {
        public Fixture(string language = LocalizationService.English)
        {
            Dir = new TempDirectory();
            ProfilesDirectory = Path.Combine(Dir.Path, "profiles");
            Catalog = new ClientProfileCatalog(ProfilesDirectory);
            Hooked = new HookedProfileCatalog(new ProfileCatalogService(Catalog));
            Loc = TestData.Loc(language);
            Passwords = new ProfilePasswordStore();
            Vm = new ProfilesViewModel(Hooked, Loc, passwords: Passwords);
        }

        public TempDirectory Dir { get; }
        public string ProfilesDirectory { get; }
        public ClientProfileCatalog Catalog { get; }
        public HookedProfileCatalog Hooked { get; }
        public LocalizationService Loc { get; }
        public ProfilePasswordStore Passwords { get; }
        public ProfilesViewModel Vm { get; }
        public ProfileExportViewModel Export => Vm.Export;

        public async Task SeedAsync(params (string Id, ClientProfile Profile)[] entries)
        {
            foreach ((string id, ClientProfile profile) in entries)
                await Catalog.SaveAsync(id, profile);
        }

        public void Dispose()
        {
            Vm.Dispose();
            Dir.Dispose();
        }
    }

    private static async Task AssertNoFileContainsAsync(string directory, string secret)
    {
        if (!Directory.Exists(directory))
            return;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public void OpenCommand_IsDisabled_WhenNoProfileIsSelected()
    {
        using var f = new Fixture();
        Assert.False(f.Export.OpenCommand.CanExecute(null));
        f.Export.Open();
        Assert.False(f.Export.IsOpen);
        Assert.Equal(string.Empty, f.Export.SecretFreeOutput);
        Assert.Equal(string.Empty, f.Export.ShareUriOutput);
    }

    [Fact]
    public async Task Open_ShowsSecretFreeJsonWithoutPassword_AndKeepsShareUriHiddenUntilGenerated()
    {
        using var f = new Fixture();
        string env = UniqueEnvName();
        ClientProfile profile = ProfileFor(env: env, carrier: CarrierSelectionMode.FakeTcp);
        await f.SeedAsync(("home", profile));
        f.Passwords.Set("home", FixtureSecret);

        using (var empty = new Fixture())
        {
            await empty.Vm.LoadAsync();
            Assert.False(empty.Export.OpenCommand.CanExecute(null));
        }

        await f.Vm.LoadAsync();
        Assert.True(f.Export.OpenCommand.CanExecute(null));
        Assert.False(f.Export.IsOpen);
        f.Export.Open();
        Assert.True(f.Export.IsOpen);
        Assert.Equal("home", f.Export.TargetId);
        Assert.Equal("Home node", f.Export.ProfileName);
        Assert.Contains("Home node", f.Export.TargetText);
        Assert.Contains("home", f.Export.TargetText);
        Assert.False(f.Export.OpenCommand.CanExecute(null));
        Assert.True(f.Export.CloseCommand.CanExecute(null));

        string json = f.Export.SecretFreeOutput;
        Assert.NotEmpty(json);
        Assert.DoesNotContain(FixtureSecret, json);
        Assert.True(ShareExport.TryReadJson(json, out ShareExportProfile? exported, out ShareExportError error), error.ToString());
        Assert.NotNull(exported);
        Assert.Equal(profile.Name, exported!.Name);
        Assert.Equal(profile.ServerHost, exported.ServerHost);
        Assert.Equal(profile.ServerPort, exported.ServerPort);
        Assert.Equal(profile.FecGeneration, exported.FecGeneration);
        Assert.Equal(profile.FecRepairs, exported.FecRepairs);
        Assert.Equal(profile.Harq, exported.Harq);
        Assert.Equal(profile.Reorder, exported.Reorder);
        Assert.Equal(profile.ObfsPrefix, exported.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.FakeTcp, exported.Carrier);
        Assert.Equal(env, exported.PasswordEnvironmentVariable);
        Assert.True(f.Export.CanCopySecretFree);
        Assert.True(f.Export.CanSaveSecretFree);
        Assert.Equal("tsubasa-profile-home.json", f.Export.SuggestedSecretFreeFileName);
        Assert.Equal("tsubasa-share-home.txt", f.Export.SuggestedShareUriFileName);

        Assert.False(f.Export.HasShareUri);
        Assert.Equal(string.Empty, f.Export.ShareUriOutput);
        Assert.False(f.Export.CanCopyShareUri);
        Assert.False(f.Export.CanSaveShareUri);
        Assert.True(f.Export.CanGenerateShareUri);
        Assert.Equal(f.Loc[LocKeys.ProfileExportShareWarning], f.Export.ShareWarningText);
        Assert.Contains("WARNING", f.Export.ShareWarningText);
        Assert.Equal(f.Loc[LocKeys.ProfileExportShareHintReady], f.Export.ShareUriHint);
        Assert.DoesNotContain(FixtureSecret, f.Export.ShareWarningText + f.Export.ShareUriHint);

        Assert.True(f.Export.GenerateShareUriCommand.CanExecute(null));
        f.Export.GenerateShareUri();
        Assert.True(f.Export.HasShareUri);
        Assert.True(f.Export.CanCopyShareUri);
        Assert.True(f.Export.CanSaveShareUri);
        Assert.False(f.Export.HasError);
        string uri = f.Export.ShareUriOutput;
        Assert.StartsWith("tsubasa-sharp://v1/share?", uri);
        Assert.Contains(FixtureSecret, uri);
        ShareProfile decoded = ShareUriCodec.Decode(uri);
        Assert.Equal(profile.Name, decoded.Name);
        Assert.Equal(profile.ServerHost, decoded.ServerHost);
        Assert.Equal(profile.ServerPort, decoded.ServerPort);
        Assert.Equal(profile.FecGeneration, decoded.FecGeneration);
        Assert.Equal(profile.FecRepairs, decoded.FecRepairs);
        Assert.Equal(profile.Harq, decoded.Harq);
        Assert.Equal(profile.Reorder, decoded.Reorder);
        Assert.Equal(profile.ObfsPrefix, decoded.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.FakeTcp, decoded.Carrier);
        Assert.Equal(profile.PasswordEnvironmentVariable, decoded.PasswordEnvironmentVariable);
        Assert.Equal(FixtureSecret, decoded.Password);
        Assert.DoesNotContain(FixtureSecret, string.Join("\n", f.Export.ErrorText, f.Export.SuccessText, f.Export.ShareUriHint, f.Export.ShareWarningText));
        await AssertNoFileContainsAsync(f.ProfilesDirectory, FixtureSecret);
    }

    [Fact]
    public async Task FormatSwitch_RebuildsSecretFreeText_AndCloseClearsBothOutputs()
    {
        using var f = new Fixture();
        string env = UniqueEnvName();
        ClientProfile profile = ProfileFor(env: env, carrier: CarrierSelectionMode.Udp);
        await f.SeedAsync(("home", profile));
        await f.Vm.LoadAsync();
        f.Passwords.Set("home", FixtureSecret);
        f.Export.Open();
        Assert.Same(f.Export.FormatOptions.Single(o => o.Value == ProfileExportFormat.Json), f.Export.SelectedFormat);
        Assert.True(ShareExport.TryVerifyJson(f.Export.SecretFreeOutput, out _));

        ProfileExportFormatOptionViewModel text = f.Export.FormatOptions.Single(o => o.Value == ProfileExportFormat.Text);
        f.Export.SelectedFormat = text;
        Assert.Same(text, f.Export.SelectedFormat);
        string exportedText = f.Export.SecretFreeOutput;
        Assert.StartsWith("Tsubasa-Sharp share profile (secret-free)", exportedText);
        Assert.Contains("Carrier: udp", exportedText);
        Assert.Contains("Password: <redacted>", exportedText);
        Assert.DoesNotContain(FixtureSecret, exportedText);
        Assert.Equal("tsubasa-profile-home.txt", f.Export.SuggestedSecretFreeFileName);
        Assert.Equal("tsubasa-share-home.txt", f.Export.SuggestedShareUriFileName);
        Assert.False(f.Export.HasError);
        Assert.False(f.Export.HasSuccess);

        f.Export.GenerateShareUri();
        Assert.True(f.Export.HasShareUri);
        f.Export.ReportShareUriCopyResult(true);
        Assert.True(f.Export.HasSuccess);

        f.Export.Close();
        Assert.False(f.Export.IsOpen);
        Assert.Equal(string.Empty, f.Export.SecretFreeOutput);
        Assert.Equal(string.Empty, f.Export.ShareUriOutput);
        Assert.False(f.Export.HasShareUri);
        Assert.False(f.Export.HasSuccess);
        Assert.False(f.Export.HasError);
        Assert.False(f.Export.CanCopySecretFree);
        Assert.False(f.Export.CanSaveSecretFree);
        Assert.False(f.Export.CanGenerateShareUri);
        Assert.False(f.Export.CanCopyShareUri);
        Assert.False(f.Export.CanSaveShareUri);
        Assert.Equal(string.Empty, f.Export.TargetId);
        Assert.Equal(string.Empty, f.Export.ProfileName);
        Assert.True(f.Export.OpenCommand.CanExecute(null));

        f.Export.Open();
        Assert.Same(text, f.Export.SelectedFormat);
        Assert.StartsWith("Tsubasa-Sharp share profile (secret-free)", f.Export.SecretFreeOutput);
        Assert.False(f.Export.HasShareUri);
        f.Export.Close();
    }

    [Fact]
    public async Task ShareUri_UsesEnvironmentFallback_WhenNoInMemoryPassword_AndLocalizesNoPasswordHint()
    {
        using var f = new Fixture(language: LocalizationService.ChineseSimplified);
        string env = UniqueEnvName();
        ClientProfile profile = ProfileFor(name: "Env node", host: "env.example.com", env: env, obfs: ObfsPrefix.Random, carrier: CarrierSelectionMode.Udp);
        await f.SeedAsync(("env-node", profile));
        await f.Vm.LoadAsync();
        try
        {
            Environment.SetEnvironmentVariable(env, null);
            f.Export.Open();
            Assert.False(f.Export.CanGenerateShareUri);
            Assert.False(f.Export.GenerateShareUriCommand.CanExecute(null));
            Assert.Equal(f.Loc.Format(LocKeys.ProfileExportShareHintNoPassword, env), f.Export.ShareUriHint);
            Assert.Contains(env, f.Export.ShareUriHint);
            Assert.False(f.Export.HasShareUri);
            Assert.Equal(string.Empty, f.Export.ShareUriOutput);
            f.Export.Close();

            Environment.SetEnvironmentVariable(env, FixtureSecret);
            f.Export.Open();
            Assert.True(f.Export.CanGenerateShareUri);
            Assert.Equal(f.Loc[LocKeys.ProfileExportShareHintReady], f.Export.ShareUriHint);
            f.Export.GenerateShareUri();
            ShareProfile decoded = ShareUriCodec.Decode(f.Export.ShareUriOutput);
            Assert.Equal(FixtureSecret, decoded.Password);
            Assert.Equal(CarrierSelectionMode.Udp, decoded.Carrier);
            Assert.Equal("Env node", decoded.Name);
            Assert.Equal(env, decoded.PasswordEnvironmentVariable);

            f.Passwords.Set("env-node", OtherFixtureSecret);
            Assert.False(f.Export.HasShareUri);
            Assert.Equal(string.Empty, f.Export.ShareUriOutput);
            Assert.True(f.Export.CanGenerateShareUri);
            Assert.Equal(f.Loc[LocKeys.ProfileExportShareHintReady], f.Export.ShareUriHint);
            f.Export.GenerateShareUri();
            ShareProfile decodedOther = ShareUriCodec.Decode(f.Export.ShareUriOutput);
            Assert.Equal(OtherFixtureSecret, decodedOther.Password);
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
        }
        await AssertNoFileContainsAsync(f.ProfilesDirectory, FixtureSecret);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, OtherFixtureSecret);
    }

    [Fact]
    public async Task ShareUri_WithInvalidPassword_ShowsInvalidHint_AndDoesNotGenerate()
    {
        using var f = new Fixture();
        string env = UniqueEnvName();
        await f.SeedAsync(("home", TestData.Profile(env: env)));
        await f.Vm.LoadAsync();
        f.Passwords.Set("home", "too-short");
        f.Export.Open();
        Assert.False(f.Export.CanGenerateShareUri);
        Assert.False(f.Export.GenerateShareUriCommand.CanExecute(null));
        Assert.Equal(f.Loc[LocKeys.ProfileExportShareHintInvalid], f.Export.ShareUriHint);
        Assert.Null(f.Export.BuildShareUri());
        Assert.False(f.Export.HasShareUri);
        f.Export.GenerateShareUri();
        Assert.True(f.Export.HasError);
        Assert.Equal(f.Loc[LocKeys.ProfileExportGenerateFailed], f.Export.ErrorText);
        Assert.False(f.Export.HasShareUri);
        Assert.Equal(string.Empty, f.Export.ShareUriOutput);
        f.Export.Close();
        Assert.False(f.Export.HasError);
    }

    [Fact]
    public async Task SelectingAnotherProfile_ClosesExport_AndClearsGeneratedSecret()
    {
        using var f = new Fixture();
        string env = UniqueEnvName();
        await f.SeedAsync(
            ("alpha", ProfileFor(name: "Alpha", host: "alpha.example.com", env: env, carrier: CarrierSelectionMode.Udp)),
            ("beta", ProfileFor(name: "Beta", host: "beta.example.com", env: env, carrier: CarrierSelectionMode.FakeTcp)));
        await f.Vm.LoadAsync();
        f.Passwords.Set("alpha", FixtureSecret);
        Assert.Equal("alpha", f.Vm.SelectedProfile!.Id);
        f.Export.Open();
        f.Export.GenerateShareUri();
        Assert.True(f.Export.HasShareUri);
        string uri = f.Export.ShareUriOutput;

        f.Vm.SelectProfileById("beta");
        Assert.False(f.Export.IsOpen);
        Assert.Equal(string.Empty, f.Export.ShareUriOutput);
        Assert.Equal(string.Empty, f.Export.SecretFreeOutput);
        Assert.False(f.Export.HasShareUri);
        Assert.NotEqual(uri, f.Export.ShareUriOutput);
        Assert.Equal(string.Empty, f.Export.TargetId);

        f.Export.Open();
        Assert.Equal("beta", f.Export.TargetId);
        Assert.Equal("Beta", f.Export.ProfileName);
        Assert.Contains("beta.example.com", f.Export.SecretFreeOutput);
        Assert.DoesNotContain("alpha.example.com", f.Export.SecretFreeOutput);
        Assert.False(f.Export.CanGenerateShareUri);
        f.Export.Close();
    }

    [Fact]
    public async Task CopyAndPickerFeedback_IsLocalized_AndNeverContainsSecretOrUri()
    {
        using var f = new Fixture();
        string env = UniqueEnvName();
        await f.SeedAsync(("home", ProfileFor(env: env)));
        await f.Vm.LoadAsync();
        f.Passwords.Set("home", FixtureSecret);
        f.Export.Open();
        f.Export.ReportSecretFreeCopyResult(true);
        Assert.True(f.Export.HasSuccess);
        Assert.False(f.Export.HasError);
        Assert.Equal(f.Loc[LocKeys.ProfileExportCopySuccess], f.Export.SuccessText);
        f.Export.ReportSecretFreeCopyResult(false);
        Assert.True(f.Export.HasError);
        Assert.False(f.Export.HasSuccess);
        Assert.Equal(f.Loc[LocKeys.ProfileExportCopyFailure], f.Export.ErrorText);

        f.Export.GenerateShareUri();
        string uri = f.Export.ShareUriOutput;
        f.Export.ReportShareUriCopyResult(true);
        Assert.True(f.Export.HasSuccess);
        Assert.False(f.Export.HasError);
        Assert.Equal(f.Loc[LocKeys.ProfileExportShareCopySuccess], f.Export.SuccessText);
        Assert.DoesNotContain(FixtureSecret, f.Export.SuccessText);
        Assert.DoesNotContain(uri, f.Export.SuccessText);

        f.Loc.SetLanguage(LocalizationService.ChineseSimplified);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ProfileExportShareCopySuccess], f.Export.SuccessText);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ProfileExportShareWarning], f.Export.ShareWarningText);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ProfileExportShareHintReady], f.Export.ShareUriHint);
        Assert.Contains("警告", f.Export.ShareWarningText);
        Assert.Equal(ProfileExportFormat.Json, f.Export.SelectedFormat.Value);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ProfileExportFormatJson], f.Export.SelectedFormat.Label);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ProfileExportFormatText], f.Export.FormatOptions.Single(o => o.Value == ProfileExportFormat.Text).Label);

        f.Export.ReportShareUriCopyResult(false);
        Assert.True(f.Export.HasError);
        Assert.False(f.Export.HasSuccess);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ProfileExportShareCopyFailure], f.Export.ErrorText);
        f.Export.ReportFilePickerUnavailable();
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ProfileExportPickerUnavailable], f.Export.ErrorText);
        Assert.True(f.Export.HasShareUri);
        Assert.Equal(uri, f.Export.ShareUriOutput);

        f.Loc.SetLanguage(LocalizationService.English);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ProfileExportPickerUnavailable], f.Export.ErrorText);
        Assert.Contains("WARNING", f.Export.ShareWarningText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ProfileExportShareHintReady], f.Export.ShareUriHint);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ProfileExportFormatJson], f.Export.SelectedFormat.Label);
        f.Export.Close();
    }

    [Fact]
    public async Task SaveSecretFreeAndShareUri_WriteExpectedUtf8_AndKeepSecretsOutOfProfileFiles()
    {
        using var f = new Fixture();
        string env = UniqueEnvName();
        await f.SeedAsync(("home", ProfileFor(env: env)));
        await f.Vm.LoadAsync();
        f.Passwords.Set("home", FixtureSecret);
        f.Export.Open();

        string jsonPath = Path.Combine(f.Dir.Path, "export.json");
        await f.Export.SaveSecretFreeAsync(jsonPath);
        byte[] bytes = await File.ReadAllBytesAsync(jsonPath);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal(f.Export.SecretFreeOutput, Encoding.UTF8.GetString(bytes));
        Assert.True(ShareExport.TryVerifyJson(await File.ReadAllTextAsync(jsonPath), out _));
        Assert.DoesNotContain(FixtureSecret, await File.ReadAllTextAsync(jsonPath));
        Assert.True(f.Export.HasSuccess);
        Assert.False(f.Export.HasError);
        Assert.Equal(f.Loc[LocKeys.ProfileExportSaveSuccess], f.Export.SuccessText);
        Assert.False(f.Export.IsBusy);

        string uriPath = Path.Combine(f.Dir.Path, "share-uri.txt");
        await File.WriteAllTextAsync(uriPath, "kept");
        await f.Export.SaveShareUriAsync(uriPath);
        Assert.Equal("kept", await File.ReadAllTextAsync(uriPath));
        Assert.Equal(f.Loc[LocKeys.ProfileExportSaveSuccess], f.Export.SuccessText);
        Assert.False(f.Export.HasShareUri);

        f.Export.GenerateShareUri();
        string uri = f.Export.ShareUriOutput;
        await f.Export.SaveShareUriAsync(uriPath);
        Assert.Equal(uri, await File.ReadAllTextAsync(uriPath));
        Assert.Contains(FixtureSecret, await File.ReadAllTextAsync(uriPath));
        Assert.True(f.Export.HasSuccess);
        Assert.False(f.Export.HasError);
        Assert.Equal(f.Loc[LocKeys.ProfileExportShareSaveSuccess], f.Export.SuccessText);
        Assert.DoesNotContain(FixtureSecret, f.Export.SuccessText);
        Assert.DoesNotContain(uri, f.Export.SuccessText);
        Assert.Equal(f.Loc[LocKeys.ProfileExportShareWarning], f.Export.ShareWarningText);
        Assert.True(f.Export.HasShareUri);
        Assert.False(f.Export.IsBusy);

        await AssertNoFileContainsAsync(f.ProfilesDirectory, FixtureSecret);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, uri);

        f.Export.Close();
        Assert.Equal(string.Empty, f.Export.ShareUriOutput);
    }

    [Fact]
    public async Task SaveFailures_ReportLocalizedErrorsWithoutPathOrSecret_AndAllowRetry()
    {
        using var f = new Fixture();
        string env = UniqueEnvName();
        await f.SeedAsync(("home", ProfileFor(env: env)));
        await f.Vm.LoadAsync();
        f.Passwords.Set("home", FixtureSecret);
        f.Export.Open();
        f.Export.GenerateShareUri();
        string uri = f.Export.ShareUriOutput;

        await f.Export.SaveSecretFreeAsync("   ");
        Assert.True(f.Export.HasError);
        Assert.Equal(f.Loc[LocKeys.ProfileExportPickerUnavailable], f.Export.ErrorText);
        Assert.False(f.Export.IsBusy);
        Assert.True(f.Export.HasShareUri);

        f.Export.ReportFilePickerUnavailable();
        Assert.Equal(f.Loc[LocKeys.ProfileExportPickerUnavailable], f.Export.ErrorText);
        Assert.False(f.Export.HasSuccess);

        string directoryPath = Path.Combine(f.Dir.Path, "destination-folder");
        Directory.CreateDirectory(directoryPath);
        await f.Export.SaveShareUriAsync(directoryPath);
        Assert.True(f.Export.HasError);
        Assert.Equal(f.Loc[LocKeys.ProfileExportSaveFailure], f.Export.ErrorText);
        Assert.False(f.Export.HasSuccess);
        Assert.DoesNotContain(FixtureSecret, f.Export.ErrorText);
        Assert.DoesNotContain(uri, f.Export.ErrorText);
        Assert.DoesNotContain(directoryPath, f.Export.ErrorText);
        Assert.False(f.Export.IsBusy);
        Assert.True(f.Export.CanSaveShareUri);
        Assert.True(f.Export.CanCopyShareUri);
        Assert.True(f.Export.CanSaveSecretFree);
        Assert.True(f.Export.CloseCommand.CanExecute(null));
        Assert.True(f.Export.HasShareUri);
        Assert.Equal(uri, f.Export.ShareUriOutput);
        f.Export.Close();
        Assert.False(f.Export.HasError);
    }

    [Fact]
    public void BuildSuggestedFileName_StripsPathSeparatorsControlAndLeadingDots()
    {
        string name = ProfileExportViewModel.BuildSuggestedFileName("tsubasa-profile-", "../a/b\\c\n:d", ".json");
        Assert.StartsWith("tsubasa-profile-", name);
        Assert.EndsWith(".json", name);
        Assert.DoesNotContain("/", name);
        Assert.DoesNotContain("\\", name);
        Assert.DoesNotContain("\n", name);
        Assert.DoesNotContain("..", name);
        Assert.Equal("tsubasa-profile-profile.txt", ProfileExportViewModel.BuildSuggestedFileName("tsubasa-profile-", "", ".txt"));
        Assert.Equal("tsubasa-profile-profile.json", ProfileExportViewModel.BuildSuggestedFileName("tsubasa-profile-", "  ...  ", ".json"));
        string longName = ProfileExportViewModel.BuildSuggestedFileName("tsubasa-profile-", new string('a', 200), ".json");
        Assert.True(longName.Length <= "tsubasa-profile-".Length + 64 + ".json".Length);
    }

    [Fact]
    public async Task Shell_ImportedShare_ExportsThroughProfilesPanel_IncludingCarrierAndInMemoryPassword()
    {
        using var dir = new TempDirectory();
        var catalog = new ClientProfileCatalog(Path.Combine(dir.Path, "profiles"));
        var hooked = new HookedProfileCatalog(new ProfileCatalogService(catalog));
        var loc = TestData.Loc(LocalizationService.English);
        var session = new FakeSession();
        var shell = new ShellViewModel(loc, session, hooked, null, new FakeProxyService(), new InMemoryPreferences(),
            new AppInfo("1.0.0", ".NET 11", "Avalonia", "Test"));
        try
        {
            await shell.InitializeAsync();
            var share = new ShareProfile
            {
                Name = "Imported node",
                ServerHost = "imported.example.com",
                ServerPort = 7443,
                FecGeneration = 16,
                FecRepairs = 8,
                Harq = true,
                Reorder = true,
                ObfsPrefix = ObfsPrefix.Tls,
                Carrier = CarrierSelectionMode.FakeTcp,
                PasswordEnvironmentVariable = UniqueEnvName(),
                Password = FixtureSecret,
            };
            shell.ShareImport.Open();
            shell.ShareImport.ShareTextInput = ShareUriCodec.Encode(share);
            await shell.ShareImport.ImportTextAsync();
            Assert.True(shell.ShareImport.HasSuccess);
            ProfileItemViewModel imported = Assert.Single(shell.Nodes.Profiles);
            Assert.Same(imported, shell.Nodes.SelectedProfile);

            ProfileExportViewModel export = shell.Nodes.Export;
            Assert.True(export.OpenCommand.CanExecute(null));
            export.Open();
            Assert.True(export.IsOpen);
            Assert.Equal("imported-node", export.TargetId);
            Assert.True(ShareExport.TryReadJson(export.SecretFreeOutput, out ShareExportProfile? exported, out _));
            Assert.Equal(CarrierSelectionMode.FakeTcp, exported!.Carrier);
            Assert.DoesNotContain(FixtureSecret, export.SecretFreeOutput);
            export.GenerateShareUri();
            ShareProfile decoded = ShareUriCodec.Decode(export.ShareUriOutput);
            Assert.Equal(FixtureSecret, decoded.Password);
            Assert.Equal(CarrierSelectionMode.FakeTcp, decoded.Carrier);
            export.Close();
            Assert.False(export.IsOpen);
            Assert.Equal(string.Empty, export.ShareUriOutput);
            await AssertNoFileContainsAsync(Path.Combine(dir.Path, "profiles"), FixtureSecret);
        }
        finally
        {
            shell.Dispose();
            dir.Dispose();
        }
    }
}

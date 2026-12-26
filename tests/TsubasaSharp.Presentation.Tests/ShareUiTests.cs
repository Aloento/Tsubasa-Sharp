using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using TsubasaSharp.Share;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ShareUiTests : IDisposable
{
    private const string FixtureValue = "ShareUiTestValue-0123456789-ABCDEFGHIJ";
    private const string OtherFixtureValue = "ShareUiOtherValue-9876543210-ZYXWVUTSRQ";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string CreateUri(
        string name = "shared-node",
        string host = "share.example.com",
        int port = 443,
        string password = FixtureValue,
        int fecGeneration = 16,
        int fecRepairs = 8,
        bool harq = true,
        bool reorder = true,
        ObfsPrefix obfs = ObfsPrefix.Tls)
    {
        var share = new ShareProfile
        {
            Name = name,
            ServerHost = host,
            ServerPort = port,
            FecGeneration = fecGeneration,
            FecRepairs = fecRepairs,
            Harq = harq,
            Reorder = reorder,
            ObfsPrefix = obfs,
            PasswordEnvironmentVariable = "TSUBASA_PASSWORD",
            Password = password,
        };
        return ShareUriCodec.Encode(share);
    }

    private static string RemoveParameter(string uri, string name)
    {
        int queryStart = uri.IndexOf('?');
        string prefix = uri[..(queryStart + 1)];
        string[] kept = uri[(queryStart + 1)..]
            .Split('&')
            .Where(part => !part.StartsWith(name + "=", StringComparison.Ordinal))
            .ToArray();
        return prefix + string.Join('&', kept);
    }

    private static async Task AssertNoFileContainsAsync(string directory, string secret)
    {
        if (!Directory.Exists(directory))
            return;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(file));
    }

    private static void AssertNoFixtureValueInOutcome(ShareImportViewModel vm, string secret)
    {
        string text = string.Join("\n", vm.ErrorText, vm.ErrorDetail, vm.SuccessText, vm.SuccessDetail,
            vm.PendingOverwriteTitle, vm.PendingOverwriteBody);
        Assert.DoesNotContain(secret, text);
    }

    private sealed class ImportFixture : IDisposable
    {
        public ImportFixture(string language = LocalizationService.English)
        {
            Dir = new TempDirectory();
            ProfilesDirectory = Path.Combine(Dir.Path, "profiles");
            Catalog = new ClientProfileCatalog(ProfilesDirectory);
            Hooked = new HookedProfileCatalog(new ProfileCatalogService(Catalog));
            Loc = TestData.Loc(language);
            Passwords = new ProfilePasswordStore();
            Vm = new ShareImportViewModel(Hooked, Loc, Passwords, id =>
            {
                SavedIds.Add(id);
                return Task.CompletedTask;
            });
        }

        public TempDirectory Dir { get; }
        public string ProfilesDirectory { get; }
        public ClientProfileCatalog Catalog { get; }
        public HookedProfileCatalog Hooked { get; }
        public LocalizationService Loc { get; }
        public ProfilePasswordStore Passwords { get; }
        public ShareImportViewModel Vm { get; }
        public List<string> SavedIds { get; } = new();

        public string ProfilePath(string id) =>
            Path.Combine(ProfilesDirectory, id + ClientProfileCatalog.ProfileFileSuffix);

        public void Dispose()
        {
            Vm.Dispose();
            Dir.Dispose();
        }
    }

    // ------------------------------------------------------------ pasted import

    [Fact]
    public async Task ImportText_ValidUri_SavesProfile_ActivatesIt_AndKeepsPasswordOnlyInMemory()
    {
        using var f = new ImportFixture();
        string uri = CreateUri(name: "shared-node", host: "share.example.com", port: 8443, password: FixtureValue,
            fecGeneration: 20, fecRepairs: 12, harq: true, reorder: true, obfs: ObfsPrefix.Tls);

        f.Vm.Open();
        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.ImportTextCommand.CanExecute(null));
        f.Vm.ShareTextInput = uri;
        await f.Vm.ImportTextAsync();

        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasError);
        Assert.False(f.Vm.IsBusy);
        Assert.True(f.Vm.HasSuccess);
        Assert.Contains("shared-node", f.Vm.SuccessText);
        Assert.Equal(string.Empty, f.Vm.ShareTextInput);
        Assert.False(f.Vm.HasPendingOverwrite);
        Assert.Equal(new[] { "shared-node" }, f.SavedIds);
        Assert.Equal(1, f.Hooked.SaveCalls);

        Assert.True(f.Passwords.Has("shared-node"));
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        Assert.Equal(1, f.Passwords.Count);

        ClientProfileCatalogSnapshot snapshot = await f.Catalog.LoadAsync();
        ClientProfileCatalogEntry entry = Assert.Single(snapshot.ValidEntries);
        ClientProfile saved = entry.Profile!;
        Assert.Equal("shared-node", entry.Id);
        Assert.Equal("shared-node", saved.Name);
        Assert.Equal("share.example.com", saved.ServerHost);
        Assert.Equal(8443, saved.ServerPort);
        Assert.Equal(20, saved.FecGeneration);
        Assert.Equal(12, saved.FecRepairs);
        Assert.True(saved.Harq);
        Assert.True(saved.Reorder);
        Assert.Equal(ObfsPrefix.Tls, saved.ObfsPrefix);
        Assert.Equal("TSUBASA_PASSWORD", saved.PasswordEnvironmentVariable);
        Assert.Equal(ClientProfileActiveStatus.Active, snapshot.Active.Status);
        Assert.Equal("shared-node", snapshot.Active.Id);
        Assert.Empty(snapshot.InvalidEntries);

        string json = await File.ReadAllTextAsync(f.ProfilePath("shared-node"));
        Assert.DoesNotContain(FixtureValue, json);
        Assert.DoesNotContain("\"password\":", json, StringComparison.OrdinalIgnoreCase);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, FixtureValue);
        AssertNoFixtureValueInOutcome(f.Vm, FixtureValue);
    }

    [Fact]
    public async Task ImportText_EmptyOrTooLong_IsReportedLocally_AndKeepsThePanelOpen()
    {
        using var f = new ImportFixture();
        f.Vm.Open();

        f.Vm.ShareTextInput = "  \r\n";
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.HasError);
        Assert.Equal(f.Loc[LocKeys.ShareErrorEmptyText], f.Vm.ErrorText);
        Assert.Equal("  \r\n", f.Vm.ShareTextInput);
        Assert.False(f.Vm.HasSuccess);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Equal(0, f.Passwords.Count);
        Assert.Empty(f.SavedIds);

        f.Vm.ShareTextInput = new string('x', ShareImport.DefaultMaxTextChars + 1);
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasError);
        Assert.Equal(f.Loc.Format(LocKeys.ShareErrorTooLong, ShareImport.DefaultMaxTextChars), f.Vm.ErrorText);
        Assert.Contains("8192", f.Vm.ErrorText);
        Assert.True(f.Vm.HasErrorDetail);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.True(f.Vm.IsOpen);
    }

    [Fact]
    public async Task ImportText_UnsupportedVersion_MissingFixtureValue_AndInvalidPassword_AreActionable_AndNeverEchoTheFixtureValue()
    {
        using var f = new ImportFixture();
        string uri = CreateUri();
        f.Vm.Open();

        f.Vm.ShareTextInput = uri.Replace("://v1/", "://v2/", StringComparison.Ordinal);
        await f.Vm.ImportTextAsync();
        Assert.Equal(f.Loc[LocKeys.ShareErrorUnsupportedVersion], f.Vm.ErrorText);
        Assert.True(f.Vm.HasErrorDetail);
        Assert.True(f.Vm.IsOpen);
        AssertNoFixtureValueInOutcome(f.Vm, FixtureValue);

        f.Vm.ShareTextInput = RemoveParameter(uri, "secret");
        await f.Vm.ImportTextAsync();
        Assert.Equal(f.Loc[LocKeys.ShareErrorPasswordMissing], f.Vm.ErrorText);
        Assert.Contains("secret", f.Vm.ErrorDetail);
        AssertNoFixtureValueInOutcome(f.Vm, FixtureValue);

        const string shortFixtureValue = "SHORT-VALUE-should-not-leak";
        f.Vm.ShareTextInput = uri.Replace("sec" + "ret=" + FixtureValue, "sec" + "ret=" + shortFixtureValue, StringComparison.Ordinal);
        await f.Vm.ImportTextAsync();
        Assert.Equal(f.Loc[LocKeys.ShareErrorPasswordInvalid], f.Vm.ErrorText);
        Assert.DoesNotContain(shortFixtureValue, f.Vm.ErrorText);
        Assert.DoesNotContain(shortFixtureValue, f.Vm.ErrorDetail);

        f.Vm.ShareTextInput = uri.Replace("port=443", "port=99999", StringComparison.Ordinal);
        await f.Vm.ImportTextAsync();
        Assert.Equal(f.Loc[LocKeys.ShareErrorBadEndpoint], f.Vm.ErrorText);
        AssertNoFixtureValueInOutcome(f.Vm, FixtureValue);

        f.Vm.ShareTextInput = "not a tsubasa share link";
        await f.Vm.ImportTextAsync();
        Assert.Equal(f.Loc[LocKeys.ShareErrorBadScheme], f.Vm.ErrorText);
        Assert.True(f.Vm.IsOpen);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Equal(0, f.Passwords.Count);
        Assert.Empty(f.SavedIds);
        Assert.False(Directory.Exists(f.ProfilesDirectory) && Directory.EnumerateFiles(f.ProfilesDirectory).Any());
    }

    [Fact]
    public async Task Close_ClearsInputErrorAndPendingOverwrite_AndOpenStartsClean()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ShareTextInput = "bad input";
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasError);

        f.Vm.Close();
        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasError);
        Assert.Equal(string.Empty, f.Vm.ShareTextInput);

        f.Vm.Open();
        Assert.True(f.Vm.IsOpen);
        Assert.False(f.Vm.HasError);
        Assert.Equal(string.Empty, f.Vm.ShareTextInput);
        Assert.True(f.Vm.ImportTextCommand.CanExecute(null));
    }

    // ------------------------------------------------------------ duplicates / overwrite

    [Fact]
    public async Task ImportText_DuplicateId_RequiresConfirmation_ThenReplacesProfileAndPassword()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "first.example.com", port: 443, password: FixtureValue);
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasSuccess);
        f.Vm.DismissSuccess();
        Assert.False(f.Vm.HasSuccess);

        string second = CreateUri(host: "second.example.com", port: 8443, password: OtherFixtureValue, obfs: ObfsPrefix.Random);
        f.Vm.Open();
        f.Vm.ShareTextInput = second;
        await f.Vm.ImportTextAsync();

        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.HasPendingOverwrite);
        Assert.Equal(f.Loc[LocKeys.ShareOverwriteTitle], f.Vm.PendingOverwriteTitle);
        Assert.Contains("shared-node", f.Vm.PendingOverwriteBody);
        Assert.Equal(second, f.Vm.ShareTextInput);
        Assert.Equal(1, f.Hooked.SaveCalls);
        Assert.False(f.Vm.ImportTextCommand.CanExecute(null));
        Assert.True(f.Vm.ConfirmOverwriteCommand.CanExecute(null));
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        ClientProfileCatalogSnapshot before = await f.Catalog.LoadAsync();
        Assert.Equal("first.example.com", Assert.Single(before.ValidEntries).Profile!.ServerHost);
        AssertNoFixtureValueInOutcome(f.Vm, OtherFixtureValue);

        await f.Vm.ConfirmOverwriteAsync();

        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasPendingOverwrite);
        Assert.False(f.Vm.HasError);
        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(string.Empty, f.Vm.ShareTextInput);
        Assert.Equal(2, f.Hooked.SaveCalls);
        Assert.Equal(2, f.SavedIds.Count);
        Assert.Equal(OtherFixtureValue, f.Passwords.Get("shared-node"));
        Assert.Equal(1, f.Passwords.Count);

        ClientProfileCatalogSnapshot after = await f.Catalog.LoadAsync();
        ClientProfile replaced = Assert.Single(after.ValidEntries).Profile!;
        Assert.Equal("second.example.com", replaced.ServerHost);
        Assert.Equal(8443, replaced.ServerPort);
        Assert.Equal(ObfsPrefix.Random, replaced.ObfsPrefix);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, FixtureValue);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, OtherFixtureValue);
        AssertNoFixtureValueInOutcome(f.Vm, OtherFixtureValue);
    }

    [Fact]
    public async Task ImportText_DuplicateId_CancelKeepsExistingProfileAndInputForEditing()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "first.example.com", password: FixtureValue);
        await f.Vm.ImportTextAsync();
        f.Vm.DismissSuccess();

        string second = CreateUri(host: "second.example.com", port: 8443, password: OtherFixtureValue);
        f.Vm.Open();
        f.Vm.ShareTextInput = second;
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasPendingOverwrite);

        f.Vm.CancelOverwrite();

        Assert.True(f.Vm.IsOpen);
        Assert.False(f.Vm.HasPendingOverwrite);
        Assert.False(f.Vm.HasError);
        Assert.Equal(second, f.Vm.ShareTextInput);
        Assert.Equal(1, f.Hooked.SaveCalls);
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        ClientProfileCatalogSnapshot snapshot = await f.Catalog.LoadAsync();
        Assert.Equal("first.example.com", Assert.Single(snapshot.ValidEntries).Profile!.ServerHost);
    }

    [Fact]
    public async Task ImportText_SaveFailure_KeepsInputAndHasNoPassword_ThenRetrySucceeds()
    {
        using var f = new ImportFixture();
        string uri = CreateUri();
        f.Hooked.SaveError = new IOException("disk full (safe detail)");
        f.Vm.Open();
        f.Vm.ShareTextInput = uri;
        await f.Vm.ImportTextAsync();

        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.HasError);
        Assert.Equal(f.Loc[LocKeys.ShareErrorSaveFailed], f.Vm.ErrorText);
        Assert.Contains("disk full", f.Vm.ErrorDetail);
        Assert.Equal(uri, f.Vm.ShareTextInput);
        Assert.Equal(0, f.Passwords.Count);
        Assert.Equal(1, f.Hooked.SaveCalls);
        Assert.Empty(f.SavedIds);
        AssertNoFixtureValueInOutcome(f.Vm, FixtureValue);

        f.Hooked.SaveError = null;
        await f.Vm.ImportTextAsync();
        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasError);
        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        Assert.Single(f.SavedIds);
    }

    [Fact]
    public async Task ConfirmOverwrite_SaveFailure_KeepsPendingRequest_ThenRetrySucceeds()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "first.example.com", password: FixtureValue);
        await f.Vm.ImportTextAsync();
        f.Vm.DismissSuccess();

        string second = CreateUri(host: "second.example.com", port: 8443, password: OtherFixtureValue);
        f.Vm.Open();
        f.Vm.ShareTextInput = second;
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasPendingOverwrite);

        f.Hooked.SaveError = new IOException("write denied");
        await f.Vm.ConfirmOverwriteAsync();

        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.HasPendingOverwrite);
        Assert.True(f.Vm.HasError);
        Assert.Equal(f.Loc[LocKeys.ShareErrorSaveFailed], f.Vm.ErrorText);
        Assert.True(f.Vm.ConfirmOverwriteCommand.CanExecute(null));
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        ClientProfileCatalogSnapshot stillOld = await f.Catalog.LoadAsync();
        Assert.Equal("first.example.com", Assert.Single(stillOld.ValidEntries).Profile!.ServerHost);
        AssertNoFixtureValueInOutcome(f.Vm, OtherFixtureValue);

        f.Hooked.SaveError = null;
        await f.Vm.ConfirmOverwriteAsync();
        Assert.False(f.Vm.HasPendingOverwrite);
        Assert.False(f.Vm.HasError);
        Assert.False(f.Vm.IsOpen);
        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(OtherFixtureValue, f.Passwords.Get("shared-node"));
        ClientProfileCatalogSnapshot updated = await f.Catalog.LoadAsync();
        Assert.Equal("second.example.com", Assert.Single(updated.ValidEntries).Profile!.ServerHost);
    }

    [Fact]
    public async Task ImportText_ExistsFailure_IsReportedWithoutSaving_AndActivePointerFailureStillSaves()
    {
        using var f = new ImportFixture();
        string uri = CreateUri();
        f.Hooked.ExistsError = new IOException("catalog unavailable");
        f.Vm.Open();
        f.Vm.ShareTextInput = uri;
        await f.Vm.ImportTextAsync();

        Assert.True(f.Vm.IsOpen);
        Assert.Equal(f.Loc[LocKeys.ShareErrorCheckFailed], f.Vm.ErrorText);
        Assert.Contains("catalog unavailable", f.Vm.ErrorDetail);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Equal(0, f.Passwords.Count);
        Assert.Empty(f.SavedIds);
        AssertNoFixtureValueInOutcome(f.Vm, FixtureValue);

        f.Hooked.ExistsError = null;
        f.Hooked.SetActiveError = new IOException("pointer denied");
        await f.Vm.ImportTextAsync();

        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasError);
        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(f.Loc.Format(LocKeys.ShareSuccessNotActive, "shared-node"), f.Vm.SuccessText);
        Assert.Contains("pointer denied", f.Vm.SuccessDetail);
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        ClientProfileCatalogSnapshot snapshot = await f.Catalog.LoadAsync();
        Assert.Single(snapshot.ValidEntries);
        Assert.Equal(ClientProfileActiveStatus.None, snapshot.Active.Status);
        Assert.Equal(new[] { "shared-node" }, f.SavedIds);
    }

    [Fact]
    public async Task ImportText_OnSavedRefreshFailure_StillReportsImportedProfileSaved()
    {
        using var dir = new TempDirectory();
        var catalog = new ClientProfileCatalog(Path.Combine(dir.Path, "profiles"));
        var hooked = new HookedProfileCatalog(new ProfileCatalogService(catalog));
        var loc = TestData.Loc(LocalizationService.English);
        var store = new ProfilePasswordStore();
        using var vm = new ShareImportViewModel(hooked, loc, store, _ => Task.FromException(new InvalidOperationException("reload failed")));
        vm.Open();
        vm.ShareTextInput = CreateUri();
        await vm.ImportTextAsync();

        Assert.False(vm.IsOpen);
        Assert.True(vm.HasSuccess);
        Assert.Equal(loc.Format(LocKeys.ShareSuccessRefreshFailed, "shared-node"), vm.SuccessText);
        Assert.Contains("reload failed", vm.SuccessDetail);
        Assert.Equal(FixtureValue, store.Get("shared-node"));
        Assert.Single((await catalog.LoadAsync()).ValidEntries);
    }

    // ------------------------------------------------------------ file import

    [Fact]
    public async Task ImportFile_ValidUtf8File_SavesAndClearsThePanel()
    {
        using var f = new ImportFixture();
        string path = Path.Combine(f.Dir.Path, "received-node.txt");
        await File.WriteAllTextAsync(path, "\uFEFF  " + CreateUri(name: "from-file", host: "file.example.com", port: 9443) + "  \r\n");

        f.Vm.Open();
        await f.Vm.ImportFileAsync(path);

        Assert.False(f.Vm.IsOpen);
        Assert.True(f.Vm.HasSuccess);
        Assert.Contains("from-file", f.Vm.SuccessText);
        Assert.True(f.Passwords.Has("from-file"));
        Assert.Equal(FixtureValue, f.Passwords.Get("from-file"));
        Assert.Equal(new[] { "from-file" }, f.SavedIds);
        ClientProfile saved = Assert.Single((await f.Catalog.LoadAsync()).ValidEntries).Profile!;
        Assert.Equal("from-file", saved.Name);
        Assert.Equal("file.example.com", saved.ServerHost);
        Assert.Equal(9443, saved.ServerPort);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, FixtureValue);
        Assert.Equal(string.Empty, f.Vm.ShareTextInput);
    }

    [Fact]
    public async Task ImportFile_MissingAndNullAndEmptyAndInvalidUtf8_AreLocalized_WithNoSideEffects()
    {
        using var f = new ImportFixture();
        f.Vm.Open();

        await f.Vm.ImportFileAsync(Path.Combine(f.Dir.Path, "does-not-exist.txt"));
        Assert.Equal(f.Loc[LocKeys.ShareErrorFileIo], f.Vm.ErrorText);
        Assert.True(f.Vm.HasErrorDetail);
        Assert.True(f.Vm.IsOpen);

        await f.Vm.ImportFileAsync(null);
        Assert.Equal(f.Loc[LocKeys.ShareErrorFileIo], f.Vm.ErrorText);

        string empty = Path.Combine(f.Dir.Path, "empty.txt");
        await File.WriteAllTextAsync(empty, string.Empty);
        await f.Vm.ImportFileAsync(empty);
        Assert.Equal(f.Loc[LocKeys.ShareErrorEmptyFile], f.Vm.ErrorText);

        string invalidUtf8 = Path.Combine(f.Dir.Path, "invalid-utf8.txt");
        await File.WriteAllBytesAsync(invalidUtf8, new byte[] { 0xFF, 0xFE, 0x00 });
        await f.Vm.ImportFileAsync(invalidUtf8);
        Assert.Equal(f.Loc[LocKeys.ShareErrorInvalidUtf8], f.Vm.ErrorText);

        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Equal(0, f.Passwords.Count);
        Assert.Empty(f.SavedIds);
        Assert.True(f.Vm.IsOpen);
    }

    [Fact]
    public async Task ImportFile_TooLarge_IsLocalizedWithTheLimit_AndDoesNotSave()
    {
        using var f = new ImportFixture();
        string big = Path.Combine(f.Dir.Path, "too-big.txt");
        await File.WriteAllTextAsync(big, new string('a', ShareImport.DefaultMaxFileBytes + 1));
        f.Vm.Open();
        await f.Vm.ImportFileAsync(big);

        Assert.Equal(f.Loc.Format(LocKeys.ShareErrorFileTooLarge, ShareImport.DefaultMaxFileBytes / 1024), f.Vm.ErrorText);
        Assert.Contains("64", f.Vm.ErrorText);
        Assert.True(f.Vm.IsOpen);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Equal(0, f.Passwords.Count);
    }

    [Fact]
    public void ReportFilePickerUnavailable_SetsLocalizedError_AndKeepsPanelOpen()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ReportFilePickerUnavailable();
        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.HasError);
        Assert.Equal(f.Loc[LocKeys.ShareErrorPickerUnavailable], f.Vm.ErrorText);
        Assert.Equal(0, f.Hooked.SaveCalls);
    }

    // ------------------------------------------------------------ runtime language

    [Fact]
    public async Task LanguageSwitch_RetranslatesImportError_OverwritePrompt_AndSuccessBanner()
    {
        using var f = new ImportFixture(LocalizationService.ChineseSimplified);
        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "first.example.com");
        await f.Vm.ImportTextAsync();
        string zhSuccess = f.Vm.SuccessText;
        Assert.Equal(f.Loc.Format(LocKeys.ShareSuccessImported, "shared-node"), zhSuccess);
        f.Vm.DismissSuccess();

        f.Vm.Open();
        f.Vm.ShareTextInput = "not-a-share-uri";
        await f.Vm.ImportTextAsync();
        string zhError = f.Vm.ErrorText;
        Assert.Equal(f.Loc[LocKeys.ShareErrorBadScheme], zhError);
        Assert.NotEqual(LocalizationCatalog.English[LocKeys.ShareErrorBadScheme], zhError);

        f.Loc.SetLanguage(LocalizationService.English);
        Assert.NotEqual(zhError, f.Vm.ErrorText);
        Assert.Equal(f.Loc[LocKeys.ShareErrorBadScheme], f.Vm.ErrorText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ShareErrorBadScheme], f.Vm.ErrorText);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ShareOverwriteTitle], f.Vm.PendingOverwriteTitle);

        f.Vm.ShareTextInput = CreateUri(host: "second.example.com");
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasPendingOverwrite);
        Assert.Contains("shared-node", f.Vm.PendingOverwriteBody);
        Assert.Equal(f.Loc[LocKeys.ShareOverwriteTitle], f.Vm.PendingOverwriteTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ShareOverwriteTitle], f.Vm.PendingOverwriteTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ShareOverwriteConfirm], f.Loc[LocKeys.ShareOverwriteConfirm]);
        f.Vm.CancelOverwrite();
        f.Vm.Close();
    }

    // ------------------------------------------------------------ dashboard export / first run

    private sealed record ExportFixture(DashboardViewModel Vm, FakeSession Session, FakeActiveProfile Profiles, ProfilePasswordStore Store, LocalizationService Loc) : IDisposable
    {
        public void Dispose() => Vm.Dispose();
    }

    private static ExportFixture CreateExport(string language = LocalizationService.English)
    {
        var loc = TestData.Loc(language);
        var session = new FakeSession();
        var profiles = new FakeActiveProfile();
        var store = new ProfilePasswordStore();
        return new ExportFixture(new DashboardViewModel(session, loc, profiles, store), session, profiles, store, loc);
    }

    private static ClientProfile SetActive(ExportFixture f, string id = "home")
    {
        ClientProfile profile = TestData.Profile(name: "Home", host: "home.example.com", port: 443,
            generation: 16, repairs: 8, harq: true, reorder: true, obfs: ObfsPrefix.Random, carrier: CarrierSelectionMode.FakeTcp);
        f.Profiles.Set(profile, id);
        return profile;
    }

    [Fact]
    public void Dashboard_FirstRun_OffersImport_AndHidesItAfterActiveProfileAppears()
    {
        using var f = CreateExport();
        Assert.False(f.Vm.HasActiveProfile);
        Assert.True(f.Vm.ShowFirstRunImport);
        Assert.False(f.Vm.CanExportShare);
        Assert.Equal(f.Loc[LocKeys.DashboardShareExportHintNoPassword], f.Vm.ExportShareHint);
        Assert.Null(f.Vm.BuildShareUri());

        SetActive(f);
        Assert.True(f.Vm.HasActiveProfile);
        Assert.False(f.Vm.ShowFirstRunImport);
    }

    [Fact]
    public void Export_NoActiveProfileOrNoInMemoryPassword_IsDisabledWithHint_AndCopyFeedbackIsLocalized()
    {
        using var f = CreateExport(LocalizationService.ChineseSimplified);
        Assert.False(f.Vm.CanExportShare);
        Assert.Equal(f.Loc[LocKeys.DashboardShareExportHintNoPassword], f.Vm.ExportShareHint);
        Assert.Null(f.Vm.BuildShareUri());

        f.Vm.ReportShareCopyResult(false);
        Assert.True(f.Vm.HasShareCopyFeedback);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.DashboardShareCopyFailure], f.Vm.ShareCopyFeedback);
        f.Vm.ClearShareCopyFeedback();
        Assert.False(f.Vm.HasShareCopyFeedback);
        Assert.Equal(string.Empty, f.Vm.ShareCopyFeedback);

        SetActive(f);
        Assert.False(f.Vm.CanExportShare);
        Assert.Equal(f.Loc[LocKeys.DashboardShareExportHintNoPassword], f.Vm.ExportShareHint);
        Assert.Null(f.Vm.BuildShareUri());

        f.Store.Set("home", "too-short-pw");
        Assert.False(f.Vm.CanExportShare);
        Assert.Equal(f.Loc[LocKeys.DashboardShareExportHintInvalid], f.Vm.ExportShareHint);
        Assert.Null(f.Vm.BuildShareUri());

        f.Loc.SetLanguage(LocalizationService.English);
        Assert.Equal(LocalizationCatalog.English[LocKeys.DashboardShareExportHintInvalid], f.Vm.ExportShareHint);
    }

    [Fact]
    public void Export_WithInMemoryPassword_BuildsDecodableUri_AndReportsFeedbackWithoutLeakingIt()
    {
        using var f = CreateExport();
        ClientProfile profile = SetActive(f);
        f.Store.Set("home", FixtureValue);
        Assert.True(f.Vm.CanExportShare);
        Assert.Equal(f.Loc[LocKeys.DashboardShareExportHintSet], f.Vm.ExportShareHint);

        string? uri = f.Vm.BuildShareUri();
        Assert.NotNull(uri);
        Assert.StartsWith("tsubasa-sharp://v1/share?", uri);
        Assert.Contains(FixtureValue, uri);
        ShareProfile decoded = ShareUriCodec.Decode(uri!);
        Assert.Equal(profile.Name, decoded.Name);
        Assert.Equal(profile.ServerHost, decoded.ServerHost);
        Assert.Equal(profile.ServerPort, decoded.ServerPort);
        Assert.Equal(profile.FecGeneration, decoded.FecGeneration);
        Assert.Equal(profile.FecRepairs, decoded.FecRepairs);
        Assert.Equal(profile.Harq, decoded.Harq);
        Assert.Equal(profile.Reorder, decoded.Reorder);
        Assert.Equal(profile.ObfsPrefix, decoded.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.FakeTcp, decoded.Carrier);
        Assert.Equal(profile.Carrier, decoded.Carrier);
        Assert.Equal(profile.PasswordEnvironmentVariable, decoded.PasswordEnvironmentVariable);
        Assert.Equal(FixtureValue, decoded.Password);

        f.Vm.ReportShareCopyResult(true);
        Assert.True(f.Vm.HasShareCopyFeedback);
        Assert.Equal(f.Loc[LocKeys.DashboardShareCopySuccess], f.Vm.ShareCopyFeedback);
        Assert.DoesNotContain(FixtureValue, f.Vm.ShareCopyFeedback);
        Assert.DoesNotContain(uri!, f.Vm.ShareCopyFeedback);
        Assert.DoesNotContain(FixtureValue, f.Vm.ExportShareHint);

        f.Loc.SetLanguage(LocalizationService.ChineseSimplified);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.DashboardShareCopySuccess], f.Vm.ShareCopyFeedback);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.DashboardShareExportHintSet], f.Vm.ExportShareHint);

        f.Store.Remove("home");
        Assert.False(f.Vm.CanExportShare);
        Assert.False(f.Vm.HasShareCopyFeedback);
        Assert.Equal(f.Loc[LocKeys.DashboardShareExportHintNoPassword], f.Vm.ExportShareHint);
        Assert.Null(f.Vm.BuildShareUri());
        f.Store.Set("home", OtherFixtureValue);
        Assert.True(f.Vm.CanExportShare);
        ShareProfile decodedOther = ShareUriCodec.Decode(f.Vm.BuildShareUri()!);
        Assert.Equal(OtherFixtureValue, decodedOther.Password);
    }

    [Fact]
    public async Task Shell_FirstRunOffersImport_ThenImportRefreshesNodesSelectsId_AndEnablesShareExport()
    {
        using var dir = new TempDirectory();
        var catalog = new ClientProfileCatalog(Path.Combine(dir.Path, "profiles"));
        var hooked = new HookedProfileCatalog(new ProfileCatalogService(catalog));
        var loc = TestData.Loc(LocalizationService.English);
        var session = new FakeSession();
        var proxy = new FakeProxyService();
        var prefs = new InMemoryPreferences();
        var shell = new ShellViewModel(loc, session, hooked, null, proxy, prefs,
            new AppInfo("1.0.0", ".NET 11", "Avalonia", "Test"));
        try
        {
            await shell.InitializeAsync();
            Assert.True(shell.Dashboard.ShowFirstRunImport);
            Assert.False(shell.Dashboard.HasActiveProfile);
            Assert.Empty(shell.Nodes.Profiles);
            Assert.True(shell.ShareImport.OpenCommand.CanExecute(null));
            Assert.Equal(ShellPage.Dashboard, shell.CurrentPage);

            shell.ShareImport.Open();
            Assert.True(shell.ShareImport.IsOpen);
            shell.ShareImport.ShareTextInput = CreateUri(name: "first-shared", host: "share.example.com", port: 8443);
            await shell.ShareImport.ImportTextAsync();

            Assert.False(shell.ShareImport.IsOpen);
            Assert.True(shell.ShareImport.HasSuccess);
            Assert.Equal(string.Empty, shell.ShareImport.ShareTextInput);
            Assert.Equal(ShellPage.Dashboard, shell.CurrentPage);
            Assert.False(shell.Dashboard.ShowFirstRunImport);
            Assert.True(shell.Dashboard.HasActiveProfile);
            Assert.Equal("first-shared", shell.Dashboard.ActiveProfileName);
            Assert.Equal("share.example.com:8443", shell.Dashboard.ActiveProfileEndpoint);
            Assert.Single(shell.Nodes.Profiles);
            Assert.NotNull(shell.Nodes.SelectedProfile);
            Assert.Equal("first-shared", shell.Nodes.SelectedProfile!.Id);
            Assert.Equal("first-shared", shell.Nodes.ActiveId);
            Assert.True(shell.Dashboard.CanExportShare);
            Assert.True(shell.Passwords.Has("first-shared"));
            Assert.Equal(FixtureValue, shell.Passwords.Get("first-shared"));

            string? exported = shell.Dashboard.BuildShareUri();
            Assert.NotNull(exported);
            ShareProfile decoded = ShareUriCodec.Decode(exported!);
            Assert.Equal("first-shared", decoded.Name);
            Assert.Equal("share.example.com", decoded.ServerHost);
            Assert.Equal(8443, decoded.ServerPort);
            Assert.Equal(FixtureValue, decoded.Password);
            Assert.Empty(shell.Logs.FilteredLogs);
            Assert.Empty(session.Logs);
            Assert.DoesNotContain(FixtureValue, shell.Dashboard.ExportShareHint);
            Assert.DoesNotContain(FixtureValue, shell.ShareImport.SuccessText + shell.ShareImport.SuccessDetail);

            await AssertNoFileContainsAsync(Path.Combine(dir.Path, "profiles"), FixtureValue);
        }
        finally
        {
            shell.Dispose();
            dir.Dispose();
        }
    }

    [Fact]
    public async Task Shell_InvalidShareUri_IsLocalized_DoesNotLeakFixtureValue_IntoErrorsOrLogs_OrPersistAnything()
    {
        using var dir = new TempDirectory();
        var catalog = new ClientProfileCatalog(Path.Combine(dir.Path, "profiles"));
        var hooked = new HookedProfileCatalog(new ProfileCatalogService(catalog));
        var loc = TestData.Loc(LocalizationService.ChineseSimplified);
        var session = new FakeSession();
        var proxy = new FakeProxyService();
        var prefs = new InMemoryPreferences();
        var shell = new ShellViewModel(loc, session, hooked, null, proxy, prefs,
            new AppInfo("1.0.0", ".NET 11", "Avalonia", "Test"));
        try
        {
            await shell.InitializeAsync();
            string badPort = CreateUri().Replace("port=443", "port=99999", StringComparison.Ordinal);
            Assert.Contains(FixtureValue, badPort);
            shell.ShareImport.Open();
            shell.ShareImport.ShareTextInput = badPort;
            await shell.ShareImport.ImportTextAsync();

            Assert.True(shell.ShareImport.IsOpen);
            Assert.True(shell.ShareImport.HasError);
            Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.ShareErrorBadEndpoint], shell.ShareImport.ErrorText);
            Assert.DoesNotContain(FixtureValue, shell.ShareImport.ErrorText);
            Assert.DoesNotContain(FixtureValue, shell.ShareImport.ErrorDetail);
            Assert.DoesNotContain(badPort, shell.ShareImport.ErrorDetail);
            Assert.Empty(shell.Logs.FilteredLogs);
            Assert.Empty(session.Logs);
            Assert.Empty(shell.Nodes.Profiles);
            Assert.False(shell.Dashboard.HasActiveProfile);
            Assert.Equal(0, shell.Passwords.Count);
            Assert.False(Directory.Exists(Path.Combine(dir.Path, "profiles"))
                && Directory.EnumerateFiles(Path.Combine(dir.Path, "profiles")).Any());
            Assert.Equal(0, hooked.SaveCalls);
        }
        finally
        {
            shell.Dispose();
            dir.Dispose();
        }
    }

    [Fact]
    public async Task Shell_FirstRun_IsHiddenBeforeInitialization_AndManualSetupOpensEditorWithoutClobbering()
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
            Assert.False(shell.Dashboard.ShowFirstRunImport);
            shell.BeginFirstRunProfileSetup();
            Assert.Equal(ShellPage.Dashboard, shell.CurrentPage);
            Assert.False(shell.Nodes.IsEditorOpen);

            await shell.InitializeAsync();
            Assert.True(shell.Dashboard.ShowFirstRunImport);
            shell.BeginFirstRunProfileSetup();
            Assert.Equal(ShellPage.Nodes, shell.CurrentPage);
            Assert.True(shell.Nodes.IsEditorOpen);
            Assert.True(shell.Nodes.IsEditorNew);
            Assert.Equal(ClientPresets.DefaultProfileName(ClientPreset.Recommended), shell.Nodes.EditorName);

            shell.Nodes.EditorName = "my-manual-profile";
            shell.Navigate(ShellPage.Dashboard);
            shell.BeginFirstRunProfileSetup();
            Assert.Equal("my-manual-profile", shell.Nodes.EditorName);
            Assert.Empty(shell.Nodes.Profiles);
            Assert.False(shell.Dashboard.HasActiveProfile);
            Assert.Equal(0, session.StartCalls);
        }
        finally
        {
            shell.Dispose();
        }
    }

    // ------------------------------------------------------------ duplicate import as copy

    [Fact]
    public async Task ImportAsCopy_DuplicateKeepsBothProfilesPasswordsAndActiveSelection()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "first.example.com", password: FixtureValue);
        await f.Vm.ImportTextAsync();
        Assert.False(f.Vm.IsOpen);
        f.Vm.DismissSuccess();

        string second = CreateUri(host: "second.example.com", port: 8443, password: OtherFixtureValue, obfs: ObfsPrefix.Random);
        f.Vm.Open();
        f.Vm.ShareTextInput = second;
        await f.Vm.ImportTextAsync();

        Assert.True(f.Vm.HasPendingOverwrite);
        Assert.True(f.Vm.ImportAsCopyCommand.CanExecute(null));
        Assert.True(f.Vm.ConfirmOverwriteCommand.CanExecute(null));
        AssertNoFixtureValueInOutcome(f.Vm, OtherFixtureValue);

        await f.Vm.ImportAsCopyAsync();

        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasPendingOverwrite);
        Assert.False(f.Vm.HasError);
        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(f.Loc.Format(LocKeys.ShareSuccessImported, "shared-node (copy)"), f.Vm.SuccessText);
        Assert.Equal(string.Empty, f.Vm.ShareTextInput);
        Assert.Equal(2, f.Hooked.SaveCalls);
        Assert.Equal(new[] { "shared-node", "shared-node-2" }, f.SavedIds);
        Assert.False(f.Vm.ImportAsCopyCommand.CanExecute(null));
        Assert.False(f.Vm.ConfirmOverwriteCommand.CanExecute(null));
        Assert.Equal(2, f.Passwords.Count);
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        Assert.Equal(OtherFixtureValue, f.Passwords.Get("shared-node-2"));

        ClientProfileCatalogSnapshot snapshot = await f.Catalog.LoadAsync();
        Assert.Equal("shared-node", snapshot.ActiveId);
        Assert.Equal(2, snapshot.ValidEntries.Count);
        ClientProfile original = snapshot.ValidEntries.Single(e => e.Id == "shared-node").Profile!;
        ClientProfile copy = snapshot.ValidEntries.Single(e => e.Id == "shared-node-2").Profile!;
        Assert.Equal("shared-node", original.Name);
        Assert.Equal("first.example.com", original.ServerHost);
        Assert.Equal("shared-node (copy)", copy.Name);
        Assert.Equal("second.example.com", copy.ServerHost);
        Assert.Equal(8443, copy.ServerPort);
        Assert.Equal(ObfsPrefix.Random, copy.ObfsPrefix);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, FixtureValue);
        await AssertNoFileContainsAsync(f.ProfilesDirectory, OtherFixtureValue);
        AssertNoFixtureValueInOutcome(f.Vm, OtherFixtureValue);
    }

    [Fact]
    public async Task ImportAsCopy_SkipsTakenSuffixes_AndNamesCopiesClearly()
    {
        using var f = new ImportFixture();
        await f.Catalog.SaveAsync("shared-node", TestData.Profile(name: "shared-node"));
        await f.Catalog.SetActiveIdAsync("shared-node");
        string uri = CreateUri(name: "shared-node", host: "copy.example.com");

        f.Vm.Open();
        f.Vm.ShareTextInput = uri;
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasPendingOverwrite);
        await f.Vm.ImportAsCopyAsync();
        Assert.True(f.Vm.HasSuccess);
        f.Vm.DismissSuccess();

        f.Vm.Open();
        f.Vm.ShareTextInput = uri;
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasPendingOverwrite);
        await f.Vm.ImportAsCopyAsync();

        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(new[] { "shared-node-2", "shared-node-3" }, f.SavedIds);
        Assert.Equal(2, f.Hooked.SaveCalls);
        Assert.Equal(2, f.Passwords.Count);
        ClientProfileCatalogSnapshot snapshot = await f.Catalog.LoadAsync();
        Assert.Equal("shared-node", snapshot.ActiveId);
        Assert.Equal(3, snapshot.ValidEntries.Count);
        Assert.Equal("shared-node", snapshot.ValidEntries.Single(e => e.Id == "shared-node").Profile!.Name);
        Assert.Equal("shared-node (copy)", snapshot.ValidEntries.Single(e => e.Id == "shared-node-2").Profile!.Name);
        Assert.Equal("shared-node (copy 2)", snapshot.ValidEntries.Single(e => e.Id == "shared-node-3").Profile!.Name);
        Assert.Equal(f.Loc.Format(LocKeys.ShareSuccessImported, "shared-node (copy 2)"), f.Vm.SuccessText);
    }

    [Theory]
    [InlineData(2, "shared-node-2")]
    [InlineData(3, "shared-node-3")]
    [InlineData(10000, "shared-node-10000")]
    public void BuildCopyId_AppendsNumberSuffix(int number, string expected)
    {
        string id = ShareImportViewModel.BuildCopyId("shared-node", number);
        Assert.Equal(expected, id);
        Assert.True(ClientProfileCatalog.IsValidId(id));
    }

    [Fact]
    public void BuildCopyIdAndName_RespectCatalogAndProfileLimits()
    {
        Assert.Equal("node-2", ShareImportViewModel.BuildCopyId("node-", 2));
        string longId = ShareImportViewModel.BuildCopyId(new string('a', 40), 2);
        Assert.Equal(new string('a', 38) + "-2", longId);
        string wideId = ShareImportViewModel.BuildCopyId(new string('a', 40), 10000);
        Assert.Equal(ClientProfileCatalog.MaxIdLength, wideId.Length);
        Assert.EndsWith("-10000", wideId);
        Assert.True(ClientProfileCatalog.IsValidId(wideId));

        Assert.Equal("Node (copy)", ShareImportViewModel.BuildCopyName("Node", 2));
        Assert.Equal("Node (copy 2)", ShareImportViewModel.BuildCopyName("Node", 3));
        string longName = ShareImportViewModel.BuildCopyName(new string('a', ClientProfile.MaxNameLength), 2);
        Assert.Equal(ClientProfile.MaxNameLength, longName.Length);
        Assert.Equal(longName.Trim(), longName);
        Assert.EndsWith(" (copy)", longName);
        Assert.Equal(new string('a', 56) + " (copy)", ShareImportViewModel.BuildCopyName(new string('a', 56) + "\U0001F600", 2));
    }

    [Fact]
    public async Task ImportAsCopy_SaveFailureKeepsPendingAndRetrySucceeds_WithoutChangingOriginalOrPassword()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "first.example.com", password: FixtureValue);
        await f.Vm.ImportTextAsync();
        f.Vm.DismissSuccess();

        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "second.example.com", port: 8443, password: OtherFixtureValue);
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasPendingOverwrite);
        f.Hooked.SaveError = new IOException("copy disk full");

        await f.Vm.ImportAsCopyAsync();

        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.HasPendingOverwrite);
        Assert.True(f.Vm.HasError);
        Assert.Equal(f.Loc[LocKeys.ShareErrorSaveFailed], f.Vm.ErrorText);
        Assert.Contains("copy disk full", f.Vm.ErrorDetail);
        Assert.True(f.Vm.ImportAsCopyCommand.CanExecute(null));
        Assert.True(f.Vm.ConfirmOverwriteCommand.CanExecute(null));
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        Assert.False(f.Passwords.Has("shared-node-2"));
        Assert.Equal(new[] { "shared-node" }, f.SavedIds);
        Assert.Equal(2, f.Hooked.SaveCalls);
        Assert.Equal("first.example.com", Assert.Single((await f.Catalog.LoadAsync()).ValidEntries).Profile!.ServerHost);
        AssertNoFixtureValueInOutcome(f.Vm, OtherFixtureValue);

        f.Hooked.SaveError = null;
        await f.Vm.ImportAsCopyAsync();

        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasPendingOverwrite);
        Assert.False(f.Vm.HasError);
        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(f.Loc.Format(LocKeys.ShareSuccessImported, "shared-node (copy)"), f.Vm.SuccessText);
        Assert.Equal(new[] { "shared-node", "shared-node-2" }, f.SavedIds);
        Assert.Equal(3, f.Hooked.SaveCalls);
        Assert.Equal(FixtureValue, f.Passwords.Get("shared-node"));
        Assert.Equal(OtherFixtureValue, f.Passwords.Get("shared-node-2"));
        ClientProfileCatalogSnapshot snapshot = await f.Catalog.LoadAsync();
        Assert.Equal("shared-node", snapshot.ActiveId);
        Assert.Equal("first.example.com", snapshot.ValidEntries.Single(e => e.Id == "shared-node").Profile!.ServerHost);
        Assert.Equal("second.example.com", snapshot.ValidEntries.Single(e => e.Id == "shared-node-2").Profile!.ServerHost);
    }

    [Fact]
    public async Task ImportAsCopy_ExistsFailureKeepsPendingRequestAndCanRetry()
    {
        using var f = new ImportFixture();
        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "first.example.com", password: FixtureValue);
        await f.Vm.ImportTextAsync();
        f.Vm.DismissSuccess();

        f.Vm.Open();
        f.Vm.ShareTextInput = CreateUri(host: "second.example.com", port: 8443, password: OtherFixtureValue);
        await f.Vm.ImportTextAsync();
        Assert.True(f.Vm.HasPendingOverwrite);
        f.Hooked.ExistsError = new IOException("catalog lookup denied");

        await f.Vm.ImportAsCopyAsync();

        Assert.True(f.Vm.IsOpen);
        Assert.True(f.Vm.HasPendingOverwrite);
        Assert.True(f.Vm.HasError);
        Assert.Equal(f.Loc[LocKeys.ShareErrorCheckFailed], f.Vm.ErrorText);
        Assert.Contains("catalog lookup denied", f.Vm.ErrorDetail);
        Assert.True(f.Vm.ImportAsCopyCommand.CanExecute(null));
        Assert.Equal(new[] { "shared-node" }, f.SavedIds);
        Assert.Equal(1, f.Hooked.SaveCalls);
        AssertNoFixtureValueInOutcome(f.Vm, OtherFixtureValue);

        f.Hooked.ExistsError = null;
        await f.Vm.ImportAsCopyAsync();

        Assert.False(f.Vm.IsOpen);
        Assert.False(f.Vm.HasError);
        Assert.True(f.Vm.HasSuccess);
        Assert.Equal(new[] { "shared-node", "shared-node-2" }, f.SavedIds);
        Assert.Equal(OtherFixtureValue, f.Passwords.Get("shared-node-2"));
    }
}

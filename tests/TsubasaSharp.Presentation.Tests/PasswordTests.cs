using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class PasswordTests
{
    private const string SampleText = "unit-test-sample-value-9f3a";

    private static string UniqueEnvName() => "TSUBASA_TEST_PW_" + Guid.NewGuid().ToString("N").ToUpperInvariant();

    private sealed class ProfileFixture : IDisposable
    {
        public ProfileFixture(string language = LocalizationService.ChineseSimplified)
        {
            Dir = new TempDirectory();
            Catalog = new ClientProfileCatalog(Path.Combine(Dir.Path, "profiles"));
            Hooked = new HookedProfileCatalog(new ProfileCatalogService(Catalog));
            Loc = TestData.Loc(language);
            Passwords = new ProfilePasswordStore();
            Vm = new ProfilesViewModel(Hooked, Loc, null, null, Passwords);
        }

        public TempDirectory Dir { get; }
        public ClientProfileCatalog Catalog { get; }
        public HookedProfileCatalog Hooked { get; }
        public LocalizationService Loc { get; }
        public ProfilePasswordStore Passwords { get; }
        public ProfilesViewModel Vm { get; }

        public string ProfilePath(string id) => Path.Combine(Catalog.DirectoryPath, id + ClientProfileCatalog.ProfileFileSuffix);

        public void Dispose()
        {
            Vm.Dispose();
            Dir.Dispose();
        }
    }

    private sealed record DashboardFixture(DashboardViewModel Vm, FakeSession Session, FakeActiveProfile Profiles, ProfilePasswordStore Store, LocalizationService Loc) : IDisposable
    {
        public void Dispose() => Vm.Dispose();
    }

    private static DashboardFixture CreateDashboard(string language = LocalizationService.ChineseSimplified)
    {
        var loc = TestData.Loc(language);
        var session = new FakeSession();
        var profiles = new FakeActiveProfile();
        var store = new ProfilePasswordStore();
        return new DashboardFixture(new DashboardViewModel(session, loc, profiles, store), session, profiles, store, loc);
    }

    private static ClientProfile ActivateWithProfile(DashboardFixture f, string id = "home", string? env = null)
    {
        ClientProfile profile = TestData.Profile(name: "Home", env: env ?? UniqueEnvName());
        f.Store.BindProfiles(new[] { (id, profile) });
        f.Profiles.Set(profile, id);
        return profile;
    }

    private static async Task AssertNoFileContainsAsync(ProfileFixture f, string secret)
    {
        foreach (string file in Directory.EnumerateFiles(f.Catalog.DirectoryPath))
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(file));
    }

    // ---------------------------------------------------------------- store

    [Fact]
    public void Store_SetGetRemove_RaisesChangedWithoutSecretAndValidatesInputs()
    {
        var store = new ProfilePasswordStore();
        var events = new List<EventArgs>();
        store.Changed += (_, e) => events.Add(e);

        Assert.Equal(0, store.Count);
        Assert.False(store.Has(null));
        Assert.False(store.Has("home"));
        Assert.Null(store.Get("home"));
        Assert.Throws<ArgumentException>(() => store.Set("", SampleText));
        Assert.Throws<ArgumentException>(() => store.Set("home", ""));
        Assert.Empty(events);

        store.Set("home", SampleText);
        Assert.Equal(1, store.Count);
        Assert.True(store.Has("home"));
        Assert.Equal(SampleText, store.Get("home"));
        Assert.Single(events);
        Assert.DoesNotContain("P@ss", events[0].ToString() ?? string.Empty);

        store.Set("home", SampleText); // identical value does not raise
        Assert.Single(events);

        store.Set("home", "replacement");
        Assert.Equal(2, events.Count);
        Assert.Equal("replacement", store.Get("home"));

        store.Set("work", "other");
        Assert.Equal(2, store.Count);
        Assert.True(store.Remove("home"));
        Assert.False(store.Remove("home"));
        Assert.False(store.Has("home"));
        Assert.Equal("other", store.Get("work"));
        store.Clear();
        Assert.Equal(0, store.Count);
        Assert.False(store.Has("work"));
    }

    [Fact]
    public async Task Store_BindProfiles_ResolvesExactReferenceAndUniqueNameFallback()
    {
        var store = new ProfilePasswordStore();
        ClientProfile first = TestData.Profile(name: "Home", host: "one.example");
        ClientProfile second = TestData.Profile(name: "Work", host: "two.example");
        store.Set("home", SampleText);
        store.Set("work", "work-secret");
        store.BindProfiles(new[] { ("home", first), ("work", second) });

        Assert.Equal("home", store.FindProfileId(first));
        Assert.Equal("home", store.FindProfileId(first with { ServerPort = 8443 }));
        Assert.Null(store.FindProfileId(null));
        Assert.Equal(SampleText, store.ResolveFor(first));
        Assert.Equal("work-secret", store.ResolveFor(second with { Harq = true }));

        ClientProfile duplicate = first with { Name = "Home" };
        store.BindProfiles(new[] { ("home", first), ("home-copy", duplicate) });
        Assert.Equal("home", store.FindProfileId(first));
        Assert.Null(store.FindProfileId(first with { Name = "Home" }));

        using var dir = new TempDirectory();
        var catalog = new ClientProfileCatalog(Path.Combine(dir.Path, "profiles"));
        await catalog.SaveAsync("solo", TestData.Profile(name: "Solo"));
        ClientProfileCatalogSnapshot snapshot = await catalog.LoadAsync();
        var snapshotStore = new ProfilePasswordStore();
        snapshotStore.Set("solo", "snapshot-secret");
        snapshotStore.BindProfiles(snapshot);
        Assert.Equal("solo", snapshotStore.FindProfileId(snapshot.ValidEntries[0].Profile));
        Assert.Equal("snapshot-secret", snapshotStore.ResolveFor(snapshot.ValidEntries[0].Profile!));
    }

    [Fact]
    public void Store_ResolveFor_PrefersMemoryOverEnvironmentAndFallsBack()
    {
        string envName = UniqueEnvName();
        var profile = TestData.Profile(env: envName);
        var store = new ProfilePasswordStore();
        store.BindProfiles(new[] { ("home", profile) });
        try
        {
            Environment.SetEnvironmentVariable(envName, null);
            Assert.Equal(PasswordSource.None, store.GetPasswordSource("home", profile));
            Assert.Null(store.ResolveFor(profile));
            Assert.False(store.HasAvailablePassword("home", profile));

            Environment.SetEnvironmentVariable(envName, "environment-secret");
            Assert.Equal(PasswordSource.Environment, store.GetPasswordSource("home", profile));
            Assert.Equal("environment-secret", store.ResolveFor(profile));
            Assert.True(store.HasAvailablePassword("home", profile));

            store.Set("home", SampleText);
            Assert.Equal(PasswordSource.InMemory, store.GetPasswordSource("home", profile));
            Assert.Equal(SampleText, store.ResolveFor(profile));

            store.Remove("home");
            Assert.Equal(PasswordSource.Environment, store.GetPasswordSource("home", profile));
            Assert.Equal("environment-secret", store.ResolveFor(profile));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task Store_ResolveForId_ResolvesFreshDuplicateNameActiveProfile()
    {
        string envName = UniqueEnvName();
        Environment.SetEnvironmentVariable(envName, null);
        using var dir = new TempDirectory();
        var catalog = new ClientProfileCatalog(Path.Combine(dir.Path, "profiles"));
        await catalog.SaveAsync("first", TestData.Profile(name: "Shared", host: "first.example", env: envName));
        await catalog.SaveAsync("second", TestData.Profile(name: "Shared", host: "second.example", env: envName));
        await catalog.SetActiveIdAsync("second");
        ClientProfileCatalogSnapshot uiSnapshot = await catalog.LoadAsync();
        var store = new ProfilePasswordStore();
        store.BindProfiles(uiSnapshot);
        store.Set("first", "first-secret");
        store.Set("second", "second-secret");

        ClientProfileActiveState active = await catalog.GetActiveAsync();
        Assert.True(active.IsActive);
        Assert.Equal("second", active.Id);
        Assert.NotNull(active.Profile);
        ClientProfile fresh = active.Profile!;
        Assert.Null(store.FindProfileId(fresh)); // duplicate display names make the legacy lookup ambiguous
        Assert.Equal("second-secret", store.ResolveFor(active.Id, fresh));
        Assert.Equal("first-secret", store.ResolveFor("first", fresh));
        Assert.Equal("second-secret", store.ResolveFor("second", fresh));
        Assert.Null(store.ResolveFor("missing", fresh));
        Assert.True(store.Remove("second"));
        Assert.Null(store.ResolveFor(active.Id, fresh)); // never borrow the other duplicate-name profile's secret
        Assert.Equal("first-secret", store.ResolveFor("first", fresh));
    }

    [Fact]
    public void Store_ResolveForId_EnvironmentFallbackAndNoSameNameBorrowing()
    {
        string envName = UniqueEnvName();
        Environment.SetEnvironmentVariable(envName, null);
        ClientProfile first = TestData.Profile(name: "Shared", host: "first.example", env: envName);
        ClientProfile second = TestData.Profile(name: "Shared", host: "second.example", env: envName);
        var store = new ProfilePasswordStore();
        store.BindProfiles(new[] { ("first", first), ("second", second) });
        store.Set("second", "second-secret");
        ClientProfile fresh = first with { Harq = true };
        try
        {
            Assert.Null(store.FindProfileId(fresh));
            Assert.Null(store.ResolveFor("first", fresh));
            Assert.Null(store.ResolveFor(null, fresh));
            Assert.Equal("second-secret", store.ResolveFor("second", fresh));
            Environment.SetEnvironmentVariable(envName, "environment-secret");
            Assert.Equal("environment-secret", store.ResolveFor("first", fresh));
            Assert.Equal("environment-secret", store.ResolveFor(null, fresh));
            Assert.Equal("environment-secret", store.ResolveFor(string.Empty, fresh));
            Assert.Equal("second-secret", store.ResolveFor("second", fresh));
            store.Set("first", SampleText);
            Assert.Equal(SampleText, store.ResolveFor("first", fresh));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    // ------------------------------------------------------------ dashboard

    [Fact]
    public async Task Dashboard_StartWithoutPassword_OpensPromptAndNeverCallsController()
    {
        using DashboardFixture f = CreateDashboard();
        ClientProfile profile = ActivateWithProfile(f);

        Assert.False(f.Vm.IsPasswordPromptOpen);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordStatusMissing], f.Vm.PasswordStatusText);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordActionSet], f.Vm.PasswordActionLabel);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSave], f.Vm.PasswordSubmitLabel);

        await f.Vm.StartAsync();

        Assert.Equal(0, f.Session.StartCalls);
        Assert.True(f.Vm.IsPasswordPromptOpen);
        Assert.True(f.Vm.HasPasswordPromptMessage);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordRequired], f.Vm.PasswordPromptMessage);
        Assert.False(f.Vm.HasPasswordError);
        Assert.Equal(string.Empty, f.Vm.PasswordErrorText);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSaveAndStart], f.Vm.PasswordSubmitLabel);
        Assert.Equal(string.Empty, f.Vm.PasswordInput);
        Assert.False(f.Vm.IsBusy);
        Assert.False(f.Vm.HasActionError);
        Assert.True(f.Vm.SubmitPasswordCommand.CanExecute(null));
        Assert.True(f.Vm.StartCommand.CanExecute(null));
        Assert.Equal(0, f.Store.Count);
    }

    [Fact]
    public async Task Dashboard_SubmitEmptyPassword_ShowsLocalizedErrorAndKeepsPrompt()
    {
        using DashboardFixture f = CreateDashboard();
        ActivateWithProfile(f);
        await f.Vm.StartAsync();

        await f.Vm.SubmitPasswordAsync();
        Assert.True(f.Vm.HasPasswordError);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordEmpty], f.Vm.PasswordErrorText);
        Assert.True(f.Vm.IsPasswordPromptOpen);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSaveAndStart], f.Vm.PasswordSubmitLabel);
        Assert.Equal(0, f.Session.StartCalls);
        Assert.Equal(0, f.Store.Count);

        f.Vm.PasswordInput = SampleText;
        await f.Vm.SubmitPasswordAsync();
        Assert.False(f.Vm.HasPasswordError);
        Assert.False(f.Vm.IsPasswordPromptOpen);
    }

    [Fact]
    public async Task Dashboard_SubmitPassword_StoresInMemoryClearsInputAndStarts()
    {
        using DashboardFixture f = CreateDashboard();
        ClientProfile profile = ActivateWithProfile(f);
        await f.Vm.StartAsync();
        f.Vm.PasswordInput = SampleText;

        await f.Vm.SubmitPasswordAsync();

        Assert.Equal(SampleText, f.Store.Get("home"));
        Assert.Equal(1, f.Session.StartCalls);
        Assert.Same(profile, f.Session.LastStartProfile);
        Assert.Equal(SampleText, f.Store.ResolveFor(f.Session.LastStartProfile!));
        Assert.False(f.Vm.IsPasswordPromptOpen);
        Assert.Equal(string.Empty, f.Vm.PasswordInput);
        Assert.False(f.Vm.HasPasswordPromptMessage);
        Assert.False(f.Vm.HasPasswordError);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSave], f.Vm.PasswordSubmitLabel);
        Assert.False(f.Vm.IsConnected);
        Assert.True(f.Vm.IsEngineReady);
        Assert.False(f.Vm.IsBusy);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordStatusSet], f.Vm.PasswordStatusText);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordActionChange], f.Vm.PasswordActionLabel);
        Assert.True(f.Vm.StopCommand.CanExecute(null));
    }

    [Fact]
    public async Task Dashboard_StoredPassword_StartsDirectlyWithoutPrompt()
    {
        using DashboardFixture f = CreateDashboard();
        ActivateWithProfile(f);
        f.Store.Set("home", SampleText);

        Assert.Equal(f.Loc[LocKeys.DashboardPasswordStatusSet], f.Vm.PasswordStatusText);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordActionChange], f.Vm.PasswordActionLabel);
        await f.Vm.StartAsync();

        Assert.False(f.Vm.IsPasswordPromptOpen);
        Assert.Equal(1, f.Session.StartCalls);
        Assert.Equal(SampleText, f.Store.ResolveFor(f.Session.LastStartProfile!));
        Assert.False(f.Vm.IsConnected);
        Assert.True(f.Vm.IsEngineReady);
    }

    [Fact]
    public async Task Dashboard_EnvironmentPassword_StartsWithoutPromptAndMemoryOverrides()
    {
        string envName = UniqueEnvName();
        Environment.SetEnvironmentVariable(envName, "environment-secret");
        try
        {
            using DashboardFixture f = CreateDashboard();
            ClientProfile profile = ActivateWithProfile(f, env: envName);
            Assert.Equal(f.Loc[LocKeys.DashboardPasswordStatusEnvironment], f.Vm.PasswordStatusText);
            Assert.Equal(f.Loc[LocKeys.DashboardPasswordActionSet], f.Vm.PasswordActionLabel);

            await f.Vm.StartAsync();
            Assert.False(f.Vm.IsPasswordPromptOpen);
            Assert.Equal(1, f.Session.StartCalls);
            Assert.Equal("environment-secret", f.Store.ResolveFor(profile));

            f.Vm.OpenPasswordPrompt();
            Assert.True(f.Vm.IsPasswordPromptOpen);
            Assert.False(f.Vm.HasPasswordPromptMessage);
            Assert.Equal(f.Loc[LocKeys.DashboardPasswordSave], f.Vm.PasswordSubmitLabel);
            f.Vm.PasswordInput = SampleText;
            await f.Vm.SubmitPasswordAsync();
            Assert.Equal(SampleText, f.Store.Get("home"));
            Assert.Equal(SampleText, f.Store.ResolveFor(profile));
            Assert.Equal(f.Loc[LocKeys.DashboardPasswordStatusSet], f.Vm.PasswordStatusText);
            Assert.Equal(f.Loc[LocKeys.DashboardPasswordActionChange], f.Vm.PasswordActionLabel);
            Assert.Equal(1, f.Session.StartCalls); // changing the password does not relaunch
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task Dashboard_OpenChangeAndCancelPrompt_DoesNotStartOrSubmitAccidentally()
    {
        using DashboardFixture f = CreateDashboard();
        ActivateWithProfile(f);
        f.Store.Set("home", "old-secret");

        f.Vm.OpenPasswordPrompt();
        Assert.True(f.Vm.IsPasswordPromptOpen);
        Assert.False(f.Vm.HasPasswordPromptMessage);
        Assert.Equal(string.Empty, f.Vm.PasswordInput);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSave], f.Vm.PasswordSubmitLabel);

        f.Vm.PasswordInput = SampleText;
        await f.Vm.SubmitPasswordAsync();
        Assert.Equal(SampleText, f.Store.Get("home"));
        Assert.Equal(0, f.Session.StartCalls);
        Assert.False(f.Vm.IsPasswordPromptOpen);
        Assert.Equal(string.Empty, f.Vm.PasswordInput);

        f.Vm.OpenPasswordPrompt();
        f.Vm.PasswordInput = "abandoned";
        f.Vm.CancelPasswordPrompt();
        Assert.False(f.Vm.IsPasswordPromptOpen);
        Assert.Equal(string.Empty, f.Vm.PasswordInput);
        Assert.False(f.Vm.HasPasswordPromptMessage);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSave], f.Vm.PasswordSubmitLabel);
        Assert.Equal(SampleText, f.Store.Get("home"));
        Assert.Equal(0, f.Session.StartCalls);
        f.Vm.CancelPasswordPrompt(); // idempotent
        Assert.False(f.Vm.IsPasswordPromptOpen);
    }

    [Fact]
    public async Task Dashboard_ChangingActiveProfile_ClosesOpenPrompt()
    {
        using DashboardFixture f = CreateDashboard();
        ActivateWithProfile(f);
        await f.Vm.StartAsync();
        Assert.True(f.Vm.IsPasswordPromptOpen);
        f.Vm.PasswordInput = "draft";

        f.Profiles.Set(null);
        Assert.False(f.Vm.HasActiveProfile);
        Assert.False(f.Vm.IsPasswordPromptOpen);
        Assert.Equal(string.Empty, f.Vm.PasswordInput);
        Assert.False(f.Vm.HasPasswordPromptMessage);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSave], f.Vm.PasswordSubmitLabel);
        Assert.Equal(0, f.Session.StartCalls);
        Assert.Equal(0, f.Store.Count);

        ClientProfile other = TestData.Profile(name: "Other", env: UniqueEnvName());
        f.Store.BindProfiles(new[] { ("other", other) });
        f.Profiles.Set(other, "other");
        await f.Vm.StartAsync();
        Assert.True(f.Vm.IsPasswordPromptOpen);
        Assert.True(f.Vm.HasPasswordPromptMessage);
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordSaveAndStart], f.Vm.PasswordSubmitLabel);
        Assert.Equal(0, f.Session.StartCalls);
    }

    [Fact]
    public async Task Dashboard_PasswordLabels_FollowRuntimeLanguageSwitch()
    {
        using DashboardFixture f = CreateDashboard();
        ActivateWithProfile(f);
        await f.Vm.StartAsync();
        Assert.Equal(f.Loc[LocKeys.DashboardPasswordRequired], f.Vm.PasswordPromptMessage);

        f.Loc.SetLanguage(LocalizationService.English);

        Assert.Equal("Not set", f.Vm.PasswordStatusText);
        Assert.Equal("Set password", f.Vm.PasswordActionLabel);
        Assert.Equal("Save and start", f.Vm.PasswordSubmitLabel);
        Assert.Equal("Starting this profile requires a password. Enter it now; it stays in memory for this run only.", f.Vm.PasswordPromptMessage);
        Assert.Equal("The password is never written to profiles, settings, or logs.", f.Vm.PasswordHint);

        f.Vm.PasswordInput = SampleText;
        await f.Vm.SubmitPasswordAsync();
        Assert.Equal("Set for this run", f.Vm.PasswordStatusText);
        Assert.Equal("Change password", f.Vm.PasswordActionLabel);
    }

    // -------------------------------------------------------------- profiles

    [Fact]
    public async Task Profiles_CreateWithPassword_KeepsSecretOnlyInMemoryAndNeverOnDisk()
    {
        using var f = new ProfileFixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        Assert.False(f.Vm.EditorHasStoredPassword);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPasswordHint], f.Vm.EditorPasswordHint);
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
        Assert.Equal("TSUBASA_PASSWORD", f.Vm.EditorPasswordEnv);

        f.Vm.EditorName = "Home";
        f.Vm.EditorServerHost = "node.example";
        f.Vm.EditorServerPort = "8443";
        f.Vm.EditorPassword = SampleText;
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
        ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
        Assert.Equal("home", item.Id);
        Assert.Equal("TSUBASA_PASSWORD", item.Profile.PasswordEnvironmentVariable);
        Assert.Equal("TSUBASA_PASSWORD", item.PasswordEnvironmentVariable);
        Assert.Equal(SampleText, f.Passwords.Get("home"));
        Assert.Equal(SampleText, f.Passwords.ResolveFor(item.Profile));
        Assert.Equal("home", f.Vm.ActiveId);
        Assert.Equal(item.Profile, f.Vm.ActiveProfile);
        Assert.Equal(SampleText, f.Passwords.ResolveFor(f.Vm.ActiveProfile!));
        Assert.Equal(f.Loc[LocKeys.NodesPasswordStatusSet], item.PasswordStatusText);

        string fileText = await File.ReadAllTextAsync(f.ProfilePath("home"));
        Assert.DoesNotContain(SampleText, fileText);
        Assert.Contains("TSUBASA_PASSWORD", fileText);
        await AssertNoFileContainsAsync(f, SampleText);
    }

    [Fact]
    public async Task Profiles_NewProfileWithBlankPassword_SavesWithoutInMemorySecret()
    {
        using var f = new ProfileFixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        string envName = UniqueEnvName();
        f.Vm.EditorPasswordEnv = envName;
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
        await f.Vm.SaveEditorAsync();

        ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
        Assert.Equal(0, f.Passwords.Count);
        Assert.Equal(envName, item.Profile.PasswordEnvironmentVariable);
        Assert.Equal(f.Loc[LocKeys.NodesPasswordStatusMissing], item.PasswordStatusText);
        Assert.False(f.Passwords.HasAvailablePassword(item.Id, item.Profile));
        Assert.DoesNotContain(SampleText, await File.ReadAllTextAsync(f.ProfilePath(item.Id)));
    }

    [Fact]
    public async Task Profiles_EditWithBlankPassword_KeepsStoredPasswordAndShowsKeepHint()
    {
        using var f = new ProfileFixture();
        string envName = UniqueEnvName();
        ClientProfile profile = TestData.Profile(name: "Home", env: envName);
        await f.Catalog.SaveAsync("home", profile);
        f.Passwords.Set("home", SampleText);
        await f.Vm.LoadAsync();
        ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
        Assert.Equal(f.Loc[LocKeys.NodesPasswordStatusSet], item.PasswordStatusText);

        f.Vm.BeginEditSelected();
        Assert.True(f.Vm.EditorHasStoredPassword);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPasswordKeepHint], f.Vm.EditorPasswordHint);
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
        f.Vm.EditorName = "Home 2";
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
        Assert.Equal(SampleText, f.Passwords.Get("home"));
        Assert.Equal("Home 2", Assert.Single(f.Vm.Profiles).Profile.Name);
        await AssertNoFileContainsAsync(f, SampleText);

        f.Vm.BeginEditSelected();
        Assert.True(f.Vm.EditorHasStoredPassword);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPasswordKeepHint], f.Vm.EditorPasswordHint);
    }

    [Fact]
    public async Task Profiles_EditWithNewPassword_ReplacesInMemoryValue()
    {
        using var f = new ProfileFixture();
        string envName = UniqueEnvName();
        await f.Catalog.SaveAsync("home", TestData.Profile(name: "Home", env: envName));
        f.Passwords.Set("home", "old-secret");
        await f.Vm.LoadAsync();
        f.Vm.BeginEditSelected();
        f.Vm.EditorPassword = SampleText;
        await f.Vm.SaveEditorAsync();

        Assert.Equal(SampleText, f.Passwords.Get("home"));
        Assert.NotEqual("old-secret", f.Passwords.Get("home"));
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
        Assert.Equal(SampleText, f.Passwords.ResolveFor(Assert.Single(f.Vm.Profiles).Profile));
        await AssertNoFileContainsAsync(f, SampleText);
        await AssertNoFileContainsAsync(f, "old-secret");
    }

    [Fact]
    public async Task Profiles_CancelEditor_ClearsTypedPassword()
    {
        using var f = new ProfileFixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorPassword = SampleText;
        f.Vm.CancelEditor();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
        Assert.Equal(0, f.Passwords.Count);

        f.Vm.BeginCreate();
        Assert.Equal(string.Empty, f.Vm.EditorPassword);
    }

    [Fact]
    public async Task Profiles_DeleteProfile_RemovesInMemoryPassword()
    {
        using var f = new ProfileFixture();
        await f.Catalog.SaveAsync("home", TestData.Profile(name: "Home", env: UniqueEnvName()));
        f.Passwords.Set("home", SampleText);
        await f.Vm.LoadAsync();
        f.Vm.RequestDeleteSelected();
        await f.Vm.ConfirmDeleteAsync();

        Assert.Empty(f.Vm.Profiles);
        Assert.False(f.Passwords.Has("home"));
        Assert.Equal(0, f.Passwords.Count);
    }

    [Fact]
    public async Task Profiles_PasswordStatus_ShowsEnvironmentSourceAndFollowsLanguage()
    {
        string envName = UniqueEnvName();
        Environment.SetEnvironmentVariable(envName, "env-secret");
        try
        {
            using var f = new ProfileFixture();
            await f.Catalog.SaveAsync("home", TestData.Profile(name: "Home", env: envName));
            await f.Vm.LoadAsync();
            ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
            Assert.Equal(f.Loc[LocKeys.NodesPasswordStatusEnvironment], item.PasswordStatusText);
            f.Loc.SetLanguage(LocalizationService.English);
            Assert.Equal("Set (environment)", item.PasswordStatusText);
            f.Vm.BeginEditSelected();
            Assert.False(f.Vm.EditorHasStoredPassword);
            Assert.Equal("The password stays in memory for this run only. It is never written to disk or logs.", f.Vm.EditorPasswordHint);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Fact]
    public async Task Profiles_ExternalPasswordChanges_RefreshStatusAndEditorHints()
    {
        using var f = new ProfileFixture();
        await f.Catalog.SaveAsync("home", TestData.Profile(name: "Home", env: UniqueEnvName()));
        await f.Vm.LoadAsync();
        ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
        Assert.Equal(f.Loc[LocKeys.NodesPasswordStatusMissing], item.PasswordStatusText);
        f.Vm.BeginEditSelected();
        Assert.False(f.Vm.EditorHasStoredPassword);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPasswordHint], f.Vm.EditorPasswordHint);
        var changed = new List<string?>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        f.Passwords.Set("home", SampleText);

        Assert.Contains(nameof(ProfileItemViewModel.PasswordStatusText), changed);
        Assert.Equal(f.Loc[LocKeys.NodesPasswordStatusSet], item.PasswordStatusText);
        Assert.True(f.Vm.EditorHasStoredPassword);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPasswordKeepHint], f.Vm.EditorPasswordHint);

        f.Passwords.Remove("home");
        Assert.Equal(f.Loc[LocKeys.NodesPasswordStatusMissing], item.PasswordStatusText);
        Assert.False(f.Vm.EditorHasStoredPassword);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPasswordHint], f.Vm.EditorPasswordHint);
    }

    // ---------------------------------------------------------------- shell

    [Fact]
    public async Task Shell_SharesOnePasswordStoreBetweenProfilesDashboardAndControllerSeam()
    {
        using var dir = new TempDirectory();
        var catalog = new ClientProfileCatalog(Path.Combine(dir.Path, "profiles"));
        var hooked = new HookedProfileCatalog(new ProfileCatalogService(catalog));
        var loc = TestData.Loc();
        var session = new FakeSession();
        var store = new ProfilePasswordStore();
        using var shell = new ShellViewModel(loc, session, hooked, null, null, new InMemoryPreferences(), new AppInfo("1.0.0", ".NET 11", "Avalonia", "Test"), null, store);

        Assert.Same(store, shell.Passwords);
        await shell.InitializeAsync();
        shell.Nodes.BeginCreate();
        shell.Nodes.EditorName = "Shell Node";
        shell.Nodes.EditorPassword = SampleText;
        await shell.Nodes.SaveEditorAsync();

        Assert.True(shell.Dashboard.HasActiveProfile);
        Assert.Equal(SampleText, store.Get(shell.Nodes.ActiveId));
        await shell.Dashboard.StartAsync();
        Assert.False(shell.Dashboard.IsPasswordPromptOpen);
        Assert.Equal(1, session.StartCalls);
        Assert.Equal(SampleText, store.ResolveFor(session.LastStartProfile!));
        Assert.Equal(loc[LocKeys.DashboardPasswordStatusSet], shell.Dashboard.PasswordStatusText);
    }
}

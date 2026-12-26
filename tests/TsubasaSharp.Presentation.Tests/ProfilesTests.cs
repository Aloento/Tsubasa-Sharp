using System.Net.Sockets;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ProfilesTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture(
            NodeLatencyProbe? probe = null,
            TimeSpan? latencyTimeout = null,
            string language = LocalizationService.ChineseSimplified,
            ProfilePasswordStore? passwords = null,
            Action<string>? profileSecretRemoved = null)
        {
            Dir = new TempDirectory();
            Catalog = new ClientProfileCatalog(Path.Combine(Dir.Path, "profiles"));
            Hooked = new HookedProfileCatalog(new ProfileCatalogService(Catalog));
            Loc = new LocalizationService();
            Loc.SetLanguage(language);
            Vm = new ProfilesViewModel(Hooked, Loc, probe, latencyTimeout, passwords, profileSecretRemoved);
        }

        public TempDirectory Dir { get; }
        public ClientProfileCatalog Catalog { get; }
        public HookedProfileCatalog Hooked { get; }
        public LocalizationService Loc { get; }
        public ProfilesViewModel Vm { get; }

        public void Dispose()
        {
            Vm.Dispose();
            Dir.Dispose();
        }
    }

    private static async Task SeedAsync(Fixture f, params (string Id, ClientProfile Profile)[] items)
    {
        foreach ((string id, ClientProfile profile) in items)
            await f.Catalog.SaveAsync(id, profile);
    }

    [Fact]
    public async Task Load_EmptyCatalog_ShowsLocalizedEmptyState()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();

        Assert.Empty(f.Vm.Profiles);
        Assert.Empty(f.Vm.InvalidProfiles);
        Assert.False(f.Vm.HasProfiles);
        Assert.True(f.Vm.ShowEmptyState);
        Assert.False(f.Vm.HasSelectedProfile);
        Assert.False(f.Vm.HasInvalidProfiles);
        Assert.False(f.Vm.IsLoading);
        Assert.False(f.Vm.IsBusy);
        Assert.False(f.Vm.HasLoadError);
        Assert.False(f.Vm.HasActivePointerError);
        Assert.Null(f.Vm.ActiveProfile);
        Assert.Null(f.Vm.ActiveId);
        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasPendingDelete);
        Assert.False(f.Vm.HasActiveError);
        Assert.False(f.Vm.HasDeleteError);
        Assert.Equal(f.Catalog.DirectoryPath, f.Vm.CatalogDirectory);
    }

    [Fact]
    public async Task Load_MultiProfile_ShowsSortedProfilesWithDetailsAndActiveSelection()
    {
        using var f = new Fixture();
        await SeedAsync(f,
            ("zulu", TestData.Profile(name: "Zulu")),
            ("alpha", TestData.Profile(name: "Alpha", host: "node.example", port: 8443, generation: 12, repairs: 4, harq: true, reorder: true, obfs: ObfsPrefix.Tls)));
        await f.Catalog.SetActiveIdAsync("alpha");

        await f.Vm.LoadAsync();

        Assert.Equal(2, f.Vm.Profiles.Count);
        Assert.True(f.Vm.HasProfiles);
        Assert.False(f.Vm.ShowEmptyState);
        ProfileItemViewModel alpha = f.Vm.Profiles[0];
        ProfileItemViewModel zulu = f.Vm.Profiles[1];
        Assert.Equal("alpha", alpha.Id);
        Assert.Equal("zulu", zulu.Id);
        Assert.True(alpha.IsActive);
        Assert.False(zulu.IsActive);
        Assert.Equal("Alpha", f.Vm.ActiveProfile!.Name);
        Assert.Equal("alpha", f.Vm.ActiveId);
        Assert.Same(alpha, f.Vm.SelectedProfile);
        Assert.True(f.Vm.HasSelectedProfile);
        Assert.Equal("node.example:8443", alpha.Endpoint);
        Assert.Equal(DisplayText.ProfileSummary(f.Loc, alpha.Profile), alpha.Summary);
        Assert.True(alpha.Profile.FecGeneration == 12 && alpha.Profile.FecRepairs == 4 && alpha.Profile.Harq && alpha.Profile.Reorder && alpha.Profile.ObfsPrefix == ObfsPrefix.Tls);
        Assert.Equal("TSUBASA_PASSWORD", alpha.PasswordEnvironmentVariable);
        Assert.Equal(f.Loc[LocKeys.NodesActiveBadge], alpha.ActiveBadge);
        Assert.Equal(f.Loc[LocKeys.NodesLatencyNotTested], alpha.LatencyText);
        Assert.False(f.Vm.HasInvalidProfiles);
        Assert.False(f.Vm.HasActivePointerError);
        Assert.False(f.Vm.HasLoadError);
        Assert.Equal(f.Loc[LocKeys.NodesProbe], f.Vm.ProbeLabel);
        Assert.False(f.Vm.IsProbeAvailable);
        Assert.False(f.Vm.ProbeSelectedCommand.CanExecute(null));
    }

    [Fact]
    public async Task SetActive_PersistsChoiceAndUpdatesActiveProfileWithoutTouchingTheSession()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("alpha", TestData.Profile(name: "Alpha")), ("zulu", TestData.Profile(name: "Zulu")));
        await f.Vm.LoadAsync();
        int activeEvents = 0;
        f.Vm.ActiveProfileChanged += (_, _) => activeEvents++;
        ProfileItemViewModel zulu = f.Vm.Profiles.Single(p => p.Id == "zulu");

        f.Vm.SelectedProfile = zulu;
        await f.Vm.SetActiveAsync(zulu);

        Assert.Equal("zulu", await f.Catalog.GetActiveIdAsync());
        Assert.Equal("zulu", f.Vm.ActiveId);
        Assert.Equal("Zulu", f.Vm.ActiveProfile!.Name);
        Assert.True(activeEvents > 0);
        Assert.Equal(1, f.Vm.Profiles.Count(p => p.IsActive));
        Assert.True(f.Vm.Profiles.Single(p => p.Id == "zulu").IsActive);
        Assert.False(f.Vm.Profiles.Single(p => p.Id == "alpha").IsActive);
        Assert.Equal("zulu", f.Vm.SelectedProfile!.Id);
        Assert.False(f.Vm.HasActiveError);
        Assert.False(f.Vm.IsSaving);
        Assert.False(f.Vm.IsBusy);
        Assert.Equal(0, f.Hooked.SaveCalls);
    }

    [Fact]
    public async Task SetActive_Failure_IsLocalizedAndLeavesPointerUnchanged()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("alpha", TestData.Profile(name: "Alpha")), ("zulu", TestData.Profile(name: "Zulu")));
        await f.Catalog.SetActiveIdAsync("alpha");
        await f.Vm.LoadAsync();
        ProfileItemViewModel zulu = f.Vm.Profiles.Single(p => p.Id == "zulu");
        f.Hooked.SetActiveError = new IOException("pointer is read-only");

        f.Vm.SelectedProfile = zulu;
        await f.Vm.SetActiveAsync(zulu);

        Assert.True(f.Vm.HasActiveError);
        Assert.Equal(f.Loc[LocKeys.NodesSetActiveError], f.Vm.ActiveErrorText);
        Assert.Equal("pointer is read-only", f.Vm.ActiveErrorDetail);
        Assert.True(f.Vm.HasActiveErrorDetail);
        Assert.Equal("alpha", f.Vm.ActiveId);
        Assert.Equal("Alpha", f.Vm.ActiveProfile!.Name);
        Assert.False(f.Vm.IsSaving);
        Assert.Equal("alpha", await f.Catalog.GetActiveIdAsync());

        f.Hooked.SetActiveError = null;
        await f.Vm.SetActiveAsync(zulu);
        Assert.False(f.Vm.HasActiveError);
        Assert.Equal("zulu", f.Vm.ActiveId);
        Assert.Equal("Zulu", f.Vm.ActiveProfile!.Name);
    }

    [Fact]
    public async Task Create_ValidProfile_IsSavedAutoActivatedAndSelected()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();

        f.Vm.BeginCreate();

        Assert.True(f.Vm.IsEditorOpen);
        Assert.True(f.Vm.IsEditorNew);
        Assert.False(f.Vm.IsEditorIdReadOnly);
        Assert.Equal(f.Loc[LocKeys.NodesEditorNewTitle], f.Vm.EditorTitle);
        Assert.Equal(string.Empty, f.Vm.EditorId);
        ClientProfile defaults = ClientPresets.Create(ClientPreset.Recommended, "127.0.0.1", 443);
        Assert.Equal("recommended-v1", defaults.Name);
        Assert.Equal(defaults.Name, f.Vm.EditorName);
        Assert.Equal(defaults.ServerHost, f.Vm.EditorServerHost);
        Assert.Equal("443", f.Vm.EditorServerPort);
        Assert.Equal(defaults.PasswordEnvironmentVariable, f.Vm.EditorPasswordEnv);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.False(f.Vm.EditorHarq);
        Assert.False(f.Vm.EditorReorder);
        Assert.Equal(ObfsPrefix.Tls, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
        Assert.True(f.Vm.SaveEditorCommand.CanExecute(null));

        f.Vm.EditorId = "work";
        f.Vm.EditorName = "Work node";
        f.Vm.EditorServerHost = "node.example";
        f.Vm.EditorServerPort = "8443";
        f.Vm.EditorPasswordEnv = "WORK_PASSWORD";
        f.Vm.EditorFecGeneration = "12";
        f.Vm.EditorFecRepairs = "4";
        f.Vm.EditorHarq = true;
        f.Vm.EditorReorder = true;
        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Tls);
        f.Vm.SelectedCarrier = f.Vm.CarrierOptions.Single(o => o.Value == CarrierSelectionMode.FakeTcp);

        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasEditorGeneralError);
        Assert.False(f.Vm.IsSaving);
        ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
        Assert.Equal("work", item.Id);
        Assert.Equal("Work node", item.Name);
        Assert.Equal("node.example:8443", item.Endpoint);
        Assert.Same(item, f.Vm.SelectedProfile);
        Assert.True(item.IsActive);
        Assert.Equal("work", f.Vm.ActiveId);
        Assert.Equal("work", await f.Catalog.GetActiveIdAsync());
        ClientProfile saved = await f.Catalog.ReadAsync("work");
        Assert.Equal(defaults with { Name = "Work node", ServerHost = "node.example", ServerPort = 8443, PasswordEnvironmentVariable = "WORK_PASSWORD", FecGeneration = 12, FecRepairs = 4, Harq = true, Reorder = true, ObfsPrefix = ObfsPrefix.Tls, Carrier = CarrierSelectionMode.FakeTcp }, saved);
        Assert.Equal(8, ClientProfile.DefaultLossy.FecRepairs);
    }

    [Fact]
    public async Task Create_BlankIdSlugifiesName()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorName = "My Work Node";
        f.Vm.EditorId = "   ";

        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
        Assert.Equal("my-work-node", item.Id);
        Assert.Equal("My Work Node", item.Name);
        Assert.Equal("my-work-node", await f.Catalog.GetActiveIdAsync());
    }

    [Theory]
    [InlineData("My Work Node", "my-work-node")]
    [InlineData("Hello!! World", "hello-world")]
    [InlineData("", "profile")]
    [InlineData("!!!", "profile")]
    [InlineData("  Trim Me  ", "trim-me")]
    [InlineData("UPPER", "upper")]
    public void Slugify_ProducesValidCatalogIds(string input, string expected)
    {
        string slug = ProfilesViewModel.Slugify(input);
        Assert.Equal(expected, slug);
        Assert.True(ClientProfileCatalog.IsValidId(slug));
    }

    [Fact]
    public void Slugify_LongOrNullNamesStayBoundedAndValid()
    {
        string longSlug = ProfilesViewModel.Slugify(new string('A', 200));
        Assert.True(longSlug.Length <= ClientProfileCatalog.MaxIdLength);
        Assert.True(ClientProfileCatalog.IsValidId(longSlug));
        Assert.Equal("profile", ProfilesViewModel.Slugify(null));
    }

    [Fact]
    public async Task Create_InvalidFields_ShowLocalizedFieldErrorsAndDoNotSave()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorId = "Bad ID";
        f.Vm.EditorName = "";
        f.Vm.EditorServerHost = "bad host";
        f.Vm.EditorServerPort = "0";
        f.Vm.EditorPasswordEnv = "lower_case";
        f.Vm.EditorFecGeneration = "257";
        f.Vm.EditorFecRepairs = "257";

        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.HasIdError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorId], f.Vm.IdErrorText);
        Assert.True(f.Vm.HasNameError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorName], f.Vm.NameErrorText);
        Assert.True(f.Vm.HasServerHostError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorServerHost], f.Vm.ServerHostErrorText);
        Assert.True(f.Vm.HasServerPortError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorServerPort], f.Vm.ServerPortErrorText);
        Assert.True(f.Vm.HasPasswordEnvError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorPasswordEnv], f.Vm.PasswordEnvErrorText);
        Assert.True(f.Vm.HasFecGenerationError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorFecGeneration], f.Vm.FecGenerationErrorText);
        Assert.True(f.Vm.HasFecRepairsError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorFecRepairs], f.Vm.FecRepairsErrorText);
        Assert.True(f.Vm.IsEditorOpen);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Empty(f.Vm.Profiles);
        Assert.False(f.Vm.IsSaving);

        f.Vm.CancelEditor();
        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasIdError);
        Assert.False(f.Vm.HasNameError);
        Assert.False(f.Vm.HasFecRepairsError);
    }

    [Fact]
    public async Task Create_HarqWithoutRepairs_IsRejectedWithSpecificMessage()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorId = "harq";
        f.Vm.EditorFecRepairs = "0";
        f.Vm.EditorHarq = true;

        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.HasFecRepairsError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorHarqNeedsRepairs], f.Vm.FecRepairsErrorText);
        Assert.True(f.Vm.IsEditorOpen);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Empty(f.Vm.Profiles);
    }

    [Fact]
    public async Task Create_DuplicateId_IsRejectedWithoutOverwriting()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Original")));
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorId = "work";
        f.Vm.EditorName = "Impostor";

        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.HasIdError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorIdExists], f.Vm.IdErrorText);
        Assert.True(f.Vm.IsEditorOpen);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Single(f.Vm.Profiles);
        Assert.Equal("Original", (await f.Catalog.ReadAsync("work")).Name);
    }

    [Fact]
    public async Task Edit_LoadsFieldsPreservesIdAndSavesChanges()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Work", host: "old.example", port: 8443, carrier: CarrierSelectionMode.FakeTcp)));
        await f.Catalog.SetActiveIdAsync("work");
        await f.Vm.LoadAsync();

        f.Vm.BeginEditSelected();

        Assert.True(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.IsEditorNew);
        Assert.True(f.Vm.IsEditorIdReadOnly);
        Assert.Equal(f.Loc[LocKeys.NodesEditorEditTitle], f.Vm.EditorTitle);
        Assert.Equal("work", f.Vm.EditorId);
        Assert.Equal("Work", f.Vm.EditorName);
        Assert.Equal("old.example", f.Vm.EditorServerHost);
        Assert.Equal("8443", f.Vm.EditorServerPort);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("8", f.Vm.EditorFecRepairs);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.FakeTcp, f.Vm.SelectedCarrier.Value);

        f.Vm.EditorName = "Renamed";
        f.Vm.EditorId = "ignored-change";
        f.Vm.EditorServerPort = "9443";
        f.Vm.EditorFecRepairs = "6";
        f.Vm.EditorHarq = true;
        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Random);
        f.Vm.SelectedCarrier = f.Vm.CarrierOptions.Single(o => o.Value == CarrierSelectionMode.Udp);
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasEditorGeneralError);
        ClientProfile saved = await f.Catalog.ReadAsync("work");
        Assert.Equal("Renamed", saved.Name);
        Assert.Equal(9443, saved.ServerPort);
        Assert.Equal(6, saved.FecRepairs);
        Assert.True(saved.Harq);
        Assert.Equal(ObfsPrefix.Random, saved.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Udp, saved.Carrier);
        Assert.Equal("work", f.Vm.SelectedProfile!.Id);
        Assert.Equal("Renamed", f.Vm.SelectedProfile.Name);
        Assert.Equal("work", f.Vm.ActiveId);
        Assert.Equal("work", await f.Catalog.GetActiveIdAsync());
        Assert.Single(f.Vm.Profiles);
    }

    [Fact]
    public async Task Edit_InvalidField_StaysOpenWithErrorAndKeepsStoredProfile()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        await f.Vm.LoadAsync();
        f.Vm.BeginEditSelected();
        f.Vm.EditorName = "   ";
        f.Vm.EditorServerHost = "";

        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.IsEditorOpen);
        Assert.True(f.Vm.HasNameError);
        Assert.True(f.Vm.HasServerHostError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorName], f.Vm.NameErrorText);
        Assert.Equal(f.Loc[LocKeys.NodesErrorServerHost], f.Vm.ServerHostErrorText);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Equal("Work", (await f.Catalog.ReadAsync("work")).Name);
    }

    [Fact]
    public async Task SaveFailure_KeepsEditorOpenShowsLocalizedErrorAndCanRetry()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorId = "other";
        f.Vm.EditorName = "Other";
        f.Hooked.SaveError = new ClientProfileCatalogException(ClientProfileCatalogError.IoFailure, "disk full");

        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.IsEditorOpen);
        Assert.True(f.Vm.HasEditorGeneralError);
        Assert.Equal(f.Loc[LocKeys.NodesSaveError], f.Vm.EditorGeneralErrorText);
        Assert.Equal("disk full", f.Vm.EditorGeneralErrorDetail);
        Assert.True(f.Vm.HasEditorGeneralErrorDetail);
        Assert.False(f.Vm.IsSaving);
        Assert.False(f.Vm.SaveEditorCommand.IsRunning);
        Assert.Empty(f.Vm.Profiles);

        f.Hooked.SaveError = new ClientProfileCatalogException(ClientProfileCatalogError.InvalidProfile, "rejected by catalog");
        await f.Vm.SaveEditorAsync();
        Assert.Equal(f.Loc[LocKeys.NodesErrorInvalidProfile], f.Vm.EditorGeneralErrorText);
        Assert.Equal("rejected by catalog", f.Vm.EditorGeneralErrorDetail);
        Assert.True(f.Vm.IsEditorOpen);

        f.Hooked.SaveError = new ClientProfileValidationException("ServerHost", "core says no");
        await f.Vm.SaveEditorAsync();
        Assert.Equal(f.Loc[LocKeys.NodesErrorInvalidProfile], f.Vm.EditorGeneralErrorText);
        Assert.True(f.Vm.IsEditorOpen);

        f.Hooked.SaveError = null;
        await f.Vm.SaveEditorAsync();
        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasEditorGeneralError);
        Assert.Single(f.Vm.Profiles);
        Assert.Equal("other", await f.Catalog.GetActiveIdAsync());
    }

    [Fact]
    public async Task Delete_RequiresConfirmationThenRemovesProfileAndLeavesActivePointerErrorHonest()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")), ("home", TestData.Profile(name: "Home")));
        await f.Catalog.SetActiveIdAsync("work");
        await f.Vm.LoadAsync();
        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "work");
        int activeEvents = 0;
        f.Vm.ActiveProfileChanged += (_, _) => activeEvents++;

        f.Vm.RequestDeleteSelected();
        Assert.True(f.Vm.HasPendingDelete);
        Assert.Contains("Work", f.Vm.PendingDeleteBody);
        Assert.Equal(f.Loc[LocKeys.NodesDeleteConfirmTitle], f.Vm.PendingDeleteTitle);
        Assert.Equal(0, f.Hooked.DeleteCalls);
        Assert.True(f.Vm.ConfirmDeleteCommand.CanExecute(null));

        f.Vm.CancelDelete();
        Assert.False(f.Vm.HasPendingDelete);
        Assert.Equal(2, f.Vm.Profiles.Count);
        Assert.Equal(0, f.Hooked.DeleteCalls);
        Assert.False(f.Vm.ConfirmDeleteCommand.CanExecute(null));

        f.Vm.RequestDeleteSelected();
        await f.Vm.ConfirmDeleteAsync();

        Assert.False(f.Vm.HasPendingDelete);
        Assert.Equal(1, f.Hooked.DeleteCalls);
        Assert.False(f.Vm.IsSaving);
        ProfileItemViewModel remaining = Assert.Single(f.Vm.Profiles);
        Assert.Equal("home", remaining.Id);
        Assert.Same(remaining, f.Vm.SelectedProfile);
        Assert.False(await f.Catalog.ExistsAsync("work"));
        ClientProfileCatalogException activeError = await Assert.ThrowsAsync<ClientProfileCatalogException>(() => f.Catalog.GetActiveIdAsync());
        Assert.Equal(ClientProfileCatalogError.ActiveProfileMissing, activeError.Error);
        Assert.Equal("work", File.ReadAllText(f.Catalog.ActiveFilePath).Trim());
        Assert.Null(f.Vm.ActiveProfile);
        Assert.Equal("work", f.Vm.ActiveId);
        Assert.True(f.Vm.HasActivePointerError);
        Assert.Equal(f.Loc[LocKeys.NodesActiveMissing], f.Vm.ActivePointerErrorText);
        Assert.True(f.Vm.HasActivePointerErrorDetail);
        Assert.False(f.Vm.HasDeleteError);
        Assert.True(activeEvents > 0);
    }

    [Fact]
    public async Task Delete_Failure_ShowsLocalizedErrorAndKeepsProfileAndPendingConfirmation()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")), ("home", TestData.Profile(name: "Home")));
        await f.Vm.LoadAsync();
        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "work");
        f.Hooked.DeleteError = new IOException("file in use");
        f.Vm.RequestDeleteSelected();

        await f.Vm.ConfirmDeleteAsync();

        Assert.True(f.Vm.HasDeleteError);
        Assert.Equal(f.Loc[LocKeys.NodesDeleteError], f.Vm.DeleteErrorText);
        Assert.Equal("file in use", f.Vm.DeleteErrorDetail);
        Assert.True(f.Vm.HasDeleteErrorDetail);
        Assert.True(f.Vm.HasPendingDelete);
        Assert.Equal(2, f.Vm.Profiles.Count);
        Assert.False(f.Vm.IsSaving);
        Assert.Equal(1, f.Hooked.DeleteCalls);

        f.Hooked.DeleteError = null;
        await f.Vm.ConfirmDeleteAsync();
        Assert.False(f.Vm.HasDeleteError);
        Assert.False(f.Vm.HasPendingDelete);
        Assert.Single(f.Vm.Profiles);
        Assert.Equal("home", f.Vm.SelectedProfile!.Id);
    }

    [Fact]
    public async Task Delete_Success_RemovesMemoryPasswordAndCleansSharedSecretOnceForTheDeletedId()
    {
        var passwords = new ProfilePasswordStore();
        var cleanedIds = new List<string>();
        using var f = new Fixture(passwords: passwords, profileSecretRemoved: cleanedIds.Add);
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")), ("home", TestData.Profile(name: "Home")));
        passwords.Set("work", "work-secret");
        passwords.Set("home", "home-secret");
        await f.Vm.LoadAsync();
        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "work");
        f.Vm.RequestDeleteSelected();

        await f.Vm.ConfirmDeleteAsync();

        Assert.Equal(new[] { "work" }, cleanedIds);
        Assert.False(passwords.Has("work"));
        Assert.True(passwords.Has("home"));
        Assert.False(await f.Catalog.ExistsAsync("work"));
        Assert.Single(f.Vm.Profiles);
        Assert.False(f.Vm.HasPendingDelete);
        Assert.False(f.Vm.HasDeleteError);
        Assert.Equal(1, f.Hooked.DeleteCalls);
    }

    [Fact]
    public async Task Delete_Cancel_DoesNotRemovePasswordOrCleanSharedSecret()
    {
        var passwords = new ProfilePasswordStore();
        var cleanedIds = new List<string>();
        using var f = new Fixture(passwords: passwords, profileSecretRemoved: cleanedIds.Add);
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")), ("home", TestData.Profile(name: "Home")));
        passwords.Set("work", "work-secret");
        await f.Vm.LoadAsync();
        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "work");

        f.Vm.RequestDeleteSelected();
        f.Vm.CancelDelete();

        Assert.Empty(cleanedIds);
        Assert.True(passwords.Has("work"));
        Assert.Equal(2, f.Vm.Profiles.Count);
        Assert.True(await f.Catalog.ExistsAsync("work"));
    }

    [Fact]
    public async Task Delete_CatalogFailure_DoesNotRemovePasswordOrCleanSharedSecret()
    {
        var passwords = new ProfilePasswordStore();
        var cleanedIds = new List<string>();
        using var f = new Fixture(passwords: passwords, profileSecretRemoved: cleanedIds.Add);
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")), ("home", TestData.Profile(name: "Home")));
        passwords.Set("work", "work-secret");
        await f.Vm.LoadAsync();
        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "work");
        f.Hooked.DeleteError = new IOException("file in use");
        f.Vm.RequestDeleteSelected();

        await f.Vm.ConfirmDeleteAsync();

        Assert.Empty(cleanedIds);
        Assert.True(passwords.Has("work"));
        Assert.True(f.Vm.HasDeleteError);
        Assert.Equal("file in use", f.Vm.DeleteErrorDetail);
        Assert.True(f.Vm.HasPendingDelete);
        Assert.Equal(2, f.Vm.Profiles.Count);
        Assert.True(await f.Catalog.ExistsAsync("work"));
    }

    [Fact]
    public async Task Delete_SharedSecretCleanupFailure_RemovesProfileAndMemoryPasswordAndShowsLocalizedError()
    {
        var passwords = new ProfilePasswordStore();
        var cleanedIds = new List<string>();
        using var f = new Fixture(passwords: passwords, profileSecretRemoved: id =>
        {
            cleanedIds.Add(id);
            throw new IOException("keychain delete failed with status -25300 for secret value must not leak");
        });
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")), ("home", TestData.Profile(name: "Home")));
        passwords.Set("work", "work-secret");
        passwords.Set("home", "home-secret");
        await f.Vm.LoadAsync();
        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "work");
        f.Vm.RequestDeleteSelected();

        await f.Vm.ConfirmDeleteAsync();

        Assert.Equal(new[] { "work" }, cleanedIds);
        Assert.False(passwords.Has("work"));
        Assert.True(passwords.Has("home"));
        Assert.False(await f.Catalog.ExistsAsync("work"));
        Assert.Single(f.Vm.Profiles);
        Assert.Equal("home", f.Vm.SelectedProfile!.Id);
        Assert.False(f.Vm.HasPendingDelete);
        Assert.False(f.Vm.IsSaving);
        Assert.True(f.Vm.HasDeleteError);
        Assert.Equal(f.Loc[LocKeys.NodesDeleteError], f.Vm.DeleteErrorText);
        Assert.False(f.Vm.HasDeleteErrorDetail);
        Assert.Equal(1, f.Hooked.DeleteCalls);

        // The confirmation was cleared, so a second confirm cannot invoke cleanup again.
        await f.Vm.ConfirmDeleteAsync();
        Assert.Equal(new[] { "work" }, cleanedIds);
    }

    [Fact]
    public async Task LoadFailure_ShowsLocalizedErrorThenRecoversOnRetry()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        f.Hooked.LoadError = new ClientProfileCatalogException(ClientProfileCatalogError.IoFailure, "catalog directory unavailable");

        await f.Vm.LoadAsync();

        Assert.True(f.Vm.HasLoadError);
        Assert.Equal(f.Loc[LocKeys.NodesLoadError], f.Vm.LoadErrorText);
        Assert.Equal("catalog directory unavailable", f.Vm.LoadErrorDetail);
        Assert.True(f.Vm.HasLoadErrorDetail);
        Assert.Empty(f.Vm.Profiles);
        Assert.True(f.Vm.ShowEmptyState);
        Assert.False(f.Vm.IsLoading);
        Assert.False(f.Vm.HasSelectedProfile);
        Assert.Null(f.Vm.ActiveProfile);
        Assert.False(f.Vm.HasActivePointerError);

        f.Hooked.LoadError = null;
        await f.Vm.RetryLoadCommand.ExecuteAsync();
        Assert.False(f.Vm.HasLoadError);
        Assert.Single(f.Vm.Profiles);
        Assert.Equal("work", f.Vm.SelectedProfile!.Id);
    }

    [Fact]
    public async Task InvalidProfileFiles_AreVisibleButNeverSelectableAndValidProfilesSurvive()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("good", TestData.Profile(name: "Good")));
        Directory.CreateDirectory(f.Catalog.DirectoryPath);
        File.WriteAllText(Path.Combine(f.Catalog.DirectoryPath, "broken.profile.json"), "{not valid json");

        await f.Vm.LoadAsync();

        ProfileItemViewModel good = Assert.Single(f.Vm.Profiles);
        Assert.Equal("good", good.Id);
        Assert.Same(good, f.Vm.SelectedProfile);
        Assert.True(f.Vm.HasInvalidProfiles);
        InvalidProfileItemViewModel invalid = Assert.Single(f.Vm.InvalidProfiles);
        Assert.Equal("broken.profile.json", invalid.FileName);
        Assert.Equal(f.Loc.Format(LocKeys.NodesInvalidEntry, "broken.profile.json"), invalid.Message);
        Assert.DoesNotContain(f.Vm.Profiles, p => p.Id == "broken");
        Assert.False(f.Vm.HasActivePointerError);
        Assert.Null(f.Vm.ActiveProfile);
    }

    [Fact]
    public async Task ActivePointer_MissingInvalidAndCorrupt_AreReportedHonestly()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("good", TestData.Profile(name: "Good")));
        Directory.CreateDirectory(f.Catalog.DirectoryPath);
        string pointer = Path.Combine(f.Catalog.DirectoryPath, "active-profile");

        File.WriteAllText(pointer, "ghost");
        await f.Vm.LoadAsync();
        Assert.True(f.Vm.HasActivePointerError);
        Assert.Equal(f.Loc[LocKeys.NodesActiveMissing], f.Vm.ActivePointerErrorText);
        Assert.Null(f.Vm.ActiveProfile);
        Assert.Equal("ghost", f.Vm.ActiveId);
        Assert.Single(f.Vm.Profiles);

        File.WriteAllText(pointer, "not a valid id!");
        await f.Vm.LoadAsync();
        Assert.True(f.Vm.HasActivePointerError);
        Assert.Equal(f.Loc[LocKeys.NodesActiveInvalidFile], f.Vm.ActivePointerErrorText);
        Assert.Null(f.Vm.ActiveProfile);
        Assert.Null(f.Vm.ActiveId);

        await f.Catalog.SetActiveIdAsync("good");
        await f.Vm.LoadAsync();
        Assert.False(f.Vm.HasActivePointerError);
        Assert.Equal("Good", f.Vm.ActiveProfile!.Name);
    }

    [Fact]
    public async Task Create_WhenActivePointerIsBroken_DoesNotSilentlyOverwriteThePointer()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("home", TestData.Profile(name: "Home")));
        Directory.CreateDirectory(f.Catalog.DirectoryPath);
        File.WriteAllText(Path.Combine(f.Catalog.DirectoryPath, "active-profile"), "ghost");
        await f.Vm.LoadAsync();
        Assert.True(f.Vm.HasActivePointerError);

        f.Vm.BeginCreate();
        f.Vm.EditorId = "fresh";
        f.Vm.EditorName = "Fresh";
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.Equal(2, f.Vm.Profiles.Count);
        Assert.True(f.Vm.HasActivePointerError);
        Assert.Equal("ghost", f.Vm.ActiveId);
        Assert.Null(f.Vm.ActiveProfile);
        ClientProfileCatalogException activeError = await Assert.ThrowsAsync<ClientProfileCatalogException>(() => f.Catalog.GetActiveIdAsync());
        Assert.Equal(ClientProfileCatalogError.ActiveProfileMissing, activeError.Error);
        Assert.Equal("ghost", File.ReadAllText(f.Catalog.ActiveFilePath).Trim());

        ProfileItemViewModel fresh = f.Vm.Profiles.Single(p => p.Id == "fresh");
        await f.Vm.SetActiveAsync(fresh);
        Assert.False(f.Vm.HasActivePointerError);
        Assert.Equal("fresh", f.Vm.ActiveId);
        Assert.Equal("Fresh", f.Vm.ActiveProfile!.Name);
    }

    [Fact]
    public async Task LanguageSwitch_RefreshesProfileDetailsAndEditorText()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Work", harq: true)));
        await f.Catalog.SetActiveIdAsync("work");
        await f.Vm.LoadAsync();
        f.Vm.BeginEditSelected();
        ProfileItemViewModel item = f.Vm.Profiles[0];
        Assert.Equal(f.Loc[LocKeys.NodesEditorEditTitle], f.Vm.EditorTitle);

        f.Loc.SetLanguage("en-US");

        Assert.Equal(LocalizationCatalog.English[LocKeys.NodesEditorEditTitle], f.Vm.EditorTitle);
        Assert.Equal(LocalizationCatalog.English[LocKeys.NodesActiveBadge], item.ActiveBadge);
        Assert.Equal(DisplayText.ProfileSummary(f.Loc, item.Profile), item.Summary);
        Assert.Equal(LocalizationCatalog.English[LocKeys.NodesProbe], f.Vm.ProbeLabel);
        Assert.Equal(LocalizationCatalog.English[LocKeys.ObfsTls], f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Tls).Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.NodesCarrierFakeTcp], f.Vm.CarrierOptions.Single(o => o.Value == CarrierSelectionMode.FakeTcp).Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.NodesCarrierAuto], item.CarrierDetail);
        Assert.Equal(LocalizationCatalog.English[LocKeys.NodesLatencyNotTested], item.LatencyText);
        Assert.Contains("on", item.Summary);
    }

    [Fact]
    public async Task Probe_Success_IsShownAsMilliseconds()
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.CompletedTask);
        using var f = new Fixture(probe, TimeSpan.FromMilliseconds(500));
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        await f.Vm.LoadAsync();
        Assert.True(f.Vm.IsProbeAvailable);
        Assert.True(f.Vm.ProbeSelectedCommand.CanExecute(null));

        await f.Vm.ProbeSelectedAsync();

        ProfileItemViewModel item = f.Vm.Profiles[0];
        Assert.Matches("^[0-9]+(\\.[0-9]+)? ms$", item.LatencyText);
        Assert.False(f.Vm.IsProbing);
        Assert.False(f.Vm.IsBusy);
        Assert.Equal(f.Loc[LocKeys.NodesProbe], f.Vm.ProbeLabel);
    }

    [Fact]
    public async Task Probe_Failure_IsShownAsLocalizedFailureNotZeroLatency()
    {
        var probe = new NodeLatencyProbe((_, _, _) => Task.FromException(new SocketException((int)SocketError.ConnectionRefused)));
        using var f = new Fixture(probe, TimeSpan.FromMilliseconds(500));
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        await f.Vm.LoadAsync();

        await f.Vm.ProbeSelectedAsync();

        Assert.Equal(f.Loc[LocKeys.NodesLatencyFailed], f.Vm.Profiles[0].LatencyText);
        Assert.DoesNotContain("ms", f.Vm.Profiles[0].LatencyText);
        Assert.False(f.Vm.IsProbing);
    }

    [Fact]
    public async Task Probe_Timeout_IsBoundedAndReportsTheConfiguredTimeout()
    {
        var probe = new NodeLatencyProbe(async (_, _, ct) => await Task.Delay(TimeSpan.FromSeconds(10), ct));
        using var f = new Fixture(probe, TimeSpan.FromMilliseconds(200));
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        await f.Vm.LoadAsync();

        await f.Vm.ProbeSelectedAsync();

        ProfileItemViewModel item = f.Vm.Profiles[0];
        Assert.Equal(f.Loc.Format(LocKeys.NodesLatencyTimeout, DisplayFormat.Seconds(TimeSpan.FromMilliseconds(200))), item.LatencyText);
        Assert.False(f.Vm.IsProbing);
        Assert.False(f.Vm.IsBusy);
        Assert.DoesNotContain("ms", item.LatencyText);
    }

    [Fact]
    public async Task Probe_ResultFollowsReloadedRowForSameProfile()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new NodeLatencyProbe(async (_, _, ct) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
        });
        using var f = new Fixture(probe, TimeSpan.FromSeconds(5));
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        await f.Vm.LoadAsync();
        ProfileItemViewModel original = f.Vm.SelectedProfile!;

        Task probing = f.Vm.ProbeSelectedAsync();
        await started.Task;
        await f.Vm.LoadAsync();
        ProfileItemViewModel fresh = f.Vm.SelectedProfile!;
        Assert.NotSame(original, fresh);
        Assert.Equal(f.Loc[LocKeys.NodesLatencyNotTested], fresh.LatencyText);

        finish.SetResult();
        await probing;

        Assert.Matches("^[0-9]+(\\.[0-9]+)? ms$", fresh.LatencyText);
        Assert.False(f.Vm.IsProbing);
    }

    [Fact]
    public async Task Probe_ResultIsNotAppliedAfterProfileContentsChange()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new NodeLatencyProbe(async (_, _, ct) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
        });
        using var f = new Fixture(probe, TimeSpan.FromSeconds(5));
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        await f.Vm.LoadAsync();

        Task probing = f.Vm.ProbeSelectedAsync();
        await started.Task;
        await f.Catalog.SaveAsync("work", TestData.Profile(name: "Work", host: "changed.example"));
        await f.Vm.LoadAsync();
        finish.SetResult();
        await probing;

        ProfileItemViewModel current = f.Vm.SelectedProfile!;
        Assert.Equal("changed.example", current.Profile.ServerHost);
        Assert.Equal(f.Loc[LocKeys.NodesLatencyNotTested], current.LatencyText);
        Assert.False(f.Vm.IsProbing);
    }

    [Fact]
    public async Task Probe_WithoutProbeApi_IsDisabled()
    {
        using var f = new Fixture();
        await SeedAsync(f, ("work", TestData.Profile(name: "Work")));
        await f.Vm.LoadAsync();
        Assert.False(f.Vm.IsProbeAvailable);
        Assert.False(f.Vm.ProbeSelectedCommand.CanExecute(null));
        await f.Vm.ProbeSelectedAsync();
        Assert.Equal(f.Loc[LocKeys.NodesLatencyNotTested], f.Vm.Profiles[0].LatencyText);
    }

    [Fact]
    public void Constructor_RejectsOutOfRangeLatencyTimeout()
    {
        using var dir = new TempDirectory();
        var loc = new LocalizationService();
        var catalog = new ProfileCatalogService(new ClientProfileCatalog(Path.Combine(dir.Path, "profiles")));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProfilesViewModel(catalog, loc, null, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProfilesViewModel(catalog, loc, null, TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task Create_NewEditor_ShowsAdvancedOnlyOnRequest_AndPersistsOptionalFields()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();

        Assert.False(f.Vm.IsAdvancedEditorOpen);
        Assert.False(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal(f.Loc[LocKeys.NodesEditorAdvancedShow], f.Vm.AdvancedEditorToggleLabel);
        Assert.Equal(f.Loc[LocKeys.NodesEditorAdvancedHint], f.Vm.AdvancedEditorHint);
        Assert.Equal(string.Empty, f.Vm.EditorLookName);
        Assert.False(f.Vm.EditorUpstreamStreams);

        f.Vm.EditorId = "office";
        f.Vm.EditorName = "Office";
        f.Vm.EditorServerHost = "node.example";
        f.Vm.EditorPasswordEnv = "OFFICE_PASSWORD";
        f.Vm.EditorUpstreamStreams = true;
        f.Vm.EditorLookName = "  edge.example.com  ";
        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Off);
        Assert.True(f.Vm.EditorUsesAdvancedOptions);
        Assert.False(f.Vm.IsAdvancedEditorOpen);

        f.Vm.ToggleAdvancedEditor();
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.Equal(f.Loc[LocKeys.NodesEditorAdvancedHide], f.Vm.AdvancedEditorToggleLabel);

        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasLookNameError);
        ProfileItemViewModel item = Assert.Single(f.Vm.Profiles);
        ClientProfile saved = await f.Catalog.ReadAsync("office");
        Assert.Equal("OFFICE_PASSWORD", saved.PasswordEnvironmentVariable);
        Assert.True(saved.UpstreamStreams);
        Assert.Equal("edge.example.com", saved.LookName);
        Assert.Equal("OFFICE_PASSWORD", item.PasswordEnvironmentVariable);

        f.Vm.BeginEditSelected();
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.Equal("OFFICE_PASSWORD", f.Vm.EditorPasswordEnv);
        Assert.True(f.Vm.EditorUpstreamStreams);
        Assert.Equal("edge.example.com", f.Vm.EditorLookName);

        f.Vm.CancelEditor();
        f.Vm.BeginCreate();
        Assert.False(f.Vm.IsAdvancedEditorOpen);
        Assert.False(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal(string.Empty, f.Vm.EditorLookName);
        Assert.False(f.Vm.EditorUpstreamStreams);
    }

    [Fact]
    public async Task Create_InvalidLookName_RevealsAdvancedAndExplainsConflictsWithoutSaving()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorId = "look";
        f.Vm.EditorName = "Look";
        f.Vm.EditorServerHost = "node.example";
        f.Vm.EditorLookName = "bad name";

        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.IsEditorOpen);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.HasLookNameError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorLookName], f.Vm.LookNameErrorText);
        Assert.Equal(0, f.Hooked.SaveCalls);

        f.Vm.EditorLookName = " edge.example.com ";
        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Tls);
        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.HasLookNameError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorLookNameObfs], f.Vm.LookNameErrorText);
        Assert.Equal(0, f.Hooked.SaveCalls);

        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Off);
        f.Vm.SelectedCarrier = f.Vm.CarrierOptions.Single(o => o.Value == CarrierSelectionMode.FakeTcp);
        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.HasLookNameError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorLookNameCarrier], f.Vm.LookNameErrorText);
        Assert.Equal(0, f.Hooked.SaveCalls);

        f.Vm.EditorLookName = "   ";
        f.Vm.SelectedCarrier = f.Vm.CarrierOptions.Single(o => o.Value == CarrierSelectionMode.Auto);
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasLookNameError);
        ClientProfile saved = await f.Catalog.ReadAsync("look");
        Assert.Null(saved.LookName);
        Assert.False(saved.UpstreamStreams);
    }

    [Fact]
    public async Task Edit_RecommendedProfileKeepsAdvancedCollapsed_AndOtherProfilesRevealSavedValues()
    {
        using var f = new Fixture();
        await SeedAsync(f,
            ("plain", ClientPresets.Create(ClientPreset.Recommended, "plain.example", 443, name: "Plain")),
            ("legacy", ClientPresets.Create(ClientPreset.UpstreamCompatible, "legacy.example", 443, name: "Legacy")),
            ("custom", TestData.Profile(name: "Custom") with
            {
                PasswordEnvironmentVariable = "CUSTOM_PASSWORD",
                FecGeneration = 12,
                FecRepairs = 4,
                Harq = true,
                Reorder = true,
                UpstreamStreams = true,
                LookName = "edge.example.com",
            }));
        await f.Vm.LoadAsync();

        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "plain");
        f.Vm.BeginEditSelected();
        Assert.False(f.Vm.ShowPresetSelector);
        Assert.False(f.Vm.IsPresetSelectorEnabled);
        Assert.False(f.Vm.IsAdvancedEditorOpen);
        Assert.False(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.Equal(ObfsPrefix.Tls, f.Vm.SelectedObfs.Value);
        f.Vm.CancelEditor();

        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "legacy");
        f.Vm.BeginEditSelected();
        Assert.False(f.Vm.ShowPresetSelector);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        f.Vm.CancelEditor();

        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "custom");
        f.Vm.BeginEditSelected();
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal("CUSTOM_PASSWORD", f.Vm.EditorPasswordEnv);
        Assert.Equal("12", f.Vm.EditorFecGeneration);
        Assert.Equal("4", f.Vm.EditorFecRepairs);
        Assert.True(f.Vm.EditorHarq);
        Assert.True(f.Vm.EditorReorder);
        Assert.True(f.Vm.EditorUpstreamStreams);
        Assert.Equal("edge.example.com", f.Vm.EditorLookName);
    }

    [Theory]
    [InlineData(LocalizationService.ChineseSimplified)]
    [InlineData(LocalizationService.English)]
    public void PresetSelector_NewEditor_IsLocalizedAndDefaultsToRecommended(string language)
    {
        using var f = new Fixture(language: language);
        f.Vm.BeginCreate();

        Assert.True(f.Vm.ShowPresetSelector);
        Assert.True(f.Vm.IsPresetSelectorEnabled);
        Assert.Equal([ClientPreset.Recommended, ClientPreset.UpstreamCompatible], f.Vm.PresetOptions.Select(o => o.Value));
        PresetOptionViewModel recommended = f.Vm.PresetOptions[0];
        PresetOptionViewModel upstream = f.Vm.PresetOptions[1];
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetRecommended], recommended.Label);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetRecommendedHint], recommended.Hint);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetUpstreamCompatible], upstream.Label);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetUpstreamCompatibleHint], upstream.Hint);
        Assert.Same(recommended, f.Vm.SelectedPreset);
        Assert.Equal(recommended.Hint, f.Vm.SelectedPresetHint);

        string previousLabel = recommended.Label;
        string otherLanguage = language == LocalizationService.English
            ? LocalizationService.ChineseSimplified
            : LocalizationService.English;
        f.Loc.SetLanguage(otherLanguage);

        Assert.NotEqual(previousLabel, recommended.Label);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetRecommended], recommended.Label);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetRecommendedHint], recommended.Hint);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetUpstreamCompatible], upstream.Label);
        Assert.Equal(f.Loc[LocKeys.NodesEditorPresetUpstreamCompatibleHint], upstream.Hint);
        Assert.Equal(recommended.Hint, f.Vm.SelectedPresetHint);
    }

    [Fact]
    public async Task Create_RecommendedDefaults_PersistAndReopenCollapsed()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();

        ClientPresetSettings expectedDefaults = ClientPresets.Resolve(ClientPreset.Recommended);
        Assert.Same(f.Vm.PresetOptions[0], f.Vm.SelectedPreset);
        Assert.Equal(ClientPreset.Recommended, f.Vm.SelectedPreset.Value);
        Assert.Equal("recommended-v1", f.Vm.EditorName);
        Assert.Equal(ClientPresets.DefaultProfileName(ClientPreset.Recommended), f.Vm.EditorName);
        Assert.Equal("127.0.0.1", f.Vm.EditorServerHost);
        Assert.Equal("443", f.Vm.EditorServerPort);
        Assert.Equal("TSUBASA_PASSWORD", f.Vm.EditorPasswordEnv);
        Assert.Equal(expectedDefaults.FecGeneration.ToString(), f.Vm.EditorFecGeneration);
        Assert.Equal(expectedDefaults.FecRepairs.ToString(), f.Vm.EditorFecRepairs);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.False(f.Vm.EditorHarq);
        Assert.False(f.Vm.EditorReorder);
        Assert.Equal(ObfsPrefix.Tls, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
        Assert.Equal(string.Empty, f.Vm.EditorLookName);
        Assert.False(f.Vm.EditorUpstreamStreams);
        Assert.False(f.Vm.IsAdvancedEditorOpen);
        Assert.False(f.Vm.EditorUsesAdvancedOptions);

        f.Vm.EditorServerHost = "node.example";
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.ShowPresetSelector);
        Assert.False(f.Vm.IsPresetSelectorEnabled);
        ClientProfile expected = ClientPresets.Create(ClientPreset.Recommended, "node.example", 443);
        ClientProfile saved = await f.Catalog.ReadAsync("recommended-v1");
        Assert.Equal(expected, saved);
        Assert.Equal("recommended-v1", await f.Catalog.GetActiveIdAsync());
        Assert.NotNull(f.Vm.SelectedProfile);

        f.Vm.BeginEditSelected();
        Assert.False(f.Vm.IsEditorNew);
        Assert.False(f.Vm.ShowPresetSelector);
        Assert.False(f.Vm.IsPresetSelectorEnabled);
        Assert.False(f.Vm.IsAdvancedEditorOpen);
        Assert.False(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal("recommended-v1", f.Vm.EditorName);
        Assert.Equal("node.example", f.Vm.EditorServerHost);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.Equal(ObfsPrefix.Tls, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
    }

    [Fact]
    public async Task PresetSelection_UpstreamCompatible_ResetsProtocolKeepsUserFieldsAndPersists()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.EditorId = "office";
        f.Vm.EditorName = "My Office";
        f.Vm.EditorServerHost = "office.example";
        f.Vm.EditorServerPort = "8443";
        f.Vm.EditorPassword = "office-secret";
        f.Vm.EditorPasswordEnv = "OFFICE_PASSWORD";
        f.Vm.EditorUpstreamStreams = true;
        f.Vm.ToggleAdvancedEditor();
        f.Vm.EditorFecGeneration = "12";
        f.Vm.EditorFecRepairs = "4";
        f.Vm.EditorHarq = true;
        f.Vm.EditorReorder = true;
        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Random);
        f.Vm.SelectedCarrier = f.Vm.CarrierOptions.Single(o => o.Value == CarrierSelectionMode.FakeTcp);
        f.Vm.EditorLookName = "edge.example.com";

        PresetOptionViewModel upstream = f.Vm.PresetOptions.Single(o => o.Value == ClientPreset.UpstreamCompatible);
        f.Vm.SelectedPreset = upstream;

        Assert.Same(upstream, f.Vm.SelectedPreset);
        Assert.Equal(ClientPreset.UpstreamCompatible, f.Vm.SelectedPreset.Value);
        Assert.Equal(upstream.Hint, f.Vm.SelectedPresetHint);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.False(f.Vm.EditorHarq);
        Assert.False(f.Vm.EditorReorder);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
        Assert.Equal(string.Empty, f.Vm.EditorLookName);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        // Unrelated optional settings and every connection field remain in the draft.
        Assert.True(f.Vm.EditorUpstreamStreams);
        Assert.Equal("OFFICE_PASSWORD", f.Vm.EditorPasswordEnv);
        Assert.Equal("office", f.Vm.EditorId);
        Assert.Equal("My Office", f.Vm.EditorName);
        Assert.Equal("office.example", f.Vm.EditorServerHost);
        Assert.Equal("8443", f.Vm.EditorServerPort);
        Assert.Equal("office-secret", f.Vm.EditorPassword);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Empty(f.Vm.Profiles);

        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        ClientProfile saved = await f.Catalog.ReadAsync("office");
        ClientProfile expected = ClientPresets.Create(
            ClientPreset.UpstreamCompatible,
            "office.example",
            8443,
            name: "My Office",
            passwordEnvironmentVariable: "OFFICE_PASSWORD") with { UpstreamStreams = true };
        Assert.Equal(expected, saved);
        Assert.Equal(ObfsPrefix.Off, saved.ObfsPrefix);
        Assert.Null(saved.LookName);
    }

    [Fact]
    public async Task PresetSelection_RecommendedWithLookName_ClearsObfsAndPersistsLook()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        PresetOptionViewModel recommended = f.Vm.PresetOptions.Single(o => o.Value == ClientPreset.Recommended);
        PresetOptionViewModel upstream = f.Vm.PresetOptions.Single(o => o.Value == ClientPreset.UpstreamCompatible);
        f.Vm.SelectedPreset = upstream;
        f.Vm.EditorId = "office-look";
        f.Vm.EditorName = "Office Look";
        f.Vm.EditorServerHost = "node.example";
        f.Vm.EditorServerPort = "8443";
        f.Vm.EditorPasswordEnv = "LOOK_PASSWORD";
        f.Vm.ToggleAdvancedEditor();
        f.Vm.EditorFecGeneration = "12";
        f.Vm.EditorFecRepairs = "8";
        f.Vm.EditorHarq = true;
        f.Vm.EditorReorder = true;
        f.Vm.EditorUpstreamStreams = true;
        f.Vm.SelectedCarrier = f.Vm.CarrierOptions.Single(o => o.Value == CarrierSelectionMode.FakeTcp);
        f.Vm.EditorLookName = "  edge.example.com  ";

        f.Vm.SelectedPreset = recommended;

        Assert.Same(recommended, f.Vm.SelectedPreset);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.False(f.Vm.EditorHarq);
        Assert.False(f.Vm.EditorReorder);
        // A nonblank look name takes precedence over the recommended TLS obfuscation.
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
        Assert.Equal("edge.example.com", f.Vm.EditorLookName);
        Assert.False(f.Vm.HasLookNameError);
        Assert.Equal("Office Look", f.Vm.EditorName);
        Assert.Equal("node.example", f.Vm.EditorServerHost);
        Assert.Equal("8443", f.Vm.EditorServerPort);
        Assert.Equal("LOOK_PASSWORD", f.Vm.EditorPasswordEnv);
        Assert.True(f.Vm.EditorUpstreamStreams);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.EditorUsesAdvancedOptions);

        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        ClientProfile saved = await f.Catalog.ReadAsync("office-look");
        ClientProfile expected = ClientPresets.Create(
            ClientPreset.Recommended,
            "node.example",
            8443,
            name: "Office Look",
            passwordEnvironmentVariable: "LOOK_PASSWORD",
            lookName: "edge.example.com") with { UpstreamStreams = true };
        Assert.Equal(expected, saved);
        Assert.Equal(ObfsPrefix.Off, saved.ObfsPrefix);
        Assert.Equal("edge.example.com", saved.LookName);
        Assert.Equal(CarrierSelectionMode.Auto, saved.Carrier);

        f.Vm.BeginEditSelected();
        Assert.False(f.Vm.ShowPresetSelector);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal("edge.example.com", f.Vm.EditorLookName);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
    }

    [Fact]
    public async Task Create_RecommendedTypingLookName_TurnsObfsOffAndManualObfsStillFailsValidation()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.ToggleAdvancedEditor();

        f.Vm.EditorLookName = "  edge.example.com  ";

        Assert.Equal(ClientPreset.Recommended, f.Vm.SelectedPreset.Value);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.EditorUsesAdvancedOptions);
        Assert.False(f.Vm.HasLookNameError);

        // Typing a look name is convenient, but manually selecting a conflicting obfuscation
        // prefix afterwards is still an explicit, validated draft choice.
        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Tls);
        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.IsEditorOpen);
        Assert.True(f.Vm.HasLookNameError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorLookNameObfs], f.Vm.LookNameErrorText);
        Assert.Equal(0, f.Hooked.SaveCalls);

        f.Vm.SelectedObfs = f.Vm.ObfsOptions.Single(o => o.Value == ObfsPrefix.Off);
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        ClientProfile saved = await f.Catalog.ReadAsync("recommended-v1");
        Assert.Equal("edge.example.com", saved.LookName);
        Assert.Equal(ObfsPrefix.Off, saved.ObfsPrefix);
        Assert.Equal(ClientPresets.Create(ClientPreset.Recommended, "127.0.0.1", 443, lookName: "edge.example.com"), saved);
    }

    [Fact]
    public async Task PresetSelection_RecommendedWithInvalidLook_ShowsErrorAndBlocksSaveUntilFixed()
    {
        using var f = new Fixture();
        await f.Vm.LoadAsync();
        f.Vm.BeginCreate();
        f.Vm.SelectedPreset = f.Vm.PresetOptions.Single(o => o.Value == ClientPreset.UpstreamCompatible);
        f.Vm.EditorServerHost = "node.example";
        f.Vm.ToggleAdvancedEditor();
        f.Vm.EditorLookName = "bad name";

        f.Vm.SelectedPreset = f.Vm.PresetOptions.Single(o => o.Value == ClientPreset.Recommended);

        Assert.Equal(ClientPreset.Recommended, f.Vm.SelectedPreset.Value);
        Assert.Equal("bad name", f.Vm.EditorLookName);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.HasLookNameError);
        Assert.Equal(f.Loc[LocKeys.NodesErrorLookName], f.Vm.LookNameErrorText);

        await f.Vm.SaveEditorAsync();

        Assert.True(f.Vm.IsEditorOpen);
        Assert.True(f.Vm.HasLookNameError);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Empty(f.Vm.Profiles);

        f.Vm.EditorLookName = "edge.example.com";
        await f.Vm.SaveEditorAsync();

        Assert.False(f.Vm.IsEditorOpen);
        Assert.False(f.Vm.HasLookNameError);
        ClientProfile saved = await f.Catalog.ReadAsync("recommended-v1");
        Assert.Equal("edge.example.com", saved.LookName);
        Assert.Equal(ObfsPrefix.Off, saved.ObfsPrefix);
    }

    [Fact]
    public async Task Edit_ExistingProfiles_HidesPresetSelector_AndIgnoresAttemptsToApplyPreset()
    {
        using var f = new Fixture();
        await SeedAsync(f,
            ("recommended", ClientPresets.Create(ClientPreset.Recommended, "new.example", 443, name: "New")),
            ("legacy", ClientPresets.Create(ClientPreset.UpstreamCompatible, "legacy.example", 443, name: "Legacy")));
        await f.Vm.LoadAsync();
        PresetOptionViewModel recommended = f.Vm.PresetOptions.Single(o => o.Value == ClientPreset.Recommended);
        PresetOptionViewModel upstream = f.Vm.PresetOptions.Single(o => o.Value == ClientPreset.UpstreamCompatible);

        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "recommended");
        f.Vm.BeginEditSelected();
        Assert.False(f.Vm.IsEditorNew);
        Assert.False(f.Vm.ShowPresetSelector);
        Assert.False(f.Vm.IsPresetSelectorEnabled);
        Assert.Same(recommended, f.Vm.SelectedPreset);
        Assert.False(f.Vm.IsAdvancedEditorOpen);
        Assert.False(f.Vm.EditorUsesAdvancedOptions);

        f.Vm.SelectedPreset = upstream;

        Assert.Same(recommended, f.Vm.SelectedPreset);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.Equal(ObfsPrefix.Tls, f.Vm.SelectedObfs.Value);
        Assert.Equal(CarrierSelectionMode.Auto, f.Vm.SelectedCarrier.Value);
        Assert.False(f.Vm.EditorHarq);
        Assert.False(f.Vm.EditorReorder);
        f.Vm.CancelEditor();

        f.Vm.SelectedProfile = f.Vm.Profiles.Single(p => p.Id == "legacy");
        f.Vm.BeginEditSelected();
        Assert.False(f.Vm.ShowPresetSelector);
        Assert.True(f.Vm.IsAdvancedEditorOpen);
        Assert.True(f.Vm.EditorUsesAdvancedOptions);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);

        f.Vm.SelectedPreset = upstream;

        Assert.Same(recommended, f.Vm.SelectedPreset);
        Assert.Equal(ObfsPrefix.Off, f.Vm.SelectedObfs.Value);
        Assert.Equal("16", f.Vm.EditorFecGeneration);
        Assert.Equal("0", f.Vm.EditorFecRepairs);
        Assert.Equal(0, f.Hooked.SaveCalls);
        Assert.Equal(ClientPresets.Create(ClientPreset.UpstreamCompatible, "legacy.example", 443, name: "Legacy"), await f.Catalog.ReadAsync("legacy"));
    }
}

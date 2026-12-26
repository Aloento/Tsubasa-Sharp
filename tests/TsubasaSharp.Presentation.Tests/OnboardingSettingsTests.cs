using System.Runtime.InteropServices;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class OnboardingSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    private sealed class NoProxyControl : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported => false;
        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default) =>
            Task.FromResult(new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
    }

    private static OSPlatform PlatformFor(string name) => name switch
    {
        "Windows" => OSPlatform.Windows,
        "Linux" => OSPlatform.Linux,
        "OSX" => OSPlatform.OSX,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("Windows")]
    [InlineData("Linux")]
    [InlineData("OSX")]
    public async Task FreshTunSettings_KeepOptionalOptionsCollapsed_OnEveryDesktopPlatform(string platformName)
    {
        OSPlatform platform = PlatformFor(platformName);
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture-" + platformName + ".json"));
        await using var service = new CaptureModeSessionService(new FakeSession(), new NoProxyControl(), new FakeSession(), store, platform: platform);
        var loc = TestData.Loc(LocalizationService.English);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.True(settings.IsTunAvailable);
        Assert.True(settings.IsCaptureTun);
        Assert.False(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedShow], settings.CaptureAdvancedToggleLabel);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedHint], settings.CaptureAdvancedHint);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(platform), settings.InterfaceName);
        Assert.True(settings.ToggleCaptureAdvancedCommand.CanExecute(null));
        Assert.True(settings.SaveCaptureOptionsCommand.CanExecute(null));
        Assert.False(File.Exists(store.FilePath));

        settings.RulesPath = "/etc/tsubasa/rules.json";
        settings.UseManagedNetstack = true;
        settings.ToggleCaptureAdvanced();

        Assert.True(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedHide], settings.CaptureAdvancedToggleLabel);
        Assert.Equal("/etc/tsubasa/rules.json", settings.RulesPath);
        Assert.True(settings.UseManagedNetstack);
        Assert.False(settings.CaptureSaved);
        Assert.False(File.Exists(store.FilePath));

        settings.ToggleCaptureAdvanced();
        Assert.False(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedShow], settings.CaptureAdvancedToggleLabel);
        Assert.Equal("/etc/tsubasa/rules.json", settings.RulesPath);
        Assert.True(settings.UseManagedNetstack);
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public async Task NonTunCapture_CannotOpenOptionalOptions_UntilTunIsSelected()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture-none.json"));
        store.Save(new CapturePreferences { Mode = ClientCaptureMode.None });
        await using var service = new CaptureModeSessionService(new FakeSession(), new NoProxyControl(), new FakeSession(), store, platform: OSPlatform.Windows);
        var loc = TestData.Loc(LocalizationService.English);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.True(settings.IsCaptureNone);
        Assert.False(settings.IsCaptureTun);
        Assert.False(settings.IsCaptureAdvancedOpen);
        Assert.False(settings.ToggleCaptureAdvancedCommand.CanExecute(null));
        settings.ToggleCaptureAdvanced();
        Assert.False(settings.IsCaptureAdvancedOpen);

        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.Tun));

        Assert.True(settings.IsCaptureTun);
        Assert.False(settings.IsCaptureAdvancedOpen);
        Assert.True(settings.ToggleCaptureAdvancedCommand.CanExecute(null));
        var changed = new List<string?>();
        settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        settings.ToggleCaptureAdvanced();
        Assert.True(settings.IsCaptureAdvancedOpen);
        Assert.Contains(nameof(SettingsViewModel.IsCaptureAdvancedOpen), changed);
        Assert.Contains(nameof(SettingsViewModel.CaptureAdvancedToggleLabel), changed);
    }

    [Fact]
    public async Task InvalidStoredCapture_IsExpandedImmediately_AndItsLabelsFollowLanguage()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture-invalid.json"));
        File.WriteAllText(store.FilePath, "not-json");
        await using var service = new CaptureModeSessionService(new FakeSession(), new NoProxyControl(), new FakeSession(), store, platform: OSPlatform.Windows);
        var loc = TestData.Loc(LocalizationService.English);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.True(settings.HasInvalidStoredCapturePreferences);
        Assert.True(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedHide], settings.CaptureAdvancedToggleLabel);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedHint], settings.CaptureAdvancedHint);
        Assert.True(settings.ToggleCaptureAdvancedCommand.CanExecute(null));

        int labelChanges = 0;
        settings.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SettingsViewModel.CaptureAdvancedToggleLabel)) labelChanges++;
        };
        loc.SetLanguage(LocalizationService.ChineseSimplified);

        Assert.True(labelChanges > 0);
        Assert.True(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedHide], settings.CaptureAdvancedToggleLabel);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedHint], settings.CaptureAdvancedHint);
        settings.ToggleCaptureAdvanced();
        Assert.False(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedShow], settings.CaptureAdvancedToggleLabel);
    }
}

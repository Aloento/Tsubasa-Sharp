using TsubasaSharp.Presentation;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

[CollectionDefinition("ElevationDataPath", DisableParallelization = true)]
public sealed class ElevationDataPathCollection;

[Collection("ElevationDataPath")]
public sealed class ElevationDataPathTests : IDisposable
{
    private readonly string? _originalOverrideEnvironment;

    public ElevationDataPathTests()
    {
        _originalOverrideEnvironment = Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable);
        Environment.SetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable, null);
        AppPaths.ClearDataDirectoryOverride();
    }

    public void Dispose()
    {
        AppPaths.ClearDataDirectoryOverride();
        Environment.SetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable, _originalOverrideEnvironment);
    }

    private static string AbsoluteDirectory(string suffix) =>
        Path.Combine(Path.GetTempPath(), "Tsubasa Sharp 数据 " + suffix + " " + Guid.NewGuid().ToString("N"));

    private static string Normalized(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string DefaultDataDirectory()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
            root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(root))
            root = Path.GetTempPath();
        return Path.Combine(root, AppPaths.DirectoryName);
    }

    [Fact]
    public void AppPaths_OverrideWithSpacesAndNonAscii_AppliesToEveryDataLocation()
    {
        string directory = AbsoluteDirectory("profile");
        string normalized = Normalized(directory);

        Assert.True(AppPaths.SetDataDirectoryOverride("  " + directory + Path.DirectorySeparatorChar + "  "));

        Assert.Equal(normalized, AppPaths.DataDirectory);
        Assert.Equal(Path.Combine(normalized, AppPaths.ProfilesDirectoryName), AppPaths.ProfilesDirectory);
        Assert.Equal(Path.Combine(normalized, AppPaths.ThemeFileName), AppPaths.ThemeFile);
        Assert.Equal(Path.Combine(normalized, AppPaths.LanguageFileName), AppPaths.LanguageFile);
    }

    [Fact]
    public void AppPaths_ClearOverride_RestoresDefault()
    {
        Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
        Assert.True(AppPaths.SetDataDirectoryOverride(AbsoluteDirectory("clear")));
        Assert.NotEqual(DefaultDataDirectory(), AppPaths.DataDirectory);
        AppPaths.ClearDataDirectoryOverride();
        Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative/path")]
    [InlineData("./data")]
    [InlineData("../data")]
    public void AppPaths_InvalidOverride_FallsBackToDefaultWithoutThrowing(string? value)
    {
        Assert.False(AppPaths.SetDataDirectoryOverride(value));
        Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);

        Assert.True(AppPaths.SetDataDirectoryOverride(AbsoluteDirectory("valid")));
        Assert.False(AppPaths.SetDataDirectoryOverride(value));
        Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
    }

    [Fact]
    public void Normalizer_RejectsRelativeOrEmpty_AndAcceptsAbsolutePaths()
    {
        Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(null, out _));
        Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(string.Empty, out _));
        Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory("   ", out _));
        Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory("relative/data", out _));
        Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory("data" + Path.DirectorySeparatorChar + "nested", out _));
        Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory("bad" + '\0' + "path", out _));

        string directory = AbsoluteDirectory("normalize");
        Assert.True(DesktopElevationDataPath.TryNormalizeDataDirectory(directory + Path.DirectorySeparatorChar, out string normalized));
        Assert.Equal(Normalized(directory), normalized);

        if (OperatingSystem.IsWindows())
        {
            Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory("C:drive-relative", out _));
            Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory("\\rooted-without-drive", out _));
        }
    }

    [Fact]
    public void StartupArguments_PreferExplicitSwitch_LastSwitchWins()
    {
        string older = AbsoluteDirectory("older");
        string newer = AbsoluteDirectory("newer");
        string[] original =
        {
            "--some-option", "value",
            DesktopElevationDataPath.ArgumentSwitch, older,
            "tail",
            DesktopElevationDataPath.ArgumentSwitch, newer,
        };

        string[] remaining = DesktopElevationDataPath.ResolveStartupArguments(
            original, AbsoluteDirectory("environment"), out string? dataDirectory);

        Assert.Equal(new[] { "--some-option", "value", "tail" }, remaining);
        Assert.Equal(Normalized(newer), dataDirectory);
    }

    [Fact]
    public void StartupArguments_ConsumeEqualsForm_AndInvalidExplicitSwitchDoesNotFallBackToEnvironment()
    {
        string directory = AbsoluteDirectory("equals");
        string[] remaining = DesktopElevationDataPath.ResolveStartupArguments(
            new[] { "--keep", DesktopElevationDataPath.ArgumentSwitch + "=" + directory },
            null,
            out string? dataDirectory);
        Assert.Equal(new[] { "--keep" }, remaining);
        Assert.Equal(Normalized(directory), dataDirectory);

        remaining = DesktopElevationDataPath.ResolveStartupArguments(
            new[] { DesktopElevationDataPath.ArgumentSwitch, "relative/path", "--keep" },
            directory,
            out dataDirectory);
        Assert.Equal(new[] { "--keep" }, remaining);
        Assert.Null(dataDirectory);
    }

    [Fact]
    public void StartupArguments_UseEnvironment_WhenNoSwitch_AndIgnoreInvalidEnvironment()
    {
        string directory = AbsoluteDirectory("environment");
        string[] original = { "--flag", "argument with spaces" };

        string[] remaining = DesktopElevationDataPath.ResolveStartupArguments(original, directory, out string? dataDirectory);
        Assert.Equal(original, remaining);
        Assert.Equal(Normalized(directory), dataDirectory);

        remaining = DesktopElevationDataPath.ResolveStartupArguments(original, "relative/environment", out dataDirectory);
        Assert.Equal(original, remaining);
        Assert.Null(dataDirectory);

        remaining = DesktopElevationDataPath.ResolveStartupArguments(Array.Empty<string>(), null, out dataDirectory);
        Assert.Empty(remaining);
        Assert.Null(dataDirectory);
    }

    [Fact]
    public void ApplyStartupOverride_AppliesBeforeStores_AndFallsBackToDefaultOnInvalid()
    {
        string directory = AbsoluteDirectory("startup");
        string[] remaining = DesktopElevationDataPath.ApplyStartupOverride(
            new[] { DesktopElevationDataPath.ArgumentSwitch, directory, "--keep" },
            AbsoluteDirectory("ignored-environment"));
        Assert.Equal(new[] { "--keep" }, remaining);
        Assert.Equal(Normalized(directory), AppPaths.DataDirectory);
        Assert.Equal(Path.Combine(Normalized(directory), AppPaths.ProfilesDirectoryName), AppPaths.ProfilesDirectory);

        remaining = DesktopElevationDataPath.ApplyStartupOverride(new[] { "--keep" }, directory);
        Assert.Equal(new[] { "--keep" }, remaining);
        Assert.Equal(Normalized(directory), AppPaths.DataDirectory);

        remaining = DesktopElevationDataPath.ApplyStartupOverride(new[] { "--keep" }, "relative/path");
        Assert.Equal(new[] { "--keep" }, remaining);
        Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
    }

    [Fact]
    public void ApplyStartupOverride_PublishesCanonicalEnvironmentForDescendantProcesses()
    {
        string directory = AbsoluteDirectory("descendant");

        DesktopElevationDataPath.ApplyStartupOverride(
            new[] { DesktopElevationDataPath.ArgumentSwitch, directory }, null);

        Assert.Equal(Normalized(directory), Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));
        Assert.True(DesktopElevationDataPath.TryResolveProcessOverride(out string resolved));
        Assert.Equal(Normalized(directory), resolved);
        Assert.Equal(Normalized(directory), AppPaths.DataDirectory);

        DesktopElevationDataPath.ApplyStartupOverride(new[] { "--keep" }, "relative/path");
        Assert.Null(Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));
        Assert.False(DesktopElevationDataPath.TryResolveProcessOverride(out _));

        DesktopElevationDataPath.ApplyStartupOverride(new[] { "--keep" }, directory);
        Assert.Equal(Normalized(directory), Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));
        Assert.True(DesktopElevationDataPath.TryResolveProcessOverride(out resolved));
        Assert.Equal(Normalized(directory), resolved);

        DesktopElevationDataPath.ApplyStartupOverride(new[] { "--keep" }, null);
        Assert.Null(Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));
        Assert.False(DesktopElevationDataPath.TryResolveProcessOverride(out _));
        Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
    }

    [Fact]
    public void StripDataDirectoryArguments_RemovesAllInternalSwitches_WithoutSwallowingPublicOptions()
    {
        string first = AbsoluteDirectory("first");
        string second = AbsoluteDirectory("second");
        string[] arguments =
        {
            "--profile", "My Profile",
            DesktopElevationDataPath.ArgumentSwitch, first,
            DesktopElevationDataPath.ArgumentSwitch + "=" + second,
            DesktopElevationDataPath.ArgumentSwitch, "--tail",
            "--other", "plain",
        };

        Assert.Equal(
            new[] { "--profile", "My Profile", "--tail", "--other", "plain" },
            DesktopElevationDataPath.StripDataDirectoryArguments(arguments));
        Assert.Empty(DesktopElevationDataPath.StripDataDirectoryArguments(new[] { DesktopElevationDataPath.ArgumentSwitch }));
        Assert.Empty(DesktopElevationDataPath.StripDataDirectoryArguments(Array.Empty<string>()));
    }

    [Fact]
    public void LinuxElevationEnvironment_ForwardsOnlyDisplaySessionVariablesAndDataOverride()
    {
        string directory = AbsoluteDirectory("linux");
        var lookup = new Dictionary<string, string?>
        {
            ["DISPLAY"] = ":0",
            ["WAYLAND_DISPLAY"] = "wayland-0",
            ["XAUTHORITY"] = "/home/alice/.Xauthority",
            ["XDG_RUNTIME_DIR"] = "/run/user/1000",
            ["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=/run/user/1000/bus",
            ["HOME"] = "/home/alice",
            ["PATH"] = "/usr/local/bin:/usr/bin",
            [DesktopElevationDataPath.EnvironmentVariable] = "/stale/root/data",
        };
        string? Read(string name) => lookup.TryGetValue(name, out string? value) ? value : null;

        string[] entries = DesktopElevationDataPath.BuildLinuxElevationEnvironment(Read, directory);

        Assert.Equal(6, entries.Length);
        Assert.Contains("DISPLAY=:0", entries);
        Assert.Contains("WAYLAND_DISPLAY=wayland-0", entries);
        Assert.Contains("XAUTHORITY=/home/alice/.Xauthority", entries);
        Assert.Contains("XDG_RUNTIME_DIR=/run/user/1000", entries);
        Assert.Contains("DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus", entries);
        Assert.Contains(DesktopElevationDataPath.EnvironmentVariable + "=" + Normalized(directory), entries);
        Assert.DoesNotContain(entries, entry => entry.StartsWith("HOME=", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.StartsWith("PATH=", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Contains("/stale/root/data", StringComparison.Ordinal));

        string[] withoutOverride = DesktopElevationDataPath.BuildLinuxElevationEnvironment(Read, null);
        Assert.Equal(5, withoutOverride.Length);
        Assert.DoesNotContain(withoutOverride, entry => entry.StartsWith(DesktopElevationDataPath.EnvironmentVariable + "=", StringComparison.Ordinal));

        string[] withoutOverrideInvalid = DesktopElevationDataPath.BuildLinuxElevationEnvironment(Read, "relative/data");
        Assert.Equal(5, withoutOverrideInvalid.Length);

        Assert.Equal(
            new[] { "DISPLAY=:0" },
            DesktopElevationDataPath.BuildLinuxElevationEnvironment(name => name == "DISPLAY" ? ":0" : string.Empty, null));
    }

    [Fact]
    public void WindowsArguments_WithoutOverride_PreserveExistingQuotingBehavior()
    {
        Assert.Equal(string.Empty, DesktopElevationDataPath.BuildWindowsArguments(Array.Empty<string>()));
        Assert.Equal("plain", DesktopElevationDataPath.BuildWindowsArguments(new[] { "plain" }));
        Assert.Equal("\"\"", DesktopElevationDataPath.BuildWindowsArguments(new[] { string.Empty }));
        Assert.Equal("\"two words\"", DesktopElevationDataPath.BuildWindowsArguments(new[] { "two words" }));
        Assert.Equal("\"quote\\\"inside\"", DesktopElevationDataPath.BuildWindowsArguments(new[] { "quote\"inside" }));
        Assert.Equal("trailing\\", DesktopElevationDataPath.BuildWindowsArguments(new[] { "trailing\\" }));
        Assert.Equal("\"C:\\Program Files\\App\\\\\"", DesktopElevationDataPath.BuildWindowsArguments(new[] { "C:\\Program Files\\App\\" }));
        Assert.Equal("plain \"two words\" tail", DesktopElevationDataPath.BuildWindowsArguments(new[] { "plain", "two words", "tail" }));

        string[] normal = { "--profile", "My Profile", "--other", "plain" };
        Assert.Equal(normal, DesktopElevationDataPath.WithDataDirectoryArgument(normal, null));
        Assert.Equal("--profile \"My Profile\" --other plain", DesktopElevationDataPath.BuildWindowsElevationArguments(normal, null));
    }

    [Fact]
    public void WindowsElevationArguments_QuoteSpacesAndNonAsciiOverride_ExactlyOnce()
    {
        string directory = AbsoluteDirectory("Windows Profile");
        string normalized = Normalized(directory);
        string[] arguments = { "--profile", "My Profile", "--flag" };

        string built = DesktopElevationDataPath.BuildWindowsElevationArguments(arguments, directory);

        Assert.Equal(
            "--profile \"My Profile\" --flag " + DesktopElevationDataPath.ArgumentSwitch + " \"" + normalized + "\"",
            built);
        Assert.Equal(
            built.IndexOf(DesktopElevationDataPath.ArgumentSwitch, StringComparison.Ordinal),
            built.LastIndexOf(DesktopElevationDataPath.ArgumentSwitch, StringComparison.Ordinal));

        string[] forwarded = DesktopElevationDataPath.WithDataDirectoryArgument(arguments, directory);
        Assert.Equal(
            new[] { "--profile", "My Profile", "--flag", DesktopElevationDataPath.ArgumentSwitch, normalized },
            forwarded);
    }

    [Fact]
    public void WindowsElevationArguments_ReplaceInheritedOverride_AndRejectInvalidOverride()
    {
        string oldDirectory = AbsoluteDirectory("old");
        string newDirectory = AbsoluteDirectory("new");
        string[] arguments =
        {
            "--profile", "My Profile",
            DesktopElevationDataPath.ArgumentSwitch, oldDirectory,
            "--other", "value",
        };

        string built = DesktopElevationDataPath.BuildWindowsElevationArguments(arguments, newDirectory);

        Assert.Equal(
            "--profile \"My Profile\" --other value " + DesktopElevationDataPath.ArgumentSwitch + " \"" + Normalized(newDirectory) + "\"",
            built);
        Assert.Equal(
            built.IndexOf(DesktopElevationDataPath.ArgumentSwitch, StringComparison.Ordinal),
            built.LastIndexOf(DesktopElevationDataPath.ArgumentSwitch, StringComparison.Ordinal));
        Assert.DoesNotContain(oldDirectory, built, StringComparison.Ordinal);

        Assert.Equal(
            new[] { "--profile", "My Profile", "--other", "value" },
            DesktopElevationDataPath.WithDataDirectoryArgument(arguments, "relative/new"));
        Assert.Equal(
            "--profile \"My Profile\" --other value",
            DesktopElevationDataPath.BuildWindowsElevationArguments(arguments, string.Empty));
    }

    [Fact]
    public void AppPaths_UsesPublishedEnvironmentOverride_WhenNoInProcessOverride()
    {
        string directory = AbsoluteDirectory("published");
        string normalized = Normalized(directory);
        try
        {
            Environment.SetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable, "  " + directory + Path.DirectorySeparatorChar + "  ");
            AppPaths.ClearDataDirectoryOverride();
            Assert.Equal(normalized, AppPaths.DataDirectory);
            Assert.Equal(Path.Combine(normalized, AppPaths.ProfilesDirectoryName), AppPaths.ProfilesDirectory);

            string explicitDirectory = AbsoluteDirectory("explicit-wins");
            Assert.True(AppPaths.SetDataDirectoryOverride(explicitDirectory));
            Assert.Equal(Normalized(explicitDirectory), AppPaths.DataDirectory);
            Assert.False(AppPaths.SetDataDirectoryOverride("relative/path"));
            Assert.Equal(normalized, AppPaths.DataDirectory);

            Environment.SetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable, "relative/environment");
            Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable, null);
            AppPaths.ClearDataDirectoryOverride();
        }
    }
}

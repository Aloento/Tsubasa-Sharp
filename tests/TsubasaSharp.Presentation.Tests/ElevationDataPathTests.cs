using System.ComponentModel;
using System.Diagnostics;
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
        Path.Combine(PlainTempBase(), "Tsubasa Sharp 数据 " + suffix + " " + Guid.NewGuid().ToString("N"));

    // On macOS the default temp path is reached through /var, a system symlink. Resolve symlinked
    // ancestors of the test base so the tests exercise acceptance of a normal temp directory under
    // the hardened validator on every platform.
    private static string PlainTempBase()
    {
        string temp = Path.GetTempPath();
        if (OperatingSystem.IsWindows())
            return temp;
        try
        {
            string full = Path.GetFullPath(temp);
            string root = Path.GetPathRoot(full) ?? string.Empty;
            string current = root;
            foreach (string segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                var info = new DirectoryInfo(current);
                if (!info.Exists || info.LinkTarget is null)
                    continue;
                FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                    current = Path.TrimEndingDirectorySeparator(target.FullName);
            }
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            return temp;
        }
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
        }

        if (!OperatingSystem.IsWindows())
            return false;

        // Directory symlinks need SeCreateSymbolicLinkPrivilege (or Developer Mode) on Windows;
        // junctions are an unprivileged reparse-point directory and exercise the same rejection.
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("mklink");
            startInfo.ArgumentList.Add("/J");
            startInfo.ArgumentList.Add(link);
            startInfo.ArgumentList.Add(target);
            using var process = Process.Start(startInfo);
            if (process is null)
                return false;
            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return false;
            }
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or PlatformNotSupportedException or NotSupportedException)
        {
            return false;
        }
    }

    private static void TryDeleteLink(string link)
    {
        try
        {
            if (Directory.Exists(link) || new DirectoryInfo(link).LinkTarget is not null)
                Directory.Delete(link);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException)
        {
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException)
        {
        }
    }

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
    public void UncDeviceAndMalformedPaths_AreRejected()
    {
        string root = Path.GetPathRoot(Path.GetTempPath()) ?? string.Empty;
        Assert.False(string.IsNullOrEmpty(root));
        Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(root, out string normalizedRoot));
        Assert.Equal(string.Empty, normalizedRoot);

        string[] rejected = OperatingSystem.IsWindows()
            ? new[]
            {
                @"\\attacker.invalid\share",
                @"\\attacker.invalid\share\TsubasaSharp",
                @"\\?\C:\Temp\TsubasaSharp",
                @"\\?\UNC\attacker.invalid\share",
                @"\\.\C:\Temp",
                "//attacker.invalid/share",
                @"\/attacker.invalid\share",
                "/\\attacker.invalid/share",
                "C:relative",
                "C:",
                @"\rooted-without-drive",
                @"C:\Temp\TsubasaSharp:stream",
                @"C:\Temp\NUL",
                @"C:\Temp\CON.txt",
                @"C:\Temp\COM1",
                @"C:\Temp\name.",
                @"C:\Temp\name \child",
                @"C:\Temp\bad?name",
                @"C:\Temp\bad*name",
                "C:\\Temp\\bad" + '\0' + "name",
            }
            : new[]
            {
                "//attacker.invalid/share",
                "//?/tmp/device",
                "///tmp/triple-slash",
                @"\\attacker.invalid\share",
                "relative/path",
                "/tmp/bad" + '\0' + "name",
                "/tmp/bad\nnewline",
            };

        foreach (string candidate in rejected)
        {
            Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(candidate, out string normalized), candidate);
            Assert.Equal(string.Empty, normalized);
            Assert.False(AppPaths.SetDataDirectoryOverride(candidate), candidate);
            Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
        }
    }

    [Fact]
    public void ApplyStartupOverride_RejectsUnsafePathFromArgumentAndEnvironment()
    {
        string[] unsafePaths = OperatingSystem.IsWindows()
            ? new[] { @"\\attacker.invalid\share", @"\\?\C:\Temp", @"\\.\C:\Temp", "C:relative", @"C:\Temp\name:stream" }
            : new[] { "//attacker.invalid/share", "//?/tmp/device", "relative/path" };

        foreach (string unsafePath in unsafePaths)
        {
            string[] remaining = DesktopElevationDataPath.ApplyStartupOverride(
                new[] { DesktopElevationDataPath.ArgumentSwitch, unsafePath, "--keep" }, null);
            Assert.Equal(new[] { "--keep" }, remaining);
            Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
            Assert.Null(Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));

            remaining = DesktopElevationDataPath.ApplyStartupOverride(new[] { "--keep" }, unsafePath);
            Assert.Equal(new[] { "--keep" }, remaining);
            Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
            Assert.Null(Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));

            Assert.Equal(new[] { "--keep" }, DesktopElevationDataPath.WithDataDirectoryArgument(new[] { "--keep" }, unsafePath));
            Assert.Empty(DesktopElevationDataPath.BuildLinuxElevationEnvironment(_ => null, unsafePath));
        }
    }

    [Fact]
    public void Normalizer_AcceptsExistingPlainDirectoryAndRejectsFileComponents()
    {
        string baseDirectory = AbsoluteDirectory("existing");
        string existing = Path.Combine(baseDirectory, "nested");
        Directory.CreateDirectory(existing);
        try
        {
            Assert.True(DesktopElevationDataPath.TryNormalizeDataDirectory(existing, out string normalized));
            Assert.Equal(Normalized(existing), normalized);
            Assert.True(DesktopElevationDataPath.TryNormalizeDataDirectory(existing + Path.DirectorySeparatorChar, out normalized));
            Assert.Equal(Normalized(existing), normalized);

            string futureChild = Path.Combine(existing, "future", "TsubasaSharp");
            Assert.True(DesktopElevationDataPath.TryNormalizeDataDirectory(futureChild, out normalized));
            Assert.Equal(Normalized(futureChild), normalized);

            string file = Path.Combine(existing, "plain-file");
            File.WriteAllText(file, "not a directory");
            Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(file, out _));
            Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(Path.Combine(file, "child"), out _));
            Assert.False(AppPaths.SetDataDirectoryOverride(file));
            Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
        }
        finally
        {
            TryDeleteDirectory(baseDirectory);
        }
    }

    [Fact]
    public void SymlinkedOrJunctionDirectory_AndDescendants_AreRejected()
    {
        string baseDirectory = AbsoluteDirectory("reparse");
        string target = Path.Combine(baseDirectory, "target");
        string link = Path.Combine(baseDirectory, "link");
        Directory.CreateDirectory(target);
        try
        {
            Assert.True(DesktopElevationDataPath.TryNormalizeDataDirectory(target, out string normalizedTarget));
            Assert.Equal(Normalized(target), normalizedTarget);

            if (!TryCreateDirectoryLink(link, target))
                return;

            try
            {
                Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(link, out _));
                Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(Path.Combine(link, "nested"), out _));
                Assert.False(AppPaths.SetDataDirectoryOverride(link));
                Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);

                string[] remaining = DesktopElevationDataPath.ApplyStartupOverride(
                    new[] { DesktopElevationDataPath.ArgumentSwitch, link, "--keep" }, target);
                Assert.Equal(new[] { "--keep" }, remaining);
                Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);
                Assert.Null(Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));

                remaining = DesktopElevationDataPath.ApplyStartupOverride(new[] { "--keep" }, link);
                Assert.Equal(new[] { "--keep" }, remaining);
                Assert.Equal(DefaultDataDirectory(), AppPaths.DataDirectory);

                Assert.Equal(new[] { "--profile", "My Profile" },
                    DesktopElevationDataPath.WithDataDirectoryArgument(new[] { "--profile", "My Profile" }, link));
                Assert.Empty(DesktopElevationDataPath.BuildLinuxElevationEnvironment(_ => null, link));

                Assert.True(DesktopElevationDataPath.TryNormalizeDataDirectory(target, out normalizedTarget));
                Assert.Equal(Normalized(target), normalizedTarget);
            }
            finally
            {
                TryDeleteLink(link);
            }
        }
        finally
        {
            TryDeleteDirectory(baseDirectory);
        }
    }

    [Fact]
    public void DanglingDirectoryLink_IsRejectedAsAncestor()
    {
        string baseDirectory = AbsoluteDirectory("dangling");
        string target = Path.Combine(baseDirectory, "target");
        string link = Path.Combine(baseDirectory, "link");
        Directory.CreateDirectory(target);
        bool created = false;
        try
        {
            if (!TryCreateDirectoryLink(link, target))
                return;
            created = true;
            Directory.Delete(target);
            Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(link, out _));
            Assert.False(DesktopElevationDataPath.TryNormalizeDataDirectory(Path.Combine(link, "child"), out _));
        }
        finally
        {
            if (created)
                TryDeleteLink(link);
            TryDeleteDirectory(baseDirectory);
        }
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

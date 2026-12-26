using TsubasaSharp.Presentation;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class DesktopElevationHandoffTests
{
    [Fact]
    public async Task ChildSignalsReadiness_AndParentConsumesInternalArguments()
    {
        var handoff = DesktopElevationHandoff.Create();
        string directory = handoff.Arguments[1];
        try
        {
            Assert.True(Directory.Exists(directory));
            string[] remaining = DesktopElevationHandoff.ConsumeStartupArguments(
                new[] { "--keep", "value", handoff.Arguments[0], directory, "--tail" }, out DesktopElevationHandoffClient? client);
            Assert.Equal(new[] { "--keep", "value", "--tail" }, remaining);
            Assert.NotNull(client);
            Assert.False(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromMilliseconds(120)));

            Assert.True(client!.TrySignalReady());
            Assert.True(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromSeconds(5)));
            Assert.True(client.TrySignalReady());
        }
        finally
        {
            handoff.Dispose();
        }
        Assert.False(Directory.Exists(directory));
        handoff.Dispose();
    }

    [Fact]
    public async Task WrongReadyMarker_IsIgnoredUntilTheRealChildSignals()
    {
        using var handoff = DesktopElevationHandoff.Create();
        string directory = handoff.Arguments[1];
        DesktopElevationHandoff.ConsumeStartupArguments(new[] { handoff.Arguments[0], directory }, out DesktopElevationHandoffClient? client);
        Assert.NotNull(client);
        File.WriteAllText(Path.Combine(directory, "ready.txt"), new string('x', 64));
        Assert.False(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromMilliseconds(200)));
        // A wrong stale marker is never accepted, but it must not permanently block the real
        // child from replacing it with the correct challenge and completing the handoff.
        Assert.True(client!.TrySignalReady());
        Assert.True(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task FailedSignal_DoesNotLatch_AndSucceedsAfterTheDirectoryReturns()
    {
        using var handoff = DesktopElevationHandoff.Create();
        string directory = handoff.Arguments[1];
        DesktopElevationHandoff.ConsumeStartupArguments(new[] { handoff.Arguments[0], directory }, out DesktopElevationHandoffClient? client);
        Assert.NotNull(client);
        Directory.Delete(directory, recursive: true);
        Assert.False(client!.TrySignalReady());
        Directory.CreateDirectory(directory);
        Assert.True(client.TrySignalReady());
        Assert.True(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromSeconds(5)));
        Assert.True(client.TrySignalReady());
    }

    [Fact]
    public async Task DirectoryReadyMarker_IsReplacedByTheRealChild()
    {
        using var handoff = DesktopElevationHandoff.Create();
        string directory = handoff.Arguments[1];
        DesktopElevationHandoff.ConsumeStartupArguments(new[] { handoff.Arguments[0], directory }, out DesktopElevationHandoffClient? client);
        Assert.NotNull(client);
        string marker = Path.Combine(directory, "ready.txt");
        Directory.CreateDirectory(marker);
        File.WriteAllText(Path.Combine(marker, "unexpected.txt"), "stale");
        Assert.False(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromMilliseconds(120)));
        Assert.True(client!.TrySignalReady());
        Assert.True(File.Exists(marker));
        Assert.False(Directory.Exists(marker));
        Assert.True(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task DanglingSymlinkReadyMarker_IsReplacedByTheRealChild()
    {
        if (OperatingSystem.IsWindows()) return;
        using var handoff = DesktopElevationHandoff.Create();
        string directory = handoff.Arguments[1];
        DesktopElevationHandoff.ConsumeStartupArguments(new[] { handoff.Arguments[0], directory }, out DesktopElevationHandoffClient? client);
        Assert.NotNull(client);
        string marker = Path.Combine(directory, "ready.txt");
        try
        {
            File.CreateSymbolicLink(marker, Path.Combine(directory, "missing-target"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            return;
        }
        Assert.True(client!.TrySignalReady());
        Assert.True(File.Exists(marker));
        Assert.True(await handoff.WaitForReadyAsync(() => false, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void DuplicateSwitchWithMissingFirstValue_StripsEveryInternalOccurrence()
    {
        using var handoff = DesktopElevationHandoff.Create();
        string[] remaining = DesktopElevationHandoff.ConsumeStartupArguments(
            new[] { handoff.Arguments[0], handoff.Arguments[0], handoff.Arguments[1], "--keep" },
            out DesktopElevationHandoffClient? client);
        Assert.NotNull(client);
        Assert.Equal(new[] { "--keep" }, remaining);
    }

    [Fact]
    public void SymlinkedOrUncHandoffDirectories_AreRejected()
    {
        using var handoff = DesktopElevationHandoff.Create();
        string unc = new string(Path.DirectorySeparatorChar, 2) + "tsubasa.invalid" + Path.DirectorySeparatorChar + "share";
        DesktopElevationHandoff.ConsumeStartupArguments(new[] { handoff.Arguments[0], unc }, out DesktopElevationHandoffClient? uncClient);
        Assert.Null(uncClient);

        string link = Path.Combine(Path.GetTempPath(), "tsubasa-handoff-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateSymbolicLink(link, handoff.Arguments[1]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            return;
        }
        try
        {
            string[] remaining = DesktopElevationHandoff.ConsumeStartupArguments(
                new[] { handoff.Arguments[0], link, "--keep" }, out DesktopElevationHandoffClient? client);
            Assert.Null(client);
            Assert.Equal(new[] { "--keep" }, remaining);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task WaitStopsWhenTheElevatedProcessExits()
    {
        using var handoff = DesktopElevationHandoff.Create();
        DesktopElevationHandoff.ConsumeStartupArguments(new[] { handoff.Arguments[0], handoff.Arguments[1] }, out _);
        Assert.False(await handoff.WaitForReadyAsync(() => true, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task WaitHonoursCancellation()
    {
        using var handoff = DesktopElevationHandoff.Create();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handoff.WaitForReadyAsync(null, TimeSpan.FromSeconds(5), cancelled.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => handoff.WaitForReadyAsync(null, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MalformedOrMissingDescriptor_StillStripsSwitchWithoutFailingStartup(bool equalsForm)
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-handoff-missing-" + Guid.NewGuid().ToString("N"));
        string[] arguments = equalsForm
            ? new[] { "--keep", "--tsubasa-elevation-handoff=" + directory, "tail" }
            : new[] { "--keep", "--tsubasa-elevation-handoff" };
        string[] remaining = DesktopElevationHandoff.ConsumeStartupArguments(arguments, out DesktopElevationHandoffClient? client);
        Assert.Null(client);
        Assert.Equal(equalsForm ? new[] { "--keep", "tail" } : new[] { "--keep" }, remaining);
    }

    [Fact]
    public void MissingValueBeforeAnotherSwitch_PreservesTheFollowingOption()
    {
        string[] remaining = DesktopElevationHandoff.ConsumeStartupArguments(
            new[] { "--tsubasa-elevation-handoff", "--keep", "value" }, out DesktopElevationHandoffClient? client);
        Assert.Null(client);
        Assert.Equal(new[] { "--keep", "value" }, remaining);
    }
}

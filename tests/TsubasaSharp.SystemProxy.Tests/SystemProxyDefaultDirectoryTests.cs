using TsubasaSharp.Client.Core;
using Xunit;

namespace TsubasaSharp.SystemProxy.Tests;

[CollectionDefinition("SystemProxyElevationDataDirectory", DisableParallelization = true)]
public sealed class SystemProxyElevationDataDirectoryCollection;

[Collection("SystemProxyElevationDataDirectory")]
public sealed class SystemProxyDefaultDirectoryTests : IDisposable
{
    private readonly string? _previous;

    public SystemProxyDefaultDirectoryTests()
    {
        _previous = Environment.GetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable);
        Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, null);
    }

    public void Dispose() =>
        Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, _previous);

    private static string DefaultDirectory()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        return Path.Combine(root, "TsubasaSharp");
    }

    [Fact]
    public void DefaultDirectory_UsesPublishedElevationOverride_AndIgnoresInvalidValues()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa elevation proxy " + Guid.NewGuid().ToString("N"));
        try
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, "  " + directory + Path.DirectorySeparatorChar + "  ");
            Assert.Equal(normalized, SystemProxyLedgerStore.GetDefaultDirectory());
            Assert.Equal(normalized, new SystemProxyLedgerStore().DirectoryPath);
            Assert.Equal(Path.Combine(normalized, SystemProxyLedgerStore.FileName), new SystemProxyLedgerStore().LedgerPath);

            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, "relative/user-data");
            Assert.Equal(DefaultDirectory(), SystemProxyLedgerStore.GetDefaultDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, null);
        }
    }
}

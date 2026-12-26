using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using Xunit;

namespace TsubasaSharp.Protocol.Tests;

[CollectionDefinition("CliProfileElevationDataDirectory", DisableParallelization = true)]
public sealed class CliProfileElevationDataDirectoryCollection;

[Collection("CliProfileElevationDataDirectory")]
public sealed class CliProfileDataDirectoryTests : IDisposable
{
    private readonly string? _previous;

    public CliProfileDataDirectoryTests()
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
        return Path.Combine(root, "TsubasaSharp", "profiles");
    }

    [Fact]
    public void DefaultProfileCatalogDirectory_UsesPublishedElevationOverride()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa elevation profile " + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, "  " + directory + Path.DirectorySeparatorChar + "  ");
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            Assert.Equal(Path.Combine(normalized, "profiles"), ProfileCommand.DefaultProfileCatalogDirectory());

            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, "relative/user-data");
            Assert.Equal(DefaultDirectory(), ProfileCommand.DefaultProfileCatalogDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, null);
        }
    }
}

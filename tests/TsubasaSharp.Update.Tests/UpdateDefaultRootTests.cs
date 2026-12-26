using TsubasaSharp.Client.Core;
using Xunit;

namespace TsubasaSharp.Update.Tests;

[CollectionDefinition("UpdateElevationDataDirectory", DisableParallelization = true)]
public sealed class UpdateElevationDataDirectoryCollection;

[Collection("UpdateElevationDataDirectory")]
public sealed class UpdateDefaultRootTests : IDisposable
{
    private readonly string? _previous;

    public UpdateDefaultRootTests()
    {
        _previous = Environment.GetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable);
        Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, null);
    }

    public void Dispose() =>
        Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, _previous);

    private static string DefaultRoot()
    {
        string baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDirectory)) baseDirectory = Path.GetTempPath();
        return Path.Combine(baseDirectory, "TsubasaSharp", "updates");
    }

    [Fact]
    public void DefaultUpdatesRoot_UsesPublishedElevationOverride_AndIgnoresInvalidValues()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa elevation updates " + Guid.NewGuid().ToString("N"));
        try
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, "  " + directory + Path.DirectorySeparatorChar + "  ");
            Assert.Equal(Path.Combine(normalized, "updates"), UpdateWorkflow.GetDefaultUpdatesRoot());

            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, "relative/user-data");
            Assert.Equal(DefaultRoot(), UpdateWorkflow.GetDefaultUpdatesRoot());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ElevationDataDirectory.EnvironmentVariable, null);
        }
    }
}

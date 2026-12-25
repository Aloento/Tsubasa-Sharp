using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class TunnelJournalDefaultPathTests
{
    [Fact]
    public void DefaultPath_UsesElevatedUserDataDirectory_WhenForwarded()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-journal-elevated-test");
        WithOverride(directory, () => Assert.Equal(
            Path.Combine(Path.GetFullPath(directory), "tunnel-host.journal.json"),
            TunnelJournalStore.GetDefaultPath()));
    }

    [Fact]
    public void DefaultPath_IgnoresEmptyWhitespaceOrRelativeOverride()
    {
        foreach (string invalid in new[] { "", "   ", "relative/user-data" })
        {
            WithOverride(invalid, () => Assert.Equal(BuildDefaultPath(), TunnelJournalStore.GetDefaultPath()));
        }
    }

    private static string BuildDefaultPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        return Path.Combine(root, "TsubasaSharp", "tunnel-host.journal.json");
    }

    private static void WithOverride(string? value, Action assertion)
    {
        string? previous = Environment.GetEnvironmentVariable(TunnelJournalStore.DataDirectoryEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(TunnelJournalStore.DataDirectoryEnvironmentVariable, value);
            assertion();
        }
        finally
        {
            Environment.SetEnvironmentVariable(TunnelJournalStore.DataDirectoryEnvironmentVariable, previous);
        }
    }
}

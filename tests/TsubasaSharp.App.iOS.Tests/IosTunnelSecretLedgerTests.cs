using TsubasaSharp.App.Avalonia.Platforms.iOS;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosTunnelSecretLedgerTests
{
    [Fact]
    public void Record_IsCurrentForTheExactProfileAndGeneration()
    {
        var ledger = new IosTunnelSecretLedger();
        ledger.Record("profile-a", 1);

        Assert.True(ledger.IsCurrent("profile-a", 1));
        Assert.False(ledger.IsCurrent("profile-a", 2));
        Assert.False(ledger.IsCurrent("profile-b", 1));
    }

    [Fact]
    public void NewGenerationForTheSameProfile_SupersedesOnlyThatProfilesOldCleanup()
    {
        var ledger = new IosTunnelSecretLedger();
        ledger.Record("profile-a", 1);
        ledger.Record("profile-b", 2);
        ledger.Record("profile-a", 3);

        Assert.False(ledger.IsCurrent("profile-a", 1));
        Assert.True(ledger.IsCurrent("profile-a", 3));
        Assert.True(ledger.IsCurrent("profile-b", 2));

        ledger.Forget("profile-a", 1);
        Assert.True(ledger.IsCurrent("profile-a", 3));
        ledger.Forget("profile-b", 2);
        Assert.False(ledger.IsCurrent("profile-b", 2));
    }

    [Fact]
    public void Forget_ClearsOnlyTheMatchingGeneration()
    {
        var ledger = new IosTunnelSecretLedger();
        ledger.Record("profile-a", 4);

        ledger.Forget("profile-a", 3);
        Assert.True(ledger.IsCurrent("profile-a", 4));

        ledger.Forget("profile-a", 4);
        Assert.False(ledger.IsCurrent("profile-a", 4));
    }

    [Fact]
    public void RecordAndIsCurrent_RejectNonPositiveGenerations()
    {
        var ledger = new IosTunnelSecretLedger();
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.Record("profile-a", 0));
        Assert.False(ledger.IsCurrent("profile-a", 0));
        Assert.False(ledger.IsCurrent("profile-a", -1));
    }
}

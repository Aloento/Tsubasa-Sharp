using System.Net;
using Xunit;

namespace TsubasaSharp.Look.Tests;

public sealed class LedgerTests
{
    [Fact]
    public void AccountReceived_RejectsNonPositiveBytes()
    {
        var ledger = new AmplificationLedger();
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.AccountReceived(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.AccountReceived(-1));
        Assert.Equal(0, ledger.ReceivedBytes);
    }

    [Fact]
    public void TryAccountSend_RejectsNonPositiveBytes()
    {
        var ledger = new AmplificationLedger();
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.TryAccountSend(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.TryAccountSend(-5));
        Assert.Equal(0, ledger.SentBytes);
    }

    [Fact]
    public void ZeroReceived_BudgetIsZeroAndNothingCanBeSent()
    {
        var ledger = new AmplificationLedger();
        Assert.Equal(0, ledger.RemainingBudget);
        Assert.False(ledger.TryAccountSend(1));
        Assert.Equal(0, ledger.SentBytes);
        Assert.Equal(0, ledger.ReceivedBytes);
    }

    [Fact]
    public void ThreeTimesBoundary_ExactSucceedsAndOneMoreByteFails()
    {
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(2500);
        Assert.Equal(7500, ledger.RemainingBudget);
        Assert.True(ledger.TryAccountSend(7500));
        Assert.Equal(7500, ledger.SentBytes);
        Assert.Equal(0, ledger.RemainingBudget);
        Assert.False(ledger.TryAccountSend(1));
        Assert.Equal(7500, ledger.SentBytes);
    }

    [Fact]
    public void DeniedSend_IsAtomicAndLeavesStateUnchanged()
    {
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(1000);
        Assert.True(ledger.TryAccountSend(2500));
        long sentBefore = ledger.SentBytes;
        Assert.False(ledger.TryAccountSend(501));
        Assert.Equal(sentBefore, ledger.SentBytes);
        Assert.Equal(500, ledger.RemainingBudget);
        Assert.True(ledger.TryAccountSend(500));
        Assert.Equal(3000, ledger.SentBytes);
        Assert.Equal(0, ledger.RemainingBudget);
    }

    [Fact]
    public void NewReceivedBytes_ExtendTheBudget()
    {
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(1000);
        Assert.True(ledger.TryAccountSend(3000));
        Assert.False(ledger.TryAccountSend(1));
        ledger.AccountReceived(1);
        Assert.Equal(3, ledger.RemainingBudget);
        Assert.False(ledger.TryAccountSend(4));
        Assert.True(ledger.TryAccountSend(3));
        Assert.Equal(1001, ledger.ReceivedBytes);
        Assert.Equal(3003, ledger.SentBytes);
    }

    [Fact]
    public async Task ConcurrentSends_NeverExceedTheBudget()
    {
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(1000); // budget 3000
        using var start = new ManualResetEventSlim(false);
        Task<bool>[] tasks = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => { start.Wait(); return ledger.TryAccountSend(800); }))
            .ToArray();
        start.Set();
        bool[] results = await Task.WhenAll(tasks);
        Assert.Equal(3, results.Count(ok => ok));
        Assert.Equal(2400, ledger.SentBytes);
        Assert.Equal(600, ledger.RemainingBudget);
    }

    [Fact]
    public void Book_SeparatesLedgersByIpAddress()
    {
        var book = new AmplificationLedgerBook();
        var first = IPAddress.Parse("10.0.0.1");
        var second = IPAddress.Parse("10.0.0.2");
        Assert.Equal(0, book.Count);
        AmplificationLedger a = book.ForSource(first);
        Assert.Same(a, book.ForSource(first));
        AmplificationLedger b = book.ForSource(second);
        Assert.NotSame(a, b);
        Assert.Equal(2, book.Count);

        a.AccountReceived(100);
        Assert.Equal(300, a.RemainingBudget);
        Assert.Equal(0, b.RemainingBudget);
        Assert.False(b.TryAccountSend(1));
        Assert.True(a.TryAccountSend(300));
        Assert.Throws<ArgumentNullException>(() => book.ForSource(null!));
    }

    [Fact]
    public async Task Book_ConcurrentForSource_CreatesOneLedgerPerAddress()
    {
        var book = new AmplificationLedgerBook();
        var address = IPAddress.Parse("192.0.2.10");
        AmplificationLedger[] ledgers = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => book.ForSource(address))));
        Assert.All(ledgers, l => Assert.Same(ledgers[0], l));
        Assert.Equal(1, book.Count);
    }
}

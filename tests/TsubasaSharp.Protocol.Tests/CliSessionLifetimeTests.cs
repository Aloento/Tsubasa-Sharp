using TsubasaSharp.Cli;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public class CliSessionLifetimeTests
{
    private static Session NewSession()
    {
        byte[] c2s = new byte[32];
        byte[] s2c = new byte[32];
        Array.Fill(c2s, (byte)0x11);
        Array.Fill(s2c, (byte)0x22);
        return Session.CreateFromKeys(1, initiator: true, version: 2, localCapabilities: 0, peerCapabilities: 0, c2s, s2c);
    }

    [Fact]
    public async Task FlushLoop_WithFecDisabled_CompletesOnlyOnCancellation()
    {
        // Regression: completing this task while FEC is off made callers' Task.WhenAny
        // treat a live tunnel as finished and tear it down right after the handshake.
        using Session session = NewSession();
        var sender = new TunnelDatagramSender(session, _ => { }, fecRepairs: 0);
        Assert.False(sender.FecEnabled);
        using var cts = new CancellationTokenSource();
        Task flush = sender.FlushLoopAsync(cts.Token);
        await Task.Delay(150);
        Assert.False(flush.IsCompleted);
        cts.Cancel();
        await flush.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(flush.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task FlushLoop_WithFecEnabled_StaysPendingWhenNoSourceIsHalfOpen()
    {
        using Session session = NewSession();
        var sender = new TunnelDatagramSender(session, _ => { }, fecRepairs: 1, fecGeneration: 4);
        Assert.True(sender.FecEnabled);
        using var cts = new CancellationTokenSource();
        Task flush = sender.FlushLoopAsync(cts.Token);
        await Task.Delay(150);
        Assert.False(flush.IsCompleted);
        cts.Cancel();
        await flush.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(flush.IsCompletedSuccessfully);
    }
}

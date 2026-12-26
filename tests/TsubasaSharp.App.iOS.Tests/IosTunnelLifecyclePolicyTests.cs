using TsubasaSharp.App.Avalonia.Platforms.iOS;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosTunnelLifecyclePolicyTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(5, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void CanAdopt_OnlyWhenTerminalWithoutOwnedSessionOrCommand(int phaseValue, bool expected)
    {
        IosTunnelPhase phase = (IosTunnelPhase)phaseValue;

        Assert.Equal(expected, IosTunnelLifecyclePolicy.CanAdopt(false, phase, hasSession: false, commandInFlight: false));
        Assert.False(IosTunnelLifecyclePolicy.CanAdopt(true, phase, hasSession: false, commandInFlight: false));
        Assert.False(IosTunnelLifecyclePolicy.CanAdopt(false, phase, hasSession: true, commandInFlight: false));
        Assert.False(IosTunnelLifecyclePolicy.CanAdopt(false, phase, hasSession: false, commandInFlight: true));
    }

    [Fact]
    public void CanAdopt_RemainsAvailableAfterRepeatedCompletedStartStopCycles()
    {
        long lifetimeOperations = 0;
        IosTunnelPhase phase = IosTunnelPhase.Stopped;
        bool hasSession = false;
        bool commandInFlight = false;

        for (int cycle = 0; cycle < 3; cycle++)
        {
            lifetimeOperations++;
            phase = IosTunnelPhase.Starting;
            commandInFlight = true;
            Assert.False(IosTunnelLifecyclePolicy.CanAdopt(false, phase, hasSession, commandInFlight));

            hasSession = true;
            phase = IosTunnelPhase.Connected;
            commandInFlight = false;
            Assert.False(IosTunnelLifecyclePolicy.CanAdopt(false, phase, hasSession, commandInFlight));

            lifetimeOperations++;
            phase = IosTunnelPhase.Stopping;
            commandInFlight = true;
            Assert.False(IosTunnelLifecyclePolicy.CanAdopt(false, phase, hasSession, commandInFlight));

            hasSession = false;
            phase = IosTunnelPhase.Stopped;
            commandInFlight = false;
            Assert.True(lifetimeOperations > 0);
            Assert.True(IosTunnelLifecyclePolicy.CanAdopt(false, phase, hasSession, commandInFlight));
        }
    }

    [Fact]
    public void ResolveStop_RequiresVerifiedDisconnectedOrInvalid()
    {
        foreach (IosObservedVpnStatus status in Enum.GetValues<IosObservedVpnStatus>())
        {
            IosStopResolution expected = status is IosObservedVpnStatus.Disconnected or IosObservedVpnStatus.Invalid
                ? IosStopResolution.VerifiedStopped
                : IosStopResolution.KeepOwnership;

            Assert.Equal(expected, IosTunnelLifecyclePolicy.ResolveStop(status, statusQueryFailed: false));
            Assert.Equal(IosStopResolution.KeepOwnership, IosTunnelLifecyclePolicy.ResolveStop(status, statusQueryFailed: true));
        }
    }
}

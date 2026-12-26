using System.Net;
using Xunit;

namespace TsubasaSharp.RelayPaths.Tests;

public sealed class PathStateTests
{
    private static RelayEndpoint Endpoint(string ip, int port) => new(IPAddress.Parse(ip), port);

    [Fact]
    public void PortRangesFollowLatestValidationAndEnumeration()
    {
        Assert.True(RelayPortRange.TryParse("4000-4010", out RelayPortRange range));
        Assert.Equal(4000, range.First);
        Assert.Equal(4010, range.Last);
        Assert.Equal(11, range.Count);
        Assert.Equal(11, range.Ports.Count());
        Assert.True(RelayPortRange.TryParse("+1-+2", out range));
        Assert.Equal(2, range.Count);
        Assert.True(RelayPortRange.TryParse("65535-65535", out range));
        Assert.Equal(65535, Assert.Single(range.Ports));

        foreach (string invalid in new[] { "4000", "0-10", "10-5", "1-65", "1-65536", "a-b", "1-2-3", "1-", "", "-1" })
        {
            Assert.False(RelayPortRange.TryParse(invalid, out _), invalid);
        }

        Assert.False(RelayPortRange.TryParse(null!, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayPortRange(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayPortRange(5, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayPortRange(1, 65));
    }

    [Fact]
    public void EndpointNormalisesIpv4MappedAddressesAndValidatesPort()
    {
        RelayEndpoint mapped = Endpoint("::ffff:192.0.2.4", 5000);
        Assert.True(mapped.IsIPv4);
        Assert.Equal(IPAddress.Parse("192.0.2.4"), mapped.Address);
        Assert.Equal(Endpoint("192.0.2.4", 5000), mapped);
        Assert.True(mapped.SameAddress(Endpoint("192.0.2.4", 6000)));
        Assert.False(mapped.SameAddress(Endpoint("2001:db8::1", 5000)));
        Assert.Equal(0, Endpoint("2001:db8::1", 0).Port);
        Assert.Throws<ArgumentOutOfRangeException>(() => Endpoint("192.0.2.4", 65536));
        Assert.Throws<ArgumentOutOfRangeException>(() => Endpoint("192.0.2.4", -1));
    }

    [Fact]
    public void PathTableLearnsOnlyFromAuthenticatedSourceAndMovesOnlyOnNewestFullCounter()
    {
        RelayEndpoint handshake = Endpoint("203.0.113.10", 4000);
        var table = new RelayPathTable(handshake);
        Assert.True(table[0].IsOpen);
        Assert.Equal(handshake, table[0].Endpoint);
        Assert.False(table[1].IsOpen);
        Assert.Equal(1, table.OpenPathCount);

        RelayEndpoint source = Endpoint("198.51.100.7", 5000);
        RelayPathUpdate update = table.ObserveAuthenticated(1, source, new RelayCounter(0, 1, 0));
        Assert.True(update.AdvancedHigh);
        Assert.Equal(RelayPathMovement.New, update.Movement);
        Assert.Equal(source, table[1].Endpoint);
        Assert.Equal(2, table.OpenPathCount);

        update = table.ObserveAuthenticated(1, source, new RelayCounter(0, 1, 5));
        Assert.True(update.AdvancedHigh);
        Assert.Equal(RelayPathMovement.None, update.Movement);
        Assert.Equal(5UL, table[1].High!.Value.Number);

        RelayEndpoint forged = Endpoint("192.0.2.99", 6000);
        update = table.ObserveAuthenticated(1, forged, new RelayCounter(0, 1, 4));
        Assert.False(update.AdvancedHigh);
        Assert.Equal(RelayPathMovement.None, update.Movement);
        Assert.Equal(source, table[1].Endpoint);
        Assert.Equal(5UL, table[1].High!.Value.Number);

        RelayEndpoint movedPort = Endpoint("198.51.100.7", 5001);
        update = table.ObserveAuthenticated(1, movedPort, new RelayCounter(0, 1, 6));
        Assert.True(update.AdvancedHigh);
        Assert.Equal(RelayPathMovement.Near, update.Movement);
        Assert.Equal(movedPort, table[1].Endpoint);

        RelayEndpoint movedIp = Endpoint("198.51.100.8", 5001);
        update = table.ObserveAuthenticated(1, movedIp, new RelayCounter(0, 1, 7));
        Assert.True(update.AdvancedHigh);
        Assert.Equal(RelayPathMovement.Far, update.Movement);
        Assert.Equal(movedIp, table[1].Endpoint);

        update = table.ObserveAuthenticated(1, movedIp, new RelayCounter(1, 1, 0));
        Assert.True(update.AdvancedHigh);
        Assert.Equal(RelayPathMovement.None, update.Movement);
        Assert.Equal(1, table[1].High!.Value.Phase);
        update = table.ObserveAuthenticated(1, movedIp, new RelayCounter(0, 1, 101));
        Assert.False(update.AdvancedHigh);
        Assert.Equal(1, table[1].High!.Value.Phase);

        update = table.ObserveAuthenticated(0, handshake, new RelayCounter(0, 0, 0));
        Assert.True(update.AdvancedHigh);
        Assert.Equal(RelayPathMovement.None, update.Movement);
        update = table.ObserveAuthenticated(0, movedPort, new RelayCounter(0, 0, 1));
        Assert.Equal(RelayPathMovement.Far, update.Movement);
        Assert.Equal(movedPort, table[0].Endpoint);

        Assert.Throws<ArgumentException>(() => table.ObserveAuthenticated(1, movedIp, new RelayCounter(0, 2, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.ObserveAuthenticated(16, movedIp, new RelayCounter(0, 2, 1)));
    }

    [Fact]
    public void PortDirectoryDefaultsToFirstSocketAndUnauthenticatedNotesNeverMoveSureBindings()
    {
        var directory = new RelayPortDirectory();
        var remote = Endpoint("203.0.113.20", 5100);
        var now = TimeSpan.FromSeconds(100);
        Assert.Equal(0, directory.GetSocket(remote, now));
        Assert.False(directory.NoteUnauthenticated(remote, 0, now));
        Assert.Equal(0, directory.KnownFlows);
        Assert.True(directory.NoteUnauthenticated(remote, 2, now));
        Assert.Equal(2, directory.GetSocket(remote, now));
        Assert.True(directory.NoteAuthenticated(remote, 3, now + TimeSpan.FromSeconds(1)));
        Assert.Equal(3, directory.GetSocket(remote, now + TimeSpan.FromSeconds(1)));
        Assert.True(directory.TryGetBinding(remote, now + TimeSpan.FromSeconds(1), out RelayPortBinding binding));
        Assert.Equal(3, binding.Socket);
        Assert.True(binding.Authenticated);
        Assert.False(directory.NoteUnauthenticated(remote, 4, now + TimeSpan.FromSeconds(2)));
        Assert.Equal(3, directory.GetSocket(remote, now + TimeSpan.FromSeconds(2)));
        Assert.True(directory.TryGetBinding(remote, now + TimeSpan.FromSeconds(2), out binding));
        Assert.True(binding.Authenticated);
        Assert.Equal(3, binding.Socket);
        Assert.False(directory.NoteUnauthenticated(remote, 3, now + TimeSpan.FromSeconds(10)));
        Assert.True(directory.TryGetBinding(remote, now + TimeSpan.FromSeconds(10), out binding));
        Assert.True(binding.Authenticated);
        Assert.Equal(now + TimeSpan.FromSeconds(1), binding.LastSeen);
        Assert.Throws<ArgumentOutOfRangeException>(() => directory.NoteUnauthenticated(remote, 256, now));
    }

    [Fact]
    public void PortDirectoryCoalescesNotesForThirtySecondsAndExpiresAtTenMinutes()
    {
        var directory = new RelayPortDirectory();
        var remote = Endpoint("203.0.113.21", 5101);
        var t = TimeSpan.FromSeconds(200);
        Assert.True(directory.NoteUnauthenticated(remote, 2, t));
        Assert.False(directory.NoteUnauthenticated(remote, 2, t + TimeSpan.FromSeconds(29)));
        Assert.True(directory.NoteUnauthenticated(remote, 2, t + TimeSpan.FromSeconds(30)));
        Assert.True(directory.NoteUnauthenticated(remote, 4, t + TimeSpan.FromSeconds(31)));
        Assert.Equal(4, directory.GetSocket(remote, t + TimeSpan.FromSeconds(31)));
        Assert.Equal(4, directory.GetSocket(remote, t + TimeSpan.FromSeconds(31) + TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59)));
        Assert.Equal(0, directory.GetSocket(remote, t + TimeSpan.FromSeconds(31) + TimeSpan.FromMinutes(10)));
        Assert.Equal(0, directory.KnownFlows);
    }

    [Fact]
    public void PortDirectoryStoresWrittenSocketZeroOnlyOnceSomeFlowIsKnown()
    {
        var directory = new RelayPortDirectory();
        var a = Endpoint("203.0.113.30", 6000);
        var b = Endpoint("203.0.113.31", 6000);
        var t = TimeSpan.FromSeconds(5);
        Assert.False(directory.NoteUnauthenticated(a, 0, t));
        Assert.True(directory.NoteUnauthenticated(a, 3, t));
        Assert.True(directory.NoteUnauthenticated(b, 0, t));
        Assert.Equal(2, directory.KnownFlows);
        Assert.Equal(0, directory.GetSocket(b, t));
        Assert.True(directory.TryGetBinding(b, t, out RelayPortBinding binding));
        Assert.Equal(0, binding.Socket);
        Assert.False(binding.Authenticated);
        directory.Clear();
        Assert.Equal(0, directory.KnownFlows);
    }

    [Fact]
    public void ExplorationPlacesExpandPrimaryAndAlsoAddressesInLatestOrder()
    {
        RelayEndpoint server = Endpoint("203.0.113.1", 4000);
        RelayEndpoint samePort = Endpoint("203.0.113.1", 0);
        RelayEndpoint samePrimaryPort = Endpoint("203.0.113.1", 4000);
        RelayEndpoint sameAddressFixed = Endpoint("203.0.113.1", 5000);
        RelayEndpoint otherAny = Endpoint("198.51.100.1", 0);
        RelayEndpoint otherFixed = Endpoint("198.51.100.1", 7000);
        IReadOnlyList<RelayEndpoint> places = RelayExplorationPlan.Places(
            server, [4000, 4001], [samePort, samePrimaryPort, sameAddressFixed, otherAny, otherFixed]);
        RelayEndpoint[] expected =
        [
            Endpoint("203.0.113.1", 4000),
            Endpoint("203.0.113.1", 4001),
            sameAddressFixed,
            Endpoint("198.51.100.1", 4000),
            Endpoint("198.51.100.1", 4001),
            otherFixed,
        ];
        Assert.Equal(expected, places);

        RelayEndpoint[] onlyFixed = [otherFixed, sameAddressFixed];
        Assert.Equal(onlyFixed, RelayExplorationPlan.Places(server, [], [otherAny, otherFixed, sameAddressFixed]));
        Assert.Empty(RelayExplorationPlan.Places(server, []));
    }

    [Fact]
    public void ExplorationCarryFlagsAndTrialWaitFollowLatestRules()
    {
        RelayCarryDeclaration few = RelayExplorationPlan.CarryDeclaration(desiredPaths: 3, serverPortCount: 1);
        Assert.Equal(3, few.PathLimit);
        Assert.True(few.Few);
        Assert.False(few.Alone);
        RelayCarryDeclaration several = RelayExplorationPlan.CarryDeclaration(3, 2, alone: true);
        Assert.False(several.Few);
        Assert.True(several.Alone);
        Assert.Equal(3, several.PathLimit);
        RelayCarryDeclaration zero = RelayExplorationPlan.CarryDeclaration(0, 0);
        Assert.True(zero.Few);
        Assert.Equal(0, zero.PathLimit);
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayExplorationPlan.CarryDeclaration(64, 2));
        Assert.Equal(TimeSpan.FromSeconds(4), RelayExplorationPlan.WaitAfterTrials(0));
        Assert.Equal(TimeSpan.FromSeconds(8), RelayExplorationPlan.WaitAfterTrials(1));
        Assert.Equal(TimeSpan.FromSeconds(400), RelayExplorationPlan.WaitAfterTrials(99));
        Assert.Equal(TimeSpan.FromMinutes(10), RelayExplorationPlan.WaitAfterTrials(149));
        Assert.Equal(TimeSpan.FromMinutes(10), RelayExplorationPlan.WaitAfterTrials(1_000_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayExplorationPlan.WaitAfterTrials(-1));
        Assert.Equal(TimeSpan.FromSeconds(40), RelayExplorationTimings.TryFor);
        Assert.Equal(TimeSpan.FromSeconds(30), RelayExplorationTimings.LeftFor);
        Assert.Equal(TimeSpan.FromSeconds(2), RelayExplorationTimings.BusyWindow);
    }

    [Fact]
    public void HopChainShiftsReplyReplacesSetAndSortsWithOwnHopZero()
    {
        var chain = new RelayHopChain();
        var a = new HopStatus(0, TimeSpan.FromMilliseconds(10), 0.1, 1000, 1, 2);
        var b = new HopStatus(1, TimeSpan.FromMilliseconds(20), 0.2, 2000, 3, 4);
        var own = new HopStatus(9, TimeSpan.FromMilliseconds(5), 0, 500, 0, 0);
        chain.ReplaceBeyond([a, b]);
        Assert.Equal(2, chain.CachedCount);
        IReadOnlyList<HopStatus> snapshot = chain.Snapshot(own);
        Assert.Equal([own with { Hop = 0 }, a with { Hop = 1 }, b with { Hop = 2 }], snapshot);
        Assert.Equal([a with { Hop = 1 }, b with { Hop = 2 }], chain.Snapshot());
        chain.ReplaceBeyond([b with { Hop = 4 }, new HopStatus(2, TimeSpan.FromSeconds(1), 0, 0, 0, 0)]);
        Assert.Equal(2, chain.CachedCount);
        Assert.Equal([new HopStatus(3, TimeSpan.FromSeconds(1), 0, 0, 0, 0), b with { Hop = 5 }], chain.Snapshot()); // ascending hop, not RTT
        Assert.Equal(0, a.Hop); // status values are immutable records
        Assert.Equal([a with { Hop = 10 }, b with { Hop = 11 }], RelayHopChain.IncrementForClient([a with { Hop = 9 }, b with { Hop = 10 }]));
    }

    [Fact]
    public void CarriedSessionSizesUseHopCostChannelPrefixAndDataOverhead()
    {
        Assert.Equal(new CarriedSizesResult(1378, 1343), CarriedSessionSizes.ForHop(0));
        Assert.Equal(new CarriedSizesResult(1378, 1343), CarriedSessionSizes.ForHop(1452));
        Assert.Equal(new CarriedSizesResult(1226, 1191), CarriedSessionSizes.ForHop(1300));
        Assert.Equal(2, CarriedSessionSizes.CarriedOverhead);
        Assert.Equal(72, CarriedSessionSizes.HopCost);
        Assert.Equal(35, CarriedSessionSizes.CryptoOverhead + CarriedSessionSizes.DataHeaderLength);
    }
}
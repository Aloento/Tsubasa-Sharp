using TsubasaSharp.Padding;
using Xunit;

namespace TsubasaSharp.Padding.Tests;

public sealed class PaddingSessionTests
{
    [Fact]
    public void Mtu_PadsFirstWrite_ThenBudgetRejectionStopsWithoutPartialSpend()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(
            mtu: 1200,
            small: 200,
            window: 2,
            budget: 2000,
            padIdle: true,
            earlyEnd: true));

        AssertDecision(
            session.ConsiderWrite(100),
            PaddingDecisionKind.Padded,
            original: 100,
            result: 1200,
            padding: 1100,
            writeIndex: 1,
            isIdle: false);

        AssertDecision(
            session.ConsiderIdleKeepalive(50),
            PaddingDecisionKind.BudgetRejected,
            original: 50,
            result: 50,
            padding: 0,
            writeIndex: 1,
            isIdle: true);

        Assert.False(session.IsEnabled);
        PaddingStats stats = session.GetStats();
        Assert.Equal(1, stats.WritesObserved);
        Assert.Equal(1, stats.IdleKeepalivesObserved);
        Assert.Equal(1, stats.PaddedRecords);
        Assert.Equal(0, stats.EarlyEndedEvents);
        Assert.Equal(0, stats.OverflowEvents);
        Assert.Equal(1, stats.BudgetRejections);
        Assert.Equal(150, stats.OriginalBytes);
        Assert.Equal(1100, stats.PaddingBytes);
        Assert.Equal(900, stats.RemainingBudgetBytes);
        Assert.Equal(PaddingStopReason.BudgetExhausted, stats.StopReason);
        Assert.Equal(1250, stats.PlannedOutputBytes);
        Assert.Equal(1100.0 / 150.0, stats.OverheadRatio!.Value, 12);

        AssertDecision(
            session.ConsiderWrite(10),
            PaddingDecisionKind.Disabled,
            original: 10,
            result: 10,
            padding: 0,
            writeIndex: 1,
            isIdle: false);
        AssertDecision(
            session.ConsiderIdleKeepalive(10),
            PaddingDecisionKind.Disabled,
            original: 10,
            result: 10,
            padding: 0,
            writeIndex: 1,
            isIdle: true);
        Assert.Equal(stats, session.GetStats());
    }

    [Fact]
    public void ExactBudgetSpend_StopsImmediatelyAfterPaddedDecision()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 5, budget: 500));

        PaddingDecision first = session.ConsiderWrite(12);
        AssertDecision(first, PaddingDecisionKind.Padded, 12, 512, 500, 1, false);
        Assert.False(session.IsEnabled);

        PaddingStats stats = session.GetStats();
        Assert.Equal(0, stats.RemainingBudgetBytes);
        Assert.Equal(1, stats.PaddedRecords);
        Assert.Equal(0, stats.BudgetRejections);
        Assert.Equal(PaddingStopReason.BudgetExhausted, stats.StopReason);

        PaddingDecision next = session.ConsiderWrite(12);
        Assert.Equal(PaddingDecisionKind.Disabled, next.Kind);
        Assert.Equal(12, next.ResultLength);
        Assert.Equal(0, next.PaddingBytes);
        Assert.Equal(stats, session.GetStats());
    }

    [Fact]
    public void BudgetTooSmall_RejectsFirstEligibleWrite_AndPreservesUnspentBudget()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 3, budget: 100));

        PaddingDecision decision = session.ConsiderWrite(10);
        AssertDecision(decision, PaddingDecisionKind.BudgetRejected, 10, 10, 0, 1, false);
        Assert.False(session.IsEnabled);

        PaddingStats stats = session.GetStats();
        Assert.Equal(100, stats.RemainingBudgetBytes);
        Assert.Equal(0, stats.PaddingBytes);
        Assert.Equal(0, stats.PaddedRecords);
        Assert.Equal(1, stats.BudgetRejections);
        Assert.Equal(10, stats.OriginalBytes);
        Assert.Equal(PaddingStopReason.BudgetExhausted, stats.StopReason);
        Assert.Equal(PaddingDecisionKind.Disabled, session.ConsiderWrite(10).Kind);
    }

    [Fact]
    public void WriteWindow_CountsOrdinals_WhileIdleKeepalivesAreExempt()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 2, budget: 5000));

        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.Padded, 10, 512, 502, 1, false);
        AssertDecision(session.ConsiderWrite(20), PaddingDecisionKind.Padded, 20, 512, 492, 2, false);
        AssertDecision(session.ConsiderWrite(30), PaddingDecisionKind.SkippedWriteLimit, 30, 30, 0, 3, false);
        AssertDecision(session.ConsiderWrite(40), PaddingDecisionKind.SkippedWriteLimit, 40, 40, 0, 4, false);
        AssertDecision(session.ConsiderIdleKeepalive(5), PaddingDecisionKind.Padded, 5, 512, 507, 4, true);
        AssertDecision(session.ConsiderIdleKeepalive(6), PaddingDecisionKind.Padded, 6, 512, 506, 4, true);

        PaddingStats stats = session.GetStats();
        Assert.Equal(4, stats.WritesObserved);
        Assert.Equal(2, stats.IdleKeepalivesObserved);
        Assert.Equal(4, stats.PaddedRecords);
        Assert.Equal(2007, stats.PaddingBytes);
        Assert.Equal(2993, stats.RemainingBudgetBytes);
        Assert.Equal(10 + 20 + 30 + 40 + 5 + 6, stats.OriginalBytes);
    }

    [Fact]
    public void SmallWriteThreshold_SkipsLargeWrites_ButStillCountsThemInWindow()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 3, budget: 1000));

        AssertDecision(session.ConsiderWrite(201), PaddingDecisionKind.SkippedLargeWrite, 201, 201, 0, 1, false);
        AssertDecision(session.ConsiderWrite(200), PaddingDecisionKind.Padded, 200, 512, 312, 2, false);
        AssertDecision(session.ConsiderIdleKeepalive(201), PaddingDecisionKind.SkippedLargeWrite, 201, 201, 0, 2, true);
        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.Padded, 10, 512, 502, 3, false);
        AssertDecision(session.ConsiderWrite(20), PaddingDecisionKind.SkippedWriteLimit, 20, 20, 0, 4, false);
        AssertDecision(session.ConsiderIdleKeepalive(0), PaddingDecisionKind.BudgetRejected, 0, 0, 0, 4, true);

        PaddingStats stats = session.GetStats();
        Assert.Equal(4, stats.WritesObserved);
        Assert.Equal(2, stats.IdleKeepalivesObserved);
        Assert.Equal(2, stats.PaddedRecords);
        Assert.Equal(1, stats.BudgetRejections);
        Assert.Equal(814, stats.PaddingBytes);
        Assert.Equal(186, stats.RemainingBudgetBytes);
        Assert.Equal(201 + 200 + 201 + 10 + 20 + 0, stats.OriginalBytes);
        Assert.False(session.IsEnabled);
        Assert.Equal(PaddingStopReason.BudgetExhausted, stats.StopReason);
    }

    [Fact]
    public void EarlyEndOnDataExhausted_IsPerWriteAndCountsTowardWindow()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 2, budget: 2000, earlyEnd: true));

        PaddingDecision early = session.ConsiderWrite(10, dataExhausted: true);
        AssertDecision(early, PaddingDecisionKind.EarlyEnded, 10, 10, 0, 1, false);
        Assert.True(session.IsEnabled);
        PaddingStats afterEarly = session.GetStats();
        Assert.Equal(1, afterEarly.EarlyEndedEvents);
        Assert.Equal(0, afterEarly.PaddingBytes);
        Assert.Equal(2000, afterEarly.RemainingBudgetBytes);
        Assert.Equal(1, afterEarly.WritesObserved);

        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.Padded, 10, 512, 502, 2, false);
        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.SkippedWriteLimit, 10, 10, 0, 3, false);

        var ignoreFlag = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 2, budget: 2000, earlyEnd: false));
        AssertDecision(ignoreFlag.ConsiderWrite(10, dataExhausted: true), PaddingDecisionKind.Padded, 10, 512, 502, 1, false);
        Assert.Equal(0, ignoreFlag.GetStats().EarlyEndedEvents);
    }

    [Fact]
    public void AlreadyAlignedAndOverflow_DoNotSpendBudget_AndSessionContinues()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 600, window: 5, budget: 1000));

        AssertDecision(session.ConsiderWrite(512), PaddingDecisionKind.AlreadyAligned, 512, 512, 0, 1, false);
        AssertDecision(session.ConsiderWrite(513), PaddingDecisionKind.Overflow, 513, 513, 0, 2, false);
        AssertDecision(session.ConsiderWrite(601), PaddingDecisionKind.SkippedLargeWrite, 601, 601, 0, 3, false);
        AssertDecision(session.ConsiderIdleKeepalive(513), PaddingDecisionKind.Overflow, 513, 513, 0, 3, true);
        AssertDecision(session.ConsiderIdleKeepalive(512), PaddingDecisionKind.AlreadyAligned, 512, 512, 0, 3, true);
        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.Padded, 10, 512, 502, 4, false);

        PaddingStats stats = session.GetStats();
        Assert.Equal(4, stats.WritesObserved);
        Assert.Equal(2, stats.IdleKeepalivesObserved);
        Assert.Equal(1, stats.PaddedRecords);
        Assert.Equal(2, stats.OverflowEvents);
        Assert.Equal(502, stats.PaddingBytes);
        Assert.Equal(498, stats.RemainingBudgetBytes);
        Assert.Equal(PaddingStopReason.None, stats.StopReason);
        Assert.True(session.IsEnabled);
        Assert.Equal(512 + 513 + 601 + 513 + 512 + 10, stats.OriginalBytes);
    }

    [Fact]
    public void IdlePaddingCanBeDisabled_WithoutAffectingDataWrites()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 2, budget: 1000, padIdle: false));

        AssertDecision(session.ConsiderIdleKeepalive(10), PaddingDecisionKind.SkippedIdleNotPadded, 10, 10, 0, 0, true);
        Assert.Equal(0, session.GetStats().WritesObserved);
        Assert.Equal(1, session.GetStats().IdleKeepalivesObserved);
        Assert.True(session.IsEnabled);

        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.Padded, 10, 512, 502, 1, false);
        AssertDecision(session.ConsiderIdleKeepalive(10), PaddingDecisionKind.SkippedIdleNotPadded, 10, 10, 0, 1, true);

        PaddingStats stats = session.GetStats();
        Assert.Equal(1, stats.WritesObserved);
        Assert.Equal(2, stats.IdleKeepalivesObserved);
        Assert.Equal(1, stats.PaddedRecords);
        Assert.Equal(502, stats.PaddingBytes);
        Assert.Equal(30, stats.OriginalBytes);
        Assert.Equal(498, stats.RemainingBudgetBytes);
    }

    [Fact]
    public void Buckets_SelectSmallestFittingBucket_AndRecordOverflowAndIdle()
    {
        var session = new PaddingSession(PaddingPolicyTests.BucketPolicy(
            buckets: new[] { 256, 512, 1024 },
            small: 1400,
            window: 20,
            budget: 100000));

        AssertDecision(session.ConsiderWrite(0), PaddingDecisionKind.Padded, 0, 256, 256, 1, false);
        Assert.Null(session.GetStats().OverheadRatio);
        Assert.Equal(256, session.GetStats().PlannedOutputBytes);

        AssertDecision(session.ConsiderWrite(1), PaddingDecisionKind.Padded, 1, 256, 255, 2, false);
        AssertDecision(session.ConsiderWrite(256), PaddingDecisionKind.AlreadyAligned, 256, 256, 0, 3, false);
        AssertDecision(session.ConsiderWrite(257), PaddingDecisionKind.Padded, 257, 512, 255, 4, false);
        AssertDecision(session.ConsiderWrite(512), PaddingDecisionKind.AlreadyAligned, 512, 512, 0, 5, false);
        AssertDecision(session.ConsiderWrite(513), PaddingDecisionKind.Padded, 513, 1024, 511, 6, false);
        AssertDecision(session.ConsiderWrite(1024), PaddingDecisionKind.AlreadyAligned, 1024, 1024, 0, 7, false);
        AssertDecision(session.ConsiderWrite(1100), PaddingDecisionKind.Overflow, 1100, 1100, 0, 8, false);
        AssertDecision(session.ConsiderWrite(1401), PaddingDecisionKind.SkippedLargeWrite, 1401, 1401, 0, 9, false);
        AssertDecision(session.ConsiderIdleKeepalive(100), PaddingDecisionKind.Padded, 100, 256, 156, 9, true);
        AssertDecision(session.ConsiderIdleKeepalive(1025), PaddingDecisionKind.Overflow, 1025, 1025, 0, 9, true);

        PaddingStats stats = session.GetStats();
        Assert.Equal(9, stats.WritesObserved);
        Assert.Equal(2, stats.IdleKeepalivesObserved);
        Assert.Equal(5, stats.PaddedRecords);
        Assert.Equal(2, stats.OverflowEvents);
        Assert.Equal(0, stats.BudgetRejections);
        Assert.Equal(0, stats.EarlyEndedEvents);
        Assert.Equal(256 + 255 + 255 + 511 + 156, stats.PaddingBytes);
        Assert.Equal(6189, stats.OriginalBytes);
        Assert.Equal(1433, stats.PaddingBytes);
        Assert.Equal(100000 - 1433, stats.RemainingBudgetBytes);
        Assert.Equal(1433.0 / 6189.0, stats.OverheadRatio!.Value, 12);
        Assert.Equal(PaddingStopReason.None, stats.StopReason);
        Assert.True(session.IsEnabled);
    }

    [Fact]
    public void Buckets_ZeroBudget_RejectsWithoutSpending()
    {
        var session = new PaddingSession(PaddingPolicyTests.BucketPolicy(
            buckets: new[] { 128, 256 },
            small: 256,
            window: 5,
            budget: 0));

        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.BudgetRejected, 10, 10, 0, 1, false);
        PaddingStats stats = session.GetStats();
        Assert.Equal(0, stats.RemainingBudgetBytes);
        Assert.Equal(0, stats.PaddingBytes);
        Assert.Equal(1, stats.BudgetRejections);
        Assert.Equal(PaddingStopReason.BudgetExhausted, stats.StopReason);
        Assert.Equal(PaddingDecisionKind.Disabled, session.ConsiderWrite(10).Kind);
    }

    [Fact]
    public void Disable_IsIdempotentAndFirstReasonWins()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(budget: 10000));
        Assert.True(session.IsEnabled);
        AssertDecision(session.ConsiderWrite(10), PaddingDecisionKind.Padded, 10, 512, 502, 1, false);

        Assert.True(session.Disable(PaddingStopReason.ServerDisabled));
        Assert.False(session.IsEnabled);
        Assert.False(session.Disable(PaddingStopReason.ThroughputRegression));
        Assert.Equal(PaddingStopReason.ServerDisabled, session.GetStats().StopReason);

        PaddingStats stopped = session.GetStats();
        Assert.Equal(PaddingDecisionKind.Disabled, session.ConsiderWrite(10).Kind);
        Assert.Equal(PaddingDecisionKind.Disabled, session.ConsiderIdleKeepalive(10).Kind);
        Assert.Equal(stopped, session.GetStats());

        var regression = new PaddingSession(PaddingPolicyTests.MtuPolicy(budget: 10000));
        Assert.True(regression.Disable(PaddingStopReason.ThroughputRegression));
        Assert.Equal(PaddingStopReason.ThroughputRegression, regression.GetStats().StopReason);
        Assert.Equal(PaddingDecisionKind.Disabled, regression.ConsiderWrite(10).Kind);

        var none = new PaddingSession(PaddingPolicyTests.MtuPolicy(budget: 10000));
        Assert.Throws<ArgumentOutOfRangeException>(() => none.Disable(PaddingStopReason.None));
        Assert.True(none.IsEnabled);
        Assert.Equal(PaddingDecisionKind.Padded, none.ConsiderWrite(10).Kind);
    }

    [Fact]
    public void StatsSnapshots_AreImmutable()
    {
        var session = new PaddingSession(PaddingPolicyTests.MtuPolicy(mtu: 512, small: 200, window: 5, budget: 5000));
        Assert.Equal(PaddedDecision(10, 512, 502, 1), session.ConsiderWrite(10));
        PaddingStats snapshot = session.GetStats();

        Assert.Equal(PaddedDecision(10, 512, 502, 2), session.ConsiderWrite(10));
        Assert.Equal(1, snapshot.PaddedRecords);
        Assert.Equal(1004, session.GetStats().PaddingBytes);
        Assert.Equal(3996, session.GetStats().RemainingBudgetBytes);
        Assert.NotEqual(snapshot, session.GetStats());
    }

    [Fact]
    public void RandomizedSessions_PreserveBudgetAndLengthInvariants()
    {
        var rng = new Random(20261224);
        for (int sample = 0; sample < 60; sample++)
        {
            PaddingPolicy policy;
            if (rng.Next(2) == 0)
            {
                int mtu = rng.Next(1, 1400);
                policy = PaddingPolicyTests.MtuPolicy(
                    mtu: mtu,
                    small: rng.Next(0, 1600),
                    window: rng.Next(0, 12),
                    budget: rng.Next(0, 5000),
                    padIdle: rng.Next(2) == 0,
                    earlyEnd: rng.Next(2) == 0);
            }
            else
            {
                policy = PaddingPolicyTests.BucketPolicy(
                    buckets: new[] { 64, 128, 256, 512 },
                    small: rng.Next(0, 700),
                    window: rng.Next(0, 12),
                    budget: rng.Next(0, 5000),
                    padIdle: rng.Next(2) == 0,
                    earlyEnd: rng.Next(2) == 0);
            }

            var session = new PaddingSession(policy);
            for (int step = 0; step < 120; step++)
            {
                bool stoppedBefore = !session.IsEnabled;
                PaddingStats before = session.GetStats();
                bool idleCall = rng.Next(4) == 0;
                int length = rng.Next(0, 1800);
                bool exhausted = rng.Next(5) == 0;
                PaddingDecision decision = idleCall
                    ? session.ConsiderIdleKeepalive(length)
                    : session.ConsiderWrite(length, exhausted);

                Assert.Equal(length, decision.OriginalLength);
                Assert.Equal(length + decision.PaddingBytes, decision.ResultLength);
                Assert.True(decision.PaddingBytes >= 0);
                Assert.Equal(idleCall, decision.IsIdleKeepalive);
                Assert.Equal(policy.Version, decision.PolicyVersion);

                PaddingStats after = session.GetStats();
                if (stoppedBefore)
                {
                    Assert.Equal(PaddingDecisionKind.Disabled, decision.Kind);
                    Assert.Equal(0, decision.PaddingBytes);
                    Assert.Equal(before, after);
                }
                else
                {
                    if (idleCall)
                    {
                        Assert.Equal(before.WritesObserved, after.WritesObserved);
                        Assert.Equal(before.IdleKeepalivesObserved + 1, after.IdleKeepalivesObserved);
                    }
                    else
                    {
                        Assert.Equal(before.WritesObserved + 1, after.WritesObserved);
                        Assert.Equal(before.IdleKeepalivesObserved, after.IdleKeepalivesObserved);
                    }

                    Assert.Equal(before.OriginalBytes + length, after.OriginalBytes);
                    if (decision.Kind == PaddingDecisionKind.Padded)
                    {
                        Assert.True(decision.PaddingBytes > 0);
                        Assert.Equal(before.PaddedRecords + 1, after.PaddedRecords);
                        Assert.Equal(before.PaddingBytes + decision.PaddingBytes, after.PaddingBytes);
                        Assert.Equal(before.RemainingBudgetBytes - decision.PaddingBytes, after.RemainingBudgetBytes);
                    }
                    else
                    {
                        Assert.Equal(0, decision.PaddingBytes);
                        Assert.Equal(before.PaddedRecords, after.PaddedRecords);
                        Assert.Equal(before.PaddingBytes, after.PaddingBytes);
                        Assert.Equal(before.RemainingBudgetBytes, after.RemainingBudgetBytes);
                    }
                }

                Assert.Equal(policy.ByteBudget, after.RemainingBudgetBytes + after.PaddingBytes);
                Assert.Equal(after.OriginalBytes + after.PaddingBytes, after.PlannedOutputBytes);
            }
        }
    }

    private static void AssertDecision(
        PaddingDecision actual,
        PaddingDecisionKind kind,
        int original,
        int result,
        int padding,
        long writeIndex,
        bool isIdle)
    {
        Assert.Equal(kind, actual.Kind);
        Assert.Equal(original, actual.OriginalLength);
        Assert.Equal(result, actual.ResultLength);
        Assert.Equal(padding, actual.PaddingBytes);
        Assert.Equal(writeIndex, actual.WriteIndex);
        Assert.Equal(isIdle, actual.IsIdleKeepalive);
        Assert.Equal(1, actual.PolicyVersion);
    }

    private static PaddingDecision PaddedDecision(int original, int result, int padding, long writeIndex) => new(
        original,
        result,
        padding,
        PaddingDecisionKind.Padded,
        writeIndex,
        PaddingPolicy.CurrentVersion,
        false);
}

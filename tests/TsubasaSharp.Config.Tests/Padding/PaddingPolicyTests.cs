using TsubasaSharp.Padding;
using Xunit;

namespace TsubasaSharp.Padding.Tests;

public sealed class PaddingPolicyTests
{
    internal static PaddingPolicy MtuPolicy(
        int mtu = 512,
        int small = 200,
        int window = 5,
        long budget = 10000,
        bool padIdle = true,
        bool earlyEnd = false) => new()
    {
        Version = PaddingPolicy.CurrentVersion,
        TargetMode = PaddingTargetMode.Mtu,
        MtuBytes = mtu,
        Buckets = Array.Empty<int>(),
        SmallWriteMaxBytes = small,
        MaxConsideredWrites = window,
        ByteBudget = budget,
        PadIdleKeepalives = padIdle,
        EarlyEndOnDataExhausted = earlyEnd,
    };

    internal static PaddingPolicy BucketPolicy(
        IReadOnlyList<int>? buckets = null,
        int small = 1400,
        int window = 20,
        long budget = 100000,
        bool padIdle = true,
        bool earlyEnd = false) => new()
    {
        Version = PaddingPolicy.CurrentVersion,
        TargetMode = PaddingTargetMode.Buckets,
        MtuBytes = 0,
        Buckets = buckets ?? new[] { 256, 512, 1024 },
        SmallWriteMaxBytes = small,
        MaxConsideredWrites = window,
        ByteBudget = budget,
        PadIdleKeepalives = padIdle,
        EarlyEndOnDataExhausted = earlyEnd,
    };

    [Fact]
    public void ValidMtuAndBucketPolicies_Pass()
    {
        Assert.True(PaddingPolicyValidator.Validate(MtuPolicy()).IsValid);
        Assert.True(PaddingPolicyValidator.Validate(MtuPolicy(mtu: 65507, small: 65507)).IsValid);
        Assert.True(PaddingPolicyValidator.Validate(MtuPolicy(mtu: 1, small: 0, window: 0, budget: 0)).IsValid);
        Assert.True(PaddingPolicyValidator.Validate(MtuPolicy() with { Buckets = null }).IsValid);
        Assert.True(PaddingPolicyValidator.Validate(BucketPolicy(buckets: new[] { 1, 65507 })).IsValid);
        Assert.True(PaddingPolicyValidator.Validate(BucketPolicy(buckets: new[] { 512 }, small: 65507, window: 0, budget: 0)).IsValid);
    }

    [Fact]
    public void VersionAndTargetMode_AreValidated()
    {
        AssertViolation(MtuPolicy() with { Version = 2 }, "E_PADDING_VERSION_UNSUPPORTED", "$.version");
        AssertViolation(MtuPolicy() with { Version = 0 }, "E_PADDING_VERSION_UNSUPPORTED", "$.version");
        AssertViolation(
            MtuPolicy() with { TargetMode = (PaddingTargetMode)99 },
            "E_PADDING_TARGET_MODE_UNSUPPORTED",
            "$.targetMode");

        foreach (int mtu in new[] { -1, 0, 65508 })
        {
            AssertViolation(MtuPolicy(mtu: mtu), "E_PADDING_MTU_RANGE", "$.mtuBytes");
        }

        AssertViolation(
            MtuPolicy() with { Buckets = new[] { 256, 512 } },
            "E_PADDING_BUCKETS_UNEXPECTED",
            "$.buckets");
        AssertViolation(
            BucketPolicy() with { MtuBytes = 512 },
            "E_PADDING_MTU_UNEXPECTED",
            "$.mtuBytes");
        AssertViolation(
            BucketPolicy(buckets: Array.Empty<int>()),
            "E_PADDING_BUCKETS_REQUIRED",
            "$.buckets");
        AssertViolation(
            BucketPolicy(buckets: null) with { Buckets = null },
            "E_PADDING_BUCKETS_REQUIRED",
            "$.buckets");
    }

    [Fact]
    public void BucketRangeAndOrder_ReportIndexedPaths()
    {
        AssertViolation(
            BucketPolicy(buckets: new[] { 0, 512 }),
            "E_PADDING_BUCKET_RANGE",
            "$.buckets[0]");
        AssertViolation(
            BucketPolicy(buckets: new[] { 512, 65508 }),
            "E_PADDING_BUCKET_RANGE",
            "$.buckets[1]");
        AssertViolation(
            BucketPolicy(buckets: new[] { 512, 512 }),
            "E_PADDING_BUCKET_ORDER",
            "$.buckets[1]");
        AssertViolation(
            BucketPolicy(buckets: new[] { 256, 128, 512 }),
            "E_PADDING_BUCKET_ORDER",
            "$.buckets[1]");
        AssertViolation(
            BucketPolicy(buckets: new[] { 300, 512, 512, 1024 }),
            "E_PADDING_BUCKET_ORDER",
            "$.buckets[2]");
    }

    [Fact]
    public void NumericBounds_AreValidated()
    {
        AssertViolation(MtuPolicy(small: -1), "E_PADDING_SMALL_WRITE_RANGE", "$.smallWriteMaxBytes");
        AssertViolation(MtuPolicy(small: 65508), "E_PADDING_SMALL_WRITE_RANGE", "$.smallWriteMaxBytes");
        AssertViolation(MtuPolicy(window: -1), "E_PADDING_WRITE_WINDOW_RANGE", "$.maxConsideredWrites");
        AssertViolation(MtuPolicy(budget: -1), "E_PADDING_BUDGET_RANGE", "$.byteBudget");

        PaddingPolicy multiple = MtuPolicy(small: -1, window: -1, budget: -1) with { Version = 2 };
        PaddingPolicyValidationResult result = PaddingPolicyValidator.Validate(multiple);
        Assert.False(result.IsValid);
        string[] codes = result.Violations.Select(static v => v.Code).ToArray();
        Assert.Contains("E_PADDING_VERSION_UNSUPPORTED", codes);
        Assert.Contains("E_PADDING_SMALL_WRITE_RANGE", codes);
        Assert.Contains("E_PADDING_WRITE_WINDOW_RANGE", codes);
        Assert.Contains("E_PADDING_BUDGET_RANGE", codes);
    }

    [Fact]
    public void SessionConstructor_RejectsInvalidPolicyWithAllViolations()
    {
        PaddingPolicy invalid = MtuPolicy(mtu: 0, small: -1, budget: -1);
        PaddingPolicyException exception = Assert.Throws<PaddingPolicyException>(() => new PaddingSession(invalid));
        Assert.Equal(3, exception.Violations.Count);
        Assert.Contains(exception.Violations, v => v.Code == "E_PADDING_MTU_RANGE");
        Assert.Contains(exception.Violations, v => v.Code == "E_PADDING_SMALL_WRITE_RANGE");
        Assert.Contains(exception.Violations, v => v.Code == "E_PADDING_BUDGET_RANGE");
        Assert.Contains("E_PADDING_MTU_RANGE", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionCopiesBucketListFromCallerMutation()
    {
        var buckets = new List<int> { 64, 128 };
        var session = new PaddingSession(BucketPolicy(buckets: buckets, small: 200, window: 5, budget: 10000));
        buckets[0] = 1;
        buckets[1] = 2;

        PaddingDecision decision = session.ConsiderWrite(10);
        Assert.Equal(PaddingDecisionKind.Padded, decision.Kind);
        Assert.Equal(64, decision.ResultLength);
        Assert.Equal(54, decision.PaddingBytes);
    }

    [Fact]
    public void SessionRejectsNegativeLengthsWithoutChangingState()
    {
        var session = new PaddingSession(MtuPolicy());
        Assert.Throws<ArgumentOutOfRangeException>(() => session.ConsiderWrite(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.ConsiderIdleKeepalive(-1));
        Assert.Equal(0, session.GetStats().WritesObserved);
        Assert.Equal(0, session.GetStats().IdleKeepalivesObserved);
        Assert.Equal(0, session.GetStats().OriginalBytes);
        Assert.True(session.IsEnabled);
        Assert.Equal(PaddingDecisionKind.Padded, session.ConsiderWrite(10).Kind);
    }

    private static void AssertViolation(PaddingPolicy policy, string code, string path)
    {
        PaddingPolicyValidationResult result = PaddingPolicyValidator.Validate(policy);
        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Code == code && v.Path == path);
    }
}

namespace TsubasaSharp.Padding;

/// <summary>设计切片中的目标选择方式：固定 MTU，或从给定长度桶中取最小可容纳桶。</summary>
public enum PaddingTargetMode
{
    Mtu = 0,
    Buckets = 1,
}

/// <summary>
/// 独立的会话填充预算策略（设计版本 1）。这些参数不是协议线上的 capability 编码，
/// 也不声称与上游 padding 参数兼容；本库不提供默认档，所有数值必须由调用者显式给出。
/// </summary>
public sealed record PaddingPolicy
{
    public const int CurrentVersion = 1;

    /// <summary>本设计切片的策略版本，目前仅支持 1。</summary>
    public required int Version { get; init; }

    public required PaddingTargetMode TargetMode { get; init; }

    /// <summary>MTU 模式的输出目标长度（1..65507）；Buckets 模式必须为 0。</summary>
    public required int MtuBytes { get; init; }

    /// <summary>Buckets 模式严格递增的目标长度（1..65507）；MTU 模式必须为空。</summary>
    public IReadOnlyList<int>? Buckets { get; init; }

    /// <summary>仅对长度不超过此阈值的原始写入/空闲心跳规划填充。</summary>
    public required int SmallWriteMaxBytes { get; init; }

    /// <summary>只考虑前 N 次数据写入（按写入序号，而非成功填充次数）；空闲心跳不受此窗口限制。</summary>
    public required int MaxConsideredWrites { get; init; }

    /// <summary>整个会话允许新增的填充字节总预算。</summary>
    public required long ByteBudget { get; init; }

    public required bool PadIdleKeepalives { get; init; }

    /// <summary>写入调用给出 dataExhausted=true 时，对该次写入放弃填充（不结束会话）。</summary>
    public required bool EarlyEndOnDataExhausted { get; init; }
}

/// <summary>本次调用对输出长度的规划结果；不携带任何载荷字节。</summary>
public sealed record PaddingDecision(
    int OriginalLength,
    int ResultLength,
    int PaddingBytes,
    PaddingDecisionKind Kind,
    long WriteIndex,
    int PolicyVersion,
    bool IsIdleKeepalive);

public enum PaddingDecisionKind
{
    Disabled = 0,
    Padded = 1,
    AlreadyAligned = 2,
    SkippedLargeWrite = 3,
    SkippedWriteLimit = 4,
    SkippedIdleNotPadded = 5,
    EarlyEnded = 6,
    Overflow = 7,
    BudgetRejected = 8,
}

public enum PaddingStopReason
{
    None = 0,
    BudgetExhausted = 1,
    ThroughputRegression = 2,
    ServerDisabled = 3,
}

/// <summary>会话累计快照；OriginalBytes 包含被跳过/超限的已观察长度，但不含停止后的调用。</summary>
public sealed record PaddingStats(
    long WritesObserved,
    long IdleKeepalivesObserved,
    long PaddedRecords,
    long EarlyEndedEvents,
    long OverflowEvents,
    long BudgetRejections,
    long OriginalBytes,
    long PaddingBytes,
    long RemainingBudgetBytes,
    PaddingStopReason StopReason)
{
    public long PlannedOutputBytes => OriginalBytes + PaddingBytes;

    public double? OverheadRatio => OriginalBytes == 0 ? null : (double)PaddingBytes / OriginalBytes;
}

public sealed record PaddingPolicyViolation(string Code, string Path, string Message);

public sealed record PaddingPolicyValidationResult(IReadOnlyList<PaddingPolicyViolation> Violations)
{
    public bool IsValid => Violations.Count == 0;
}

public sealed class PaddingPolicyException : Exception
{
    public PaddingPolicyException(IReadOnlyList<PaddingPolicyViolation> violations)
        : base(Format(violations))
    {
        if (violations.Count == 0)
        {
            throw new ArgumentException("至少需要一条违反项。", nameof(violations));
        }

        Violations = violations;
    }

    public IReadOnlyList<PaddingPolicyViolation> Violations { get; }

    private static string Format(IReadOnlyList<PaddingPolicyViolation> violations) =>
        string.Join(
            "; ",
            violations.Select(static v => $"error[{v.Code}] {v.Path}: {v.Message}"));
}

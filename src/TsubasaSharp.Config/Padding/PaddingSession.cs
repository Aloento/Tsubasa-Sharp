namespace TsubasaSharp.Padding;

/// <summary>
/// 只规划“原始长度 → 输出长度”的单线程会话状态机。它不接收载荷、不产生填充字节、
/// 不接触 AEAD、不修改任何帧；填充只体现在输出长度与预算计数里。线程安全由调用者负责。
/// </summary>
public sealed class PaddingSession
{
    private readonly PaddingPolicy _policy;
    private readonly int[] _buckets;
    private long _remainingBudget;
    private long _writeIndex;
    private PaddingStopReason _stopReason;

    public PaddingSession(PaddingPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        PaddingPolicyValidationResult validation = PaddingPolicyValidator.Validate(policy);
        if (!validation.IsValid)
        {
            throw new PaddingPolicyException(validation.Violations);
        }

        _buckets = policy.Buckets?.ToArray() ?? Array.Empty<int>();
        _policy = policy with { Buckets = _buckets }; // 复制可变输入列表，隔离调用者后续修改
        _remainingBudget = policy.ByteBudget;
    }

    public int PolicyVersion => _policy.Version;
    public bool IsEnabled => _stopReason == PaddingStopReason.None;

    /// <summary>
    /// 观察一次数据写入。每次调用（即使跳过/未对齐/溢出）都推进 1-based 写入序号；
    /// 会话停止后的调用不再改变计数。dataExhausted 仅在策略允许时令本次写入提前结束（不结束会话）。
    /// </summary>
    public PaddingDecision ConsiderWrite(int length, bool dataExhausted = false)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "写入长度不得为负数。");
        }

        if (_stopReason != PaddingStopReason.None)
        {
            return Decision(length, length, 0, PaddingDecisionKind.Disabled, isIdle: false);
        }

        _writeIndex++;
        if (dataExhausted && _policy.EarlyEndOnDataExhausted)
        {
            return Decision(length, length, 0, PaddingDecisionKind.EarlyEnded, isIdle: false);
        }

        if (_writeIndex > _policy.MaxConsideredWrites)
        {
            return Decision(length, length, 0, PaddingDecisionKind.SkippedWriteLimit, isIdle: false);
        }

        if (length > _policy.SmallWriteMaxBytes)
        {
            return Decision(length, length, 0, PaddingDecisionKind.SkippedLargeWrite, isIdle: false);
        }

        return Plan(length, isIdle: false);
    }

    /// <summary>
    /// 观察一次空闲心跳。空闲心跳不推进写入序号、不受 MaxConsideredWrites 限制，
    /// 但同样受小写入阈值、目标可达性、ByteBudget 与会话停止状态约束。
    /// </summary>
    public PaddingDecision ConsiderIdleKeepalive(int length)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "心跳长度不得为负数。");
        }

        if (_stopReason != PaddingStopReason.None)
        {
            return Decision(length, length, 0, PaddingDecisionKind.Disabled, isIdle: true);
        }

        if (!_policy.PadIdleKeepalives)
        {
            return Decision(length, length, 0, PaddingDecisionKind.SkippedIdleNotPadded, isIdle: true);
        }

        if (length > _policy.SmallWriteMaxBytes)
        {
            return Decision(length, length, 0, PaddingDecisionKind.SkippedLargeWrite, isIdle: true);
        }

        return Plan(length, isIdle: true);
    }

    /// <summary>
    /// 本地停止钩子：服务端关闭（服务端会话策略的未来接线）或检测到吞吐回退时调用。
    /// 只终止本地规划，不发送协议消息；第一次停止原因生效，后续调用幂等。
    /// </summary>
    public bool Disable(PaddingStopReason reason)
    {
        if (reason == PaddingStopReason.None)
        {
            throw new ArgumentOutOfRangeException(nameof(reason), "停止原因不能为 None。");
        }

        if (_stopReason != PaddingStopReason.None)
        {
            return false;
        }

        _stopReason = reason;
        return true;
    }

    public PaddingStats GetStats() => new(
        WritesObserved: _writeIndex,
        IdleKeepalivesObserved: _idleKeepalivesObserved,
        PaddedRecords: _paddedRecords,
        EarlyEndedEvents: _earlyEndedEvents,
        OverflowEvents: _overflowEvents,
        BudgetRejections: _budgetRejections,
        OriginalBytes: _originalBytes,
        PaddingBytes: _paddingBytes,
        RemainingBudgetBytes: _remainingBudget,
        StopReason: _stopReason);

    private PaddingDecision Plan(int length, bool isIdle)
    {
        int? target = SelectTarget(length);
        if (target is null)
        {
            _overflowEvents++;
            return Decision(length, length, 0, PaddingDecisionKind.Overflow, isIdle);
        }

        if (target.Value == length)
        {
            return Decision(length, length, 0, PaddingDecisionKind.AlreadyAligned, isIdle);
        }

        int paddingBytes = target.Value - length;
        if (paddingBytes > _remainingBudget)
        {
            _budgetRejections++;
            _stopReason = PaddingStopReason.BudgetExhausted;
            return Decision(length, length, 0, PaddingDecisionKind.BudgetRejected, isIdle);
        }

        _remainingBudget -= paddingBytes;
        _paddingBytes += paddingBytes;
        _paddedRecords++;
        if (_remainingBudget == 0)
        {
            _stopReason = PaddingStopReason.BudgetExhausted;
        }

        return Decision(length, target.Value, paddingBytes, PaddingDecisionKind.Padded, isIdle);
    }

    private int? SelectTarget(int length)
    {
        if (_policy.TargetMode == PaddingTargetMode.Mtu)
        {
            return length > _policy.MtuBytes ? null : _policy.MtuBytes;
        }

        foreach (int bucket in _buckets)
        {
            if (bucket >= length)
            {
                return bucket;
            }
        }

        return null;
    }

    private PaddingDecision Decision(
        int originalLength,
        int resultLength,
        int paddingBytes,
        PaddingDecisionKind kind,
        bool isIdle)
    {
        if (kind != PaddingDecisionKind.Disabled)
        {
            _originalBytes += originalLength;
        }

        if (isIdle && kind != PaddingDecisionKind.Disabled)
        {
            _idleKeepalivesObserved++;
        }

        if (kind == PaddingDecisionKind.EarlyEnded)
        {
            _earlyEndedEvents++;
        }

        return new PaddingDecision(
            originalLength,
            resultLength,
            paddingBytes,
            kind,
            _writeIndex,
            _policy.Version,
            isIdle);
    }

    private long _idleKeepalivesObserved;
    private long _paddedRecords;
    private long _earlyEndedEvents;
    private long _overflowEvents;
    private long _budgetRejections;
    private long _originalBytes;
    private long _paddingBytes;
}

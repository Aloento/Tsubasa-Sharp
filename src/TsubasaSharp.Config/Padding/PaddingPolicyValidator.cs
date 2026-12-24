namespace TsubasaSharp.Padding;

public static class PaddingPolicyValidator
{
    public const int MaxPayloadBytes = 65507; // 与上游 sizing.MaxUDPPayload 相同；只是长度上界

    public static PaddingPolicyValidationResult Validate(PaddingPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var violations = new List<PaddingPolicyViolation>();

        if (policy.Version != PaddingPolicy.CurrentVersion)
        {
            Add(
                violations,
                "E_PADDING_VERSION_UNSUPPORTED",
                "$.version",
                $"仅支持设计版本 {PaddingPolicy.CurrentVersion}。");
        }

        if (!Enum.IsDefined(policy.TargetMode))
        {
            Add(
                violations,
                "E_PADDING_TARGET_MODE_UNSUPPORTED",
                "$.targetMode",
                "targetMode 仅支持 Mtu 或 Buckets。");
        }
        else if (policy.TargetMode == PaddingTargetMode.Mtu)
        {
            if (policy.MtuBytes is < 1 or > MaxPayloadBytes)
            {
                Add(
                    violations,
                    "E_PADDING_MTU_RANGE",
                    "$.mtuBytes",
                    $"MTU 目标必须在 1–{MaxPayloadBytes} 范围内。");
            }

            if (policy.Buckets is { Count: > 0 })
            {
                Add(
                    violations,
                    "E_PADDING_BUCKETS_UNEXPECTED",
                    "$.buckets",
                    "MTU 模式下 buckets 必须为空或省略。");
            }
        }
        else
        {
            if (policy.MtuBytes != 0)
            {
                Add(
                    violations,
                    "E_PADDING_MTU_UNEXPECTED",
                    "$.mtuBytes",
                    "Buckets 模式下 mtuBytes 必须为 0。");
            }

            ValidateBuckets(violations, policy.Buckets);
        }

        if (policy.SmallWriteMaxBytes is < 0 or > MaxPayloadBytes)
        {
            Add(
                violations,
                "E_PADDING_SMALL_WRITE_RANGE",
                "$.smallWriteMaxBytes",
                $"smallWriteMaxBytes 必须在 0–{MaxPayloadBytes} 范围内（0 仅允许零长度写入）。");
        }

        if (policy.MaxConsideredWrites < 0)
        {
            Add(
                violations,
                "E_PADDING_WRITE_WINDOW_RANGE",
                "$.maxConsideredWrites",
                "maxConsideredWrites 不得为负数（0 表示不考虑任何数据写入）。");
        }

        if (policy.ByteBudget < 0)
        {
            Add(
                violations,
                "E_PADDING_BUDGET_RANGE",
                "$.byteBudget",
                "byteBudget 不得为负数。");
        }

        return new PaddingPolicyValidationResult(violations);
    }

    private static void ValidateBuckets(
        List<PaddingPolicyViolation> violations,
        IReadOnlyList<int>? buckets)
    {
        if (buckets is null || buckets.Count == 0)
        {
            Add(
                violations,
                "E_PADDING_BUCKETS_REQUIRED",
                "$.buckets",
                "Buckets 模式必须至少给出一个长度桶。");
            return;
        }

        for (int i = 0; i < buckets.Count; i++)
        {
            int value = buckets[i];
            string path = $"$.buckets[{i}]";
            if (value is < 1 or > MaxPayloadBytes)
            {
                Add(
                    violations,
                    "E_PADDING_BUCKET_RANGE",
                    path,
                    $"长度桶必须在 1–{MaxPayloadBytes} 范围内。");
            }

            if (i > 0 && value <= buckets[i - 1])
            {
                Add(
                    violations,
                    "E_PADDING_BUCKET_ORDER",
                    path,
                    "长度桶必须严格递增。");
            }
        }
    }

    private static void Add(
        List<PaddingPolicyViolation> violations,
        string code,
        string path,
        string message) =>
        violations.Add(new PaddingPolicyViolation(code, path, message));
}

using BetterGenshinImpact.GameTask.Common.Resin;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;

/// <summary>
/// 地脉花类型「都要」：先刷 1 次藏金之花（摩拉），剩下的次数刷启示之花（经验书）。
/// 这里只做树脂设置的拆分和两次结果的合并，纯计算；实际执行仍由地脉花任务分两次完成。
/// </summary>
public static class LeyLineBothTypes
{
    /// <summary>类型选项的取值。</summary>
    public const string Value = "都要";

    /// <summary>藏金之花。</summary>
    public const string Mora = "藏金之花";

    /// <summary>启示之花。</summary>
    public const string Exp = "启示之花";

    /// <summary>下拉项和设置卡片上的说明文字。</summary>
    public const string Description = "都要：先刷 1 次藏金之花（摩拉），剩下的次数刷启示之花（经验书）。";

    /// <summary>
    /// 第一段（藏金之花）的树脂设置：只领 1 次。
    /// 刷到耗尽、指定次数都改成 1 次；按树脂分别指定时，按使用顺序取第一种还有次数的树脂 1 次。
    /// </summary>
    /// <param name="usage">原树脂设置。</param>
    /// <returns>藏金之花的树脂设置；原设置一次都不允许时为空。</returns>
    public static ResinUsage? First(ResinUsage usage)
    {
        switch (usage.Mode)
        {
            case ResinUsageMode.PerType:
                foreach (var kind in ResinKinds.InOrder)
                {
                    if (usage.Counts[kind] <= 0) continue;
                    var counts = new ResinKindValues<int>();
                    counts[kind] = 1;
                    return usage with { Counts = counts };
                }

                return null;
            case ResinUsageMode.RunCount:
                return usage.RunCount >= 1 ? usage with { RunCount = 1 } : null;
            default:
                return usage with { Mode = ResinUsageMode.RunCount, RunCount = 1 };
        }
    }

    /// <summary>
    /// 第二段（启示之花）的树脂设置：原设置减去第一段实际领取的部分。
    /// </summary>
    /// <param name="usage">原树脂设置。</param>
    /// <param name="firstClaims">第一段每种树脂实际领取的次数。</param>
    /// <returns>启示之花的树脂设置；没有剩余次数时为空。</returns>
    public static ResinUsage? Rest(ResinUsage usage, ResinKindValues<int> firstClaims)
    {
        switch (usage.Mode)
        {
            case ResinUsageMode.PerType:
                var counts = new ResinKindValues<int>();
                var any = false;
                foreach (var kind in ResinKinds.InOrder)
                {
                    counts[kind] = System.Math.Max(0, usage.Counts[kind] - firstClaims[kind]);
                    any |= counts[kind] > 0;
                }

                return any ? usage with { Counts = counts } : null;
            case ResinUsageMode.RunCount:
                var claimed = 0;
                foreach (var kind in ResinKinds.InOrder) claimed += firstClaims[kind];
                var left = usage.RunCount - claimed;
                return left >= 1 ? usage with { RunCount = left } : null;
            default:
                return usage;
        }
    }

    /// <summary>
    /// 合并两段的结果：领取次数和消耗相加，结束原因取第二段；只有一段执行时直接用它的结果。
    /// </summary>
    /// <param name="mora">藏金之花的结果。</param>
    /// <param name="exp">启示之花的结果；没有执行时为空。</param>
    /// <param name="mode">原树脂设置的模式。</param>
    /// <returns>合并后的结果。</returns>
    public static SoloTaskResult<ResinClaimData> Merge(SoloTaskResult<ResinClaimData> mora, SoloTaskResult<ResinClaimData>? exp,
        ResinUsageMode mode)
    {
        if (exp == null)
        {
            return mora with { Message = "藏金之花：" + mora.Message };
        }

        var report = new ResinUsageReport { Mode = mode, StopReason = exp.Data?.Resin.StopReason ?? mora.Data?.Resin.StopReason ?? ResinStopReason.ResinExhausted };
        foreach (var part in new[] { mora.Data?.Resin, exp.Data?.Resin })
        {
            if (part == null) continue;
            report.ClaimCount += part.ClaimCount;
            foreach (var kind in ResinKinds.InOrder)
            {
                report.Claims[kind] += part.Claims[kind];
                report.Consumed[kind] += part.Consumed[kind];
            }
        }

        // 第二段被跳过（树脂不够）时整体结果以第一段为准；否则以第二段为准，第一段失败时降为部分成功
        var main = exp.Kind == SoloTaskResultKind.Skipped ? mora : exp;
        var kindResult = mora.Kind == SoloTaskResultKind.Failed && exp.Kind != SoloTaskResultKind.Failed
            ? SoloTaskResultKind.Partial
            : main.Kind;
        var message = $"藏金之花：{mora.Message}；启示之花：{exp.Message}";
        return new SoloTaskResult<ResinClaimData>(kindResult, message, main.ReasonCode,
            new ResinClaimData { Resin = report, Rewards = main.Data?.Rewards ?? new() });
    }
}

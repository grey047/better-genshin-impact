using System;
using BetterGenshinImpact.GameTask.AutoDomain.TrainingGuide;
using BetterGenshinImpact.GameTask.Cultivation;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.ResinPlan;

/// <summary>
/// 养成模式：把当天读到的需求换成体力去向的选择，再交给 <see cref="ResinPlanSchedule"/> 排程。
/// 首领和次数、秘境目标都由需求决定，已满足的阶段直接跳过，剩余树脂按原来的顺序交给后面的任务。
/// </summary>
internal static class ResinPlanCultivation
{
    /// <summary>按读到的需求改写选择。</summary>
    /// <param name="options">参数中的选择。</param>
    /// <param name="cultivation">读到的需求。</param>
    /// <param name="serverNow">服务器当前时间，用于判断秘境今天是否开放。</param>
    /// <returns>改写后的选择。</returns>
    internal static ResinPlanOptions Apply(ResinPlanOptions options, CultivationNeedsData cultivation, DateTimeOffset serverNow)
    {
        switch (cultivation.Status)
        {
            // 1. 角色不在养成计划里：首领和秘境都不执行
            case CultivationNeedStatus.CharacterNotInPlan:
                return options with
                {
                    BossSkip = new ResinPlanSkip(ResinPlanReasons.CharacterNotInPlan, $"{cultivation.Character} 不在养成计划里，首领不执行"),
                    TrainingSkip = new ResinPlanSkip(ResinPlanReasons.CharacterNotInPlan, $"{cultivation.Character} 不在养成计划里，秘境不执行")
                };

            // 2. 没读到需求：不知道还缺多少就不打首领，盲打会把原粹用在可能已经够了的材料上；秘境按原来的提升指南方案
            case CultivationNeedStatus.ReadFailed:
                return options with
                {
                    BossSkip = new ResinPlanSkip(ResinPlanReasons.CultivationReadFailed, "养成：没读到提升指南的需求，首领不执行")
                };

            case CultivationNeedStatus.Ok:
                return ApplyDomain(ApplyBoss(options, cultivation), cultivation, serverNow);

            default:
                return options;
        }
    }

    /// <summary>首领换成需求里的首领，今天最多打「缺口 ÷ 3」次（向上取整），再受首领自己的次数设置限制；够了就不打。</summary>
    /// <param name="options">参数中的选择。</param>
    /// <param name="cultivation">读到的需求。</param>
    /// <returns>改写后的选择。</returns>
    private static ResinPlanOptions ApplyBoss(ResinPlanOptions options, CultivationNeedsData cultivation)
    {
        if (CultivationResinPlanner.FindBoss(cultivation.Needs) is not { } target)
        {
            return options with { BossSkip = new ResinPlanSkip(ResinPlanReasons.CultivationSatisfied, "养成：首领材料已满足，不打首领") };
        }

        var planned = CultivationResinPlanner.BossRunsFor(target.Deficit);
        return options with
        {
            BossName = target.Boss,
            BossRunLimit = options.BossRunLimit is { } own ? Math.Min(own, planned) : planned
        };
    }

    /// <summary>
    /// 秘境按读到的需求生成目标（武器在前、天赋在后、只取今天开放的），秘境任务按入口读到的库存和 3:1 合成计算次数；
    /// 今天没有可刷的目标时跳过。
    /// </summary>
    /// <param name="options">参数中的选择。</param>
    /// <param name="cultivation">读到的需求。</param>
    /// <param name="serverNow">服务器当前时间。</param>
    /// <returns>改写后的选择。</returns>
    private static ResinPlanOptions ApplyDomain(ResinPlanOptions options, CultivationNeedsData cultivation, DateTimeOffset serverNow)
        => BuildDomainTargets(cultivation, serverNow) is { } targets
            ? options with { TrainingTargetsJson = targets }
            : options with
            {
                TrainingSkip = new ResinPlanSkip(ResinPlanReasons.CultivationSatisfied, "养成：今天没有需要刷的秘境材料（已满足或未开放）")
            };

    /// <summary>
    /// 把养成需求换成秘境任务的自定义培养目标 JSON（[{material, target}]）。
    /// 只保留秘境材料目录里认得的材料名，其余记入日志。
    /// </summary>
    /// <param name="cultivation">读到的需求。</param>
    /// <param name="serverNow">服务器当前时间。</param>
    /// <returns>目标 JSON；没有可刷的目标时为空。</returns>
    private static string? BuildDomainTargets(CultivationNeedsData cultivation, DateTimeOffset serverNow)
    {
        var targets = new JArray();
        foreach (var (material, target) in CultivationResinPlanner.DomainTargets(cultivation.Needs, serverNow))
        {
            if (TrainingGuideMaterialCatalog.Find(material) == null)
            {
                Logger.LogWarning("体力计划：养成材料 {Material} 不在秘境材料目录里，不交给秘境任务", material);
                continue;
            }

            targets.Add(new JObject { ["material"] = material, ["target"] = target });
        }

        return targets.Count == 0 ? null : targets.ToString(Formatting.None);
    }
}

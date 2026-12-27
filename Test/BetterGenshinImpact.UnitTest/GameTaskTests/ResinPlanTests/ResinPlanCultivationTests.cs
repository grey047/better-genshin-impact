using BetterGenshinImpact.GameTask.Common.Resin;
using BetterGenshinImpact.GameTask.Cultivation;
using BetterGenshinImpact.GameTask.ResinPlan;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ResinPlanTests;

/// <summary>养成模式：读到的需求怎样变成首领、秘境两步，不启动游戏。</summary>
public sealed class ResinPlanCultivationTests
{
    /// <summary>首领和秘境都开着，首领自己最多打 5 次。</summary>
    private static readonly ResinPlanOptions Options = new()
    {
        CraftFirst = true, BossEnabled = true, BossName = "无相之雷", BossRunLimit = 5, LeyLineTier = OriginalResinTier.Prefer40
    };

    /// <summary>周四，凛风奔狼的怀乡（周一/四/日）开放。</summary>
    private static readonly DateTimeOffset Thursday = new(2026, 11, 26, 12, 0, 0, TimeSpan.FromHours(8));

    /// <summary>没有角色或没读到需求时的首领、秘境原因；没读到时秘境照原来的方案刷。</summary>
    [Theory]
    [InlineData(CultivationNeedStatus.CharacterNotInPlan, ResinPlanReasons.CharacterNotInPlan, ResinPlanReasons.CharacterNotInPlan)]
    [InlineData(CultivationNeedStatus.ReadFailed, ResinPlanReasons.CultivationReadFailed, null)]
    public void WithoutNeeds_BossIsSkipped(string status, string boss, string? training)
    {
        var items = Build(new CultivationNeedsData { Character = "莉奈娅", Status = status });
        Assert.Equal(boss, items.Single(item => item.Stage == ResinPlanStage.Boss).SkipCode);
        Assert.Equal(training, items.Single(item => item.Stage == ResinPlanStage.TrainingDomain).SkipCode);
        // 不打首领就不为它留原粹
        Assert.Equal(0, items[0].OriginalReserve);
    }

    /// <summary>首领换成需求里的首领，次数取缺口 ÷ 3 和自己设置里较小的；秘境按需求给出目标。</summary>
    [Theory]
    [InlineData(4, 2)]
    [InlineData(40, 5)]
    public void Needs_DecideBossAndDomain(int deficit, int runs)
    {
        var items = Build(new CultivationNeedsData
        {
            Needs = [Need("堕天的落羽", deficit, 0, CultivationSourceKind.Boss, "超重型陆巡舰"),
                Need("凛风奔狼的怀乡", 6, 1, CultivationSourceKind.Domain, "塞西莉亚苗圃")]
        });
        var boss = items.Single(item => item.Stage == ResinPlanStage.Boss);
        Assert.Equal((null, "超重型陆巡舰"), (boss.SkipCode, boss.Target));
        Assert.Equal(runs, boss.BuildUsage(null, new ResinPlanStock(200, 200, 0))!.RunCount);
        Assert.Equal(runs * 40, items[0].OriginalReserve);
        var domain = items.Single(item => item.Stage == ResinPlanStage.TrainingDomain);
        Assert.Null(domain.SkipCode);
        Assert.Contains("凛风奔狼的怀乡", domain.TrainingTargetsJson);
    }

    /// <summary>都满足时首领、秘境跳过，剩余树脂按地脉花自己的 40 档交给地脉花。</summary>
    [Fact]
    public void Satisfied_LeavesResinToLeyLine()
    {
        var items = Build(new CultivationNeedsData { Needs = [Need("堕天的落羽", 40, 40, CultivationSourceKind.Boss, "超重型陆巡舰")] });
        Assert.All(items.Where(item => item.Stage is ResinPlanStage.Boss or ResinPlanStage.TrainingDomain),
            item => Assert.Equal(ResinPlanReasons.CultivationSatisfied, item.SkipCode));
        var usage = items.Single(item => item.Stage == ResinPlanStage.LeyLine).BuildUsage(null, new ResinPlanStock(160, 200, 0));
        Assert.Equal(OriginalResinTier.Prefer40, usage!.OriginalTier);
    }

    /// <summary>按需求改写选择后排程。</summary>
    /// <param name="data">读到的需求。</param>
    private static IReadOnlyList<ResinPlanItem> Build(CultivationNeedsData data)
        => ResinPlanSchedule.Build(ResinPlanCultivation.Apply(Options, data, Thursday), null, _ => null);

    /// <summary>建一条需求。</summary>
    /// <param name="material">材料名。</param>
    /// <param name="needed">需要量。</param>
    /// <param name="owned">已有量。</param>
    /// <param name="kind">来源类型。</param>
    /// <param name="target">来源名称。</param>
    private static CultivationNeed Need(string material, int needed, int owned, CultivationSourceKind kind, string target) => new()
    {
        Material = material, Needed = needed, Held = owned, Source = new CultivationSource { Kind = kind, Target = target, Text = kind.ToString() }
    };
}

using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.GameTask.Common.Resin;
using BetterGenshinImpact.GameTask.Cultivation;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.CultivationTests;

/// <summary>
/// 第 2 步（体力计划养成模式）的纯逻辑：地脉花「都要」的拆分与合并、首领次数与秘境目标的规划、账户养成文件。
/// </summary>
public class CultivationPlanTests : IDisposable
{
    /// <summary>每个测试独立的临时目录。</summary>
    private readonly string _root = Directory.CreateTempSubdirectory("bgi-cultivation-").FullName;

    /// <summary>
    /// 删除临时目录。
    /// </summary>
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void BothTypesSplitsExhaustIntoOneMoraThenRest()
    {
        var usage = new ResinUsage { Mode = ResinUsageMode.Exhaust, OriginalTier = OriginalResinTier.Prefer40 };

        var first = LeyLineBothTypes.First(usage)!;
        var rest = LeyLineBothTypes.Rest(usage, new ResinKindValues<int> { Original = 1 });

        Assert.Equal(ResinUsageMode.RunCount, first.Mode);
        Assert.Equal(1, first.RunCount);
        Assert.Equal(OriginalResinTier.Prefer40, first.OriginalTier);
        Assert.Equal(ResinUsageMode.Exhaust, rest!.Mode);
    }

    [Fact]
    public void BothTypesSplitsRunCountAndPerType()
    {
        var count = new ResinUsage { Mode = ResinUsageMode.RunCount, RunCount = 5 };
        Assert.Equal(1, LeyLineBothTypes.First(count)!.RunCount);
        Assert.Equal(4, LeyLineBothTypes.Rest(count, new ResinKindValues<int> { Condensed = 1 })!.RunCount);
        Assert.Null(LeyLineBothTypes.Rest(new ResinUsage { Mode = ResinUsageMode.RunCount, RunCount = 1 }, new ResinKindValues<int> { Original = 1 }));

        var perType = new ResinUsage { Mode = ResinUsageMode.PerType, Counts = new ResinKindValues<int> { Condensed = 1, Original = 3 } };
        var first = LeyLineBothTypes.First(perType)!;
        Assert.Equal(1, first.Counts.Condensed);
        Assert.Equal(0, first.Counts.Original);
        var rest = LeyLineBothTypes.Rest(perType, new ResinKindValues<int> { Condensed = 1 })!;
        Assert.Equal(0, rest.Counts.Condensed);
        Assert.Equal(3, rest.Counts.Original);
    }

    [Fact]
    public void BothTypesMergeAddsClaimsAndKeepsSecondOutcome()
    {
        var mora = SoloTaskResult.Success(new ResinClaimData { Resin = new ResinUsageReport { ClaimCount = 1, Claims = new() { Original = 1 }, Consumed = new() { Original = 40 } } }, "领 1 次");
        var exp = SoloTaskResult.Unverified(new ResinClaimData { Resin = new ResinUsageReport { ClaimCount = 3, Claims = new() { Original = 3 }, Consumed = new() { Original = 120 } } }, "领 3 次");

        var merged = LeyLineBothTypes.Merge(mora, exp, ResinUsageMode.Exhaust);

        Assert.Equal(SoloTaskResultKind.Unverified, merged.Kind);
        Assert.Equal(4, merged.Data!.Resin.ClaimCount);
        Assert.Equal(160, merged.Data.Resin.Consumed.Original);
        Assert.Contains("藏金之花", merged.Message);
        Assert.Contains("启示之花", merged.Message);
    }

    [Theory]
    [InlineData(36, 12)]
    [InlineData(6, 2)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    [InlineData(-3, 0)]
    public void BossRunsRoundUpByThree(int deficit, int runs)
    {
        Assert.Equal(runs, CultivationResinPlanner.BossRunsFor(deficit));
    }

    [Fact]
    public void FindBossTakesFirstBossMaterialWithDeficit()
    {
        var needs = new[]
        {
            Need("空羽蛾", 3, 135, CultivationSourceKind.Gather, null),
            Need("堕天的落羽", 4, 40, CultivationSourceKind.Boss, "守望者·堕天")
        };

        var boss = CultivationResinPlanner.FindBoss(needs);

        Assert.Equal(("守望者·堕天", "堕天的落羽", 36), boss);
        Assert.Null(CultivationResinPlanner.FindBoss([Need("堕天的落羽", 40, 40, CultivationSourceKind.Boss, "守望者·堕天")]));
    }

    [Fact]
    public void DomainTargetsPutWeaponFirstAndFilterClosedDays()
    {
        var talentThursday = Need("「浮世」的哲学", 0, 9, CultivationSourceKind.Domain, "菫染之国");
        talentThursday.Source.Text = "精通秘境:菫染之国(周一/周四/周日)";
        talentThursday.Source.OpenDays = "周一/周四/周日";
        var weaponLimited = Need("凛风奔狼的怀乡", 0, 6, CultivationSourceKind.Domain, "深没之谷");
        weaponLimited.Source.Text = "炼武秘境:深没之谷(限时开放)";
        weaponLimited.Source.LimitedTimeOpen = true;
        var satisfied = Need("凛风奔狼的始龀", 5, 5, CultivationSourceKind.Domain, "深没之谷");
        satisfied.Source.Text = "炼武秘境:深没之谷(限时开放)";
        satisfied.Source.LimitedTimeOpen = true;
        var needs = new[] { talentThursday, weaponLimited, satisfied };

        // 2026-11-26 是星期四（服务器 UTC-5）
        var thursday = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.FromHours(-5));
        var wednesday = thursday.AddDays(-1);
        var thursdayEarly = new DateTimeOffset(2026, 11, 26, 3, 0, 0, TimeSpan.FromHours(-5));

        Assert.Equal(new[] { ("凛风奔狼的怀乡", 6), ("「浮世」的哲学", 9) }, CultivationResinPlanner.DomainTargets(needs, thursday));
        Assert.Equal(new[] { ("凛风奔狼的怀乡", 6) }, CultivationResinPlanner.DomainTargets(needs, wednesday));
        // 4 点前算前一天（星期三）
        Assert.Equal(DayOfWeek.Wednesday, CultivationResinPlanner.ServerDay(thursdayEarly));
        Assert.Equal("2026-11-25", CultivationResinPlanner.ServerDate(thursdayEarly));
    }

    /// <summary>
    /// 当天计划：首领次数按缺口 ÷ 3 向上取整，够了就不打；秘境只列今天开放的，不开的单独列出，剩余树脂给地脉花。
    /// </summary>
    [Fact]
    public void DayPlanListsBossRunsDomainTargetsAndClosedMaterials()
    {
        var talent = Need("「乐园」的指引", 15, 49, CultivationSourceKind.Domain, "遗荫");
        talent.Source.OpenDays = "周三/周六/周日";
        var weapon = Need("凛风奔狼的怀乡", 0, 6, CultivationSourceKind.Domain, "深没之谷");
        weapon.Source.OpenDays = "周一/周四/周日";
        // 2026-12-05 是星期六（服务器 UTC-5）
        var saturday = new DateTimeOffset(2026, 12, 5, 5, 0, 0, TimeSpan.FromHours(-5));

        var plan = CultivationResinPlanner.DescribeDayPlan(
            [Need("堕天的落羽", 14, 20, CultivationSourceKind.Boss, "守望者·堕天"), talent, weapon], saturday);
        var satisfied = CultivationResinPlanner.DescribeDayPlan(
            [Need("堕天的落羽", 39, 20, CultivationSourceKind.Boss, "守望者·堕天"), talent, weapon], saturday.AddDays(-1));

        Assert.Equal("首领 守望者·堕天 2 次（堕天的落羽 缺 6）；秘境 「乐园」的指引 目标 49；今天不开：凛风奔狼的怀乡；剩余树脂给地脉花", plan);
        Assert.Equal("首领材料已满足，不打首领；今天没有要刷的秘境材料；今天不开：「乐园」的指引、凛风奔狼的怀乡；剩余树脂给地脉花", satisfied);
    }

    [Fact]
    public void SnapshotRoundTrips()
    {
        var snapshot = new CultivationSnapshot
        {
            Character = "莉奈娅",
            ServerDate = "2026-11-26",
            ReadAt = DateTimeOffset.Now,
            Needs = [Need("空羽蛾", 3, 135, CultivationSourceKind.Gather, null)]
        };

        CultivationAccountFiles.SaveSnapshot(_root, snapshot);
        var loaded = CultivationAccountFiles.LoadSnapshot(_root, "莉奈娅")!;

        Assert.Equal("2026-11-26", loaded.ServerDate);
        Assert.Equal(132, Assert.Single(loaded.Needs).Deficit);
        Assert.Null(CultivationAccountFiles.LoadSnapshot(_root, "别人"));
    }

    /// <summary>
    /// 构造一条需求。
    /// </summary>
    private static CultivationNeed Need(string material, int held, int needed, CultivationSourceKind kind, string? target) => new()
    {
        Material = material,
        Held = held,
        Needed = needed,
        Source = new CultivationSource { Kind = kind, Target = target, Text = kind.ToString() }
    };
}

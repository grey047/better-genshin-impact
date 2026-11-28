using BetterGenshinImpact.GameTask.Cultivation;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.CultivationTests;

/// <summary>
/// 养成需求读取的纯文本部分：获取途径分类、数字条解析、多处需求合并。样例取自 2026-11-26 莉奈娅的提升指南截图。
/// </summary>
public class CultivationTextTests
{
    /// <summary>测试用的首领列表。</summary>
    private static readonly string[] Bosses = ["守望者·堕天", "急冻树"];

    [Theory]
    [InlineData("30级以上守望者・堕天掉落", CultivationSourceKind.Boss, "守望者·堕天")]
    [InlineData("60级以上愚人众特辖队掉落", CultivationSourceKind.Enemy, "愚人众特辖队")]
    [InlineData("70级以上「博士」挑战奖励", CultivationSourceKind.Weekly, "博士")]
    [InlineData("前往采集", CultivationSourceKind.Gather, null)]
    [InlineData("冒险之证讨伐页签查看", CultivationSourceKind.Gem, null)]
    [InlineData("开启「地脉衍出・启示之花」获得", CultivationSourceKind.LeyLineExp, null)]
    [InlineData("开启「地脉衍出·藏金之花」获得", CultivationSourceKind.LeyLineMora, null)]
    [InlineData("精通秘境: 覆巢(限时开放)", CultivationSourceKind.Domain, "覆巢")]
    [InlineData("一段读错的文字", CultivationSourceKind.Other, null)]
    public void ParseClassifiesSourceText(string text, CultivationSourceKind kind, string? target)
    {
        var source = CultivationSourceParser.Parse(text, null, Bosses);

        Assert.Equal(kind, source.Kind);
        Assert.Equal(target, source.Target);
    }

    [Fact]
    public void ParseReadsLimitedTimeAndOpenDays()
    {
        var limited = CultivationSourceParser.Parse("炼武秘境：深没之谷（限时开放）", 20, Bosses);
        var weekly = CultivationSourceParser.Parse("精通秘境：董染之国（周一/周四/周日）", 20, Bosses);

        Assert.True(limited.LimitedTimeOpen);
        Assert.Null(limited.OpenDays);
        Assert.Equal("深没之谷", limited.Target);
        Assert.Equal(20, limited.ResinCost);
        Assert.False(weekly.LimitedTimeOpen);
        Assert.Equal("周一/周四/周日", weekly.OpenDays);
        Assert.Equal("菫染之国", weekly.Target);
    }

    [Theory]
    [InlineData("收获奖励消耗 20", 20)]
    [InlineData("收获奖励消耗40", 40)]
    [InlineData("前往采集", null)]
    public void ParseCostReadsResin(string line, int? expected)
    {
        Assert.Equal(expected, CultivationSourceParser.ParseCost(line));
    }

    [Theory]
    [InlineData("12 / 21", true, 12, 21)]
    [InlineData("3/135", true, 3, 135)]
    [InlineData("O/38", true, 0, 38)]
    [InlineData("/20", false, 0, 0)]
    [InlineData("019", false, 0, 0)]
    [InlineData("", false, 0, 0)]
    public void CountTextRequiresBothNumbers(string text, bool ok, int held, int needed)
    {
        Assert.Equal(ok, CultivationCountText.TryParse(text, out var h, out var n));
        if (!ok) return;
        Assert.Equal(held, h);
        Assert.Equal(needed, n);
    }

    [Fact]
    public void MergeTakesHeldOnceAndSumsNeeded()
    {
        // 两个天赋都要覆巢的同一品级：已有 12 只算一次，需要 21+21
        var rows = new[]
        {
            Row(CultivationTab.Talent, "天赋一", "「诗文」的教导", 12, 21),
            Row(CultivationTab.Talent, "天赋二", "「诗文」的教导", 12, 21),
            Row(CultivationTab.Level, null, "空羽蛾", 3, 135)
        };

        var needs = CultivationNeedMerger.Merge(rows);

        Assert.Equal(2, needs.Count);
        Assert.Equal(12, needs[0].Held);
        Assert.Equal(42, needs[0].Needed);
        Assert.Equal(30, needs[0].Deficit);
        Assert.Equal(CultivationNeedStatus.Ok, needs[0].Status);
        Assert.Equal(2, needs[0].Places.Count);
        Assert.Equal(132, needs[1].Deficit);
    }

    [Fact]
    public void MergeMarksUnreadableRowsAsUnknown()
    {
        var rows = new[]
        {
            Row(CultivationTab.Level, null, null, 1, 9),
            Row(CultivationTab.Level, null, "空羽蛾", null, null)
        };

        var needs = CultivationNeedMerger.Merge(rows);

        Assert.All(needs, need => Assert.Equal(CultivationNeedStatus.NeedUnknown, need.Status));
        Assert.Null(needs[1].Deficit);
    }

    [Fact]
    public void MergeFlagsHeldMismatch()
    {
        var rows = new[]
        {
            Row(CultivationTab.Talent, "天赋一", "磨损的执凭", 0, 31),
            Row(CultivationTab.Level, null, "磨损的执凭", 1, 36),
            Row(CultivationTab.Talent, "天赋二", "磨损的执凭", 0, 6)
        };

        var need = Assert.Single(CultivationNeedMerger.Merge(rows));

        Assert.Equal(CultivationNeedStatus.HeldMismatch, need.Status);
        Assert.Equal(0, need.Held);
        Assert.Equal(73, need.Needed);
    }

    /// <summary>
    /// 构造一行测试数据。
    /// </summary>
    private static CultivationNeedRow Row(CultivationTab tab, string? section, string? material, int? held, int? needed) => new()
    {
        Tab = tab,
        Section = section,
        Material = material,
        Held = held,
        Needed = needed,
        Source = new CultivationSource { Kind = CultivationSourceKind.Domain, Text = "测试" }
    };
}

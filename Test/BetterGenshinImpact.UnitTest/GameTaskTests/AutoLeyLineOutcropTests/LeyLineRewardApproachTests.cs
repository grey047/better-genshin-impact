using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoLeyLineOutcropTests;

/// <summary>
/// 地脉之花领奖走位判定：宝箱图标的位置和距离 → 转视角、前进、贴近、从花上下来。
/// 坐标取自 2026-12-11 的实际画面（1080p）。
/// </summary>
public class LeyLineRewardApproachTests
{
    [Fact]
    public void MarkerOffToTheSideTurnsFirst()
    {
        // 用户截图：图标在角色右前方 4 米
        var marker = new ChestMarker(1094, 311, 4);
        Assert.False(LeyLineRewardApproach.IsAligned(marker));
        Assert.Equal(LeyLineRewardStep.Turn, LeyLineRewardApproach.Decide(marker, null));
    }

    [Fact]
    public void EdgeIndicatorBehindTurnsWithoutDistance()
    {
        // 06:15 战斗结束：图标贴在画面右侧作方向指示，下方没有距离
        var marker = new ChestMarker(1531, 595, null);
        Assert.Equal(LeyLineRewardStep.Turn, LeyLineRewardApproach.Decide(marker, null));
    }

    [Fact]
    public void AlignedFarMarkerHoldsForward()
    {
        Assert.Equal(LeyLineRewardStep.Forward, LeyLineRewardApproach.Decide(new ChestMarker(970, 300, 18), null));
        // 距离没读出来时按远处处理，和旧导航一致
        Assert.Equal(LeyLineRewardStep.Forward, LeyLineRewardApproach.Decide(new ChestMarker(970, 300, null), null));
    }

    [Fact]
    public void AlignedNearMarkerCreeps()
    {
        Assert.Equal(LeyLineRewardStep.Creep, LeyLineRewardApproach.Decide(new ChestMarker(965, 320, 5), null));
        Assert.Equal(LeyLineRewardStep.Creep, LeyLineRewardApproach.Decide(new ChestMarker(955, 330, 2), null));
    }

    [Fact]
    public void WithinOneMeterWithoutPromptStepsOffWhereverTheIconIs()
    {
        // 站在花上：距离 0～1 米仍没有「接触地脉之花」，不管图标在哪都先退下来
        Assert.Equal(LeyLineRewardStep.StepOff, LeyLineRewardApproach.Decide(new ChestMarker(960, 380, 0), null));
        Assert.Equal(LeyLineRewardStep.StepOff, LeyLineRewardApproach.Decide(new ChestMarker(1200, 600, 1), 3));
    }

    [Fact]
    public void LosingIconRightAfterBeingCloseStepsOff()
    {
        Assert.Equal(LeyLineRewardStep.StepOff, LeyLineRewardApproach.Decide(null, 1));
        Assert.Equal(LeyLineRewardStep.Search, LeyLineRewardApproach.Decide(null, 6));
        Assert.Equal(LeyLineRewardStep.Search, LeyLineRewardApproach.Decide(null, null));
    }

    [Fact]
    public void MarkerBelowCenterIsNeverAligned()
    {
        Assert.False(LeyLineRewardApproach.IsAligned(new ChestMarker(960, 540, 8)));
        Assert.False(LeyLineRewardApproach.IsAligned(new ChestMarker(960, 700, 8)));
        Assert.True(LeyLineRewardApproach.IsAligned(new ChestMarker(1000, 300, 8)));
    }
}

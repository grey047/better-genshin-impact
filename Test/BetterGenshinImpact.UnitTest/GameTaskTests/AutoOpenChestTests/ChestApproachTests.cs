using BetterGenshinImpact.GameTask.AutoOpenChest;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoOpenChestTests;

/// <summary>
/// 走向宝箱的走位判定：图标的位置和距离 → 转、走、跳、放弃。坐标取自实际画面（1080p）。
/// </summary>
public class ChestApproachTests
{
    [Fact]
    public void FarChestAheadWalksForward()
    {
        Assert.Equal(ChestStep.Forward, new ChestApproach().Decide([new ChestMarker(950, 180, 12)], 0).Step);
    }

    [Fact]
    public void ChestOffToTheSideTurnsByTheScreenAngle()
    {
        // pickup-debug-34588 f00030：图标在右边，6 米
        var decision = new ChestApproach().Decide([new ChestMarker(1188, 347, 6)], 0);
        Assert.Equal(ChestStep.Turn, decision.Step);
        Assert.InRange(decision.TurnDegrees, 9, 10);
    }

    [Fact]
    public void EdgeArrowTurnsTowardsChestOutsideTheScreen()
    {
        // combat-debug-41388 s024-f01195：图标贴在右边，没有距离
        var right = new ChestApproach().Decide([new ChestMarker(1544, 440, null)], 0);
        Assert.Equal(ChestStep.Turn, right.Step);
        Assert.InRange(right.TurnDegrees, 80, 88);
        // 贴在下边：在背后
        Assert.InRange(Math.Abs(new ChestApproach().Decide([new ChestMarker(970, 836, null)], 0).TurnDegrees), 170, 180);
    }

    [Fact]
    public void ChestFurtherThanFifteenMetersIsLeftAlone()
    {
        // pickup-debug-55904：17 米
        var approach = new ChestApproach();
        Assert.Equal(ChestStep.Wait, approach.Decide([new ChestMarker(960, 200, 17)], 0).Step);
        var decision = approach.Decide([new ChestMarker(960, 200, 17)], 0.3);
        Assert.Equal(ChestStep.GiveUp, decision.Step);
        Assert.Contains("17", decision.Reason);
        Assert.Equal(ChestStep.Forward, new ChestApproach().Decide([new ChestMarker(960, 200, 15)], 0).Step);
    }

    [Fact]
    public void OneMisreadDistanceDoesNotGiveUp()
    {
        // combat-debug-44500 s004：9 米读成了 59
        var approach = new ChestApproach();
        ChestMarker[] right = [new ChestMarker(960, 250, 9)], wrong = [new ChestMarker(960, 250, 59)];
        Assert.Equal(ChestStep.Forward, approach.Decide(right, 0).Step);
        Assert.Equal(ChestStep.Wait, approach.Decide(wrong, 0.2).Step);
        Assert.Equal(ChestStep.Forward, approach.Decide(right, 0.4).Step);
        Assert.Equal(ChestStep.Wait, approach.Decide(wrong, 0.6).Step);
    }

    [Fact]
    public void UnreadDistanceNextToThePlayerIsNotAnEdgeArrow()
    {
        // pickup-debug-44500 f00001：1 米，数字被头发挡住。不能按贴边的图标去转 70 多度
        ChestMarker[] hidden = [new ChestMarker(856, 468, null)];
        Assert.False(hidden[0].IsEdgeArrow);
        Assert.Equal(ChestStep.Creep, new ChestApproach().Decide(hidden, 0).Step);
        // 刚才读到 6 米，这一眼没读出来：接着按 6 米走
        var approach = new ChestApproach();
        approach.Decide([new ChestMarker(960, 300, 6)], 0);
        Assert.Equal(ChestStep.Forward, approach.Decide([new ChestMarker(960, 320, null)], 0.2).Step);
    }

    [Fact]
    public void NearestChestIsChosen()
    {
        // 右边 4 米一个，左边 12 米一个，画面外还有一个
        ChestMarker[] three = [new ChestMarker(400, 300, 12), new ChestMarker(1300, 300, 4), new ChestMarker(380, 424, null)];
        Assert.InRange(new ChestApproach().Decide(three, 0).TurnDegrees, 14, 15);
        // 都在画面外：去最靠前方的
        ChestMarker[] outside = [new ChestMarker(916, 836, null), new ChestMarker(1448, 310, null)];
        Assert.InRange(new ChestApproach().Decide(outside, 0).TurnDegrees, 65, 72);
    }

    [Fact]
    public void NearChestIsApproachedStepByStep()
    {
        Assert.Equal(ChestStep.Creep, new ChestApproach().Decide([new ChestMarker(1100, 300, 3)], 0).Step);
    }

    [Fact]
    public void LockedChestIsGivenUpAfterAFewSteps()
    {
        var approach = new ChestApproach();
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(ChestStep.Creep, approach.Decide([new ChestMarker(960, 350, 1)], i * 0.4).Step);
        }

        Assert.Equal(ChestStep.GiveUp, approach.Decide([new ChestMarker(960, 350, 1)], 1.6).Step);
    }

    [Fact]
    public void BlockedWayJumpsOnceThenGivesUp()
    {
        var approach = new ChestApproach();
        ChestMarker[] ahead = [new ChestMarker(960, 250, 8)];
        Assert.Equal(ChestStep.Forward, approach.Decide(ahead, 0).Step);
        Assert.Equal(ChestStep.Forward, approach.Decide(ahead, 2).Step);
        Assert.Equal(ChestStep.Jump, approach.Decide(ahead, 2.6).Step);
        Assert.Equal(ChestStep.Forward, approach.Decide(ahead, 4).Step);
        Assert.Equal(ChestStep.GiveUp, approach.Decide(ahead, 5.2).Step);
    }

    [Fact]
    public void GettingCloserIsNotStuck()
    {
        var approach = new ChestApproach();
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(ChestStep.Forward, approach.Decide([new ChestMarker(960, 250, 14 - i)], i * 2).Step);
        }
    }

    [Fact]
    public void LostOrHighUpChestGivesUpAfterAFewLooks()
    {
        var missing = new ChestApproach();
        var above = new ChestApproach();
        // 图标贴在画面正上方
        ChestMarker[] top = [new ChestMarker(962, 170, null)];
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(ChestStep.Wait, missing.Decide([], i).Step);
            Assert.Equal(ChestStep.Wait, above.Decide(top, i).Step);
        }

        Assert.Equal(ChestStep.GiveUp, missing.Decide([], 3).Step);
        Assert.Equal(ChestStep.GiveUp, above.Decide(top, 3).Step);
    }

    [Fact]
    public void EndlessTurningGivesUp()
    {
        var approach = new ChestApproach();
        var steps = Enumerable.Range(0, 11).Select(i => approach.Decide([new ChestMarker(1400, 300, 8)], i).Step).ToList();
        Assert.All(steps.Take(10), step => Assert.Equal(ChestStep.Turn, step));
        Assert.Equal(ChestStep.GiveUp, steps[10]);
    }
}

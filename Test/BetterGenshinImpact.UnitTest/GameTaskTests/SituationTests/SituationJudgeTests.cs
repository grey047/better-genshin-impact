using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Situation;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>发给 4b 的人的状态：只发 BGI 认得出来的，落地马上清掉"在下落"</summary>
public class SituationJudgeTests
{
    [Fact]
    public void Jump_IsNotFalling()
    {
        var judge = new SituationJudge();
        judge.Observe(0, FootingState.Unsupported, false, MotionStatus.Normal);
        judge.Observe(0.5, FootingState.Unsupported, false, MotionStatus.Normal);
        judge.Observe(1.0, FootingState.Unsupported, false, MotionStatus.Normal);
        Assert.Null(judge.State(1.0, SituationPhase.Travel));
    }

    [Fact]
    public void LongDrop_IsFalling_UntilLanding()
    {
        var judge = new SituationJudge();
        for (var t = 0.0; t <= 1.5; t += 0.5)
        {
            judge.Observe(t, FootingState.Unsupported, false, MotionStatus.Normal);
        }

        Assert.Equal("falling", judge.State(1.5, SituationPhase.Travel));
        judge.Observe(2.0, FootingState.OnGround, false, MotionStatus.Normal);
        Assert.Null(judge.State(2.0, SituationPhase.Travel));
    }

    /// <summary>战斗里放技能也会让队伍栏变暗，练习题里战斗阶段也没有"在下落"</summary>
    [Fact]
    public void Fight_NeverFalling()
    {
        var judge = new SituationJudge();
        for (var t = 0.0; t <= 2.0; t += 0.5)
        {
            judge.Observe(t, FootingState.Unsupported, false, MotionStatus.Normal);
        }

        Assert.Null(judge.State(2.0, SituationPhase.Fight));
    }

    [Fact]
    public void Gap_RestartsFallClock()
    {
        var judge = new SituationJudge();
        judge.Observe(0, FootingState.Unsupported, false, MotionStatus.Normal);
        judge.Observe(1.5, FootingState.Unsupported, false, MotionStatus.Normal);
        Assert.Null(judge.State(1.5, SituationPhase.Travel));
    }

    [Fact]
    public void Swimming_InFightToo()
    {
        var judge = new SituationJudge();
        judge.Observe(0, FootingState.Unsupported, true, MotionStatus.Normal);
        Assert.Equal("swimming", judge.State(0, SituationPhase.Fight));
    }

    /// <summary>爬墙、滑翔看按键提示，赶路、战斗都发；松了手马上清掉</summary>
    [Theory]
    [InlineData(MotionStatus.Climb, "climbing")]
    [InlineData(MotionStatus.Fly, "gliding")]
    public void ClimbingAndGliding_FromKeyHints(MotionStatus motion, string expected)
    {
        var judge = new SituationJudge();
        judge.Observe(0, FootingState.GliderOrClimb, false, motion);
        Assert.Equal(expected, judge.State(0, SituationPhase.Travel));
        Assert.Equal(expected, judge.State(0, SituationPhase.Fight));
        judge.Observe(0.2, FootingState.OnGround, false, MotionStatus.Normal);
        Assert.Null(judge.State(0.2, SituationPhase.Travel));
    }

    [Fact]
    public void Task_FromFightPoints()
    {
        Assert.Equal("farm", SituationJudge.Wire(SituationJudge.TaskFor(true)));
        Assert.Equal("travel", SituationJudge.Wire(SituationJudge.TaskFor(false)));
        Assert.Equal("fight_done", SituationJudge.Wire(SituationPhase.FightDone));
    }
}

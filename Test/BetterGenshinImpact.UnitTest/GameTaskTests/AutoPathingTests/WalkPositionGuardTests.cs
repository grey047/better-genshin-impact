using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>走路时位置丢没丢（WalkPositionGuard）的规则测试：丢一两眼接着走，丢一阵就停</summary>
public class WalkPositionGuardTests
{
    /// <summary>要去的点</summary>
    private static readonly Waypoint Target = new() { X = 1000, Y = 1000 };

    /// <summary>1 米算 2 个地图图像坐标，从离目标点 100 的地方出发</summary>
    private static WalkPositionGuard Started()
    {
        var guard = new WalkPositionGuard(2);
        Assert.Equal(WalkPositionState.Known, guard.Observe(new Point2f(900, 1000), Target, 10));
        return guard;
    }

    /// <summary>偶尔一两眼没认出来：按上一次的位置接着走，认出来就恢复</summary>
    [Fact]
    public void OneOrTwoMissedLooks_KeepWalking()
    {
        var guard = Started();
        Assert.Equal(WalkPositionState.Brief, guard.Observe(null, Target, 10.2));
        Assert.Equal(WalkPositionState.Brief, guard.Observe(null, Target, 10.8));
        Assert.Equal(new Point2f(900, 1000), guard.LastKnown);
        Assert.Equal(WalkPositionState.Known, guard.Observe(new Point2f(908, 1000), Target, 11));
        // 又从头数
        Assert.Equal(WalkPositionState.Brief, guard.Observe(null, Target, 11.2));
    }

    /// <summary>一直认不出：停</summary>
    [Fact]
    public void KeepsMissing_Stops()
    {
        var guard = Started();
        guard.Observe(null, Target, 10.2);
        guard.Observe(null, Target, 10.4);
        Assert.Equal(WalkPositionState.Brief, guard.Observe(null, Target, 10.6));
        Assert.Equal(WalkPositionState.Lost, guard.Observe(null, Target, 10.8));
    }

    /// <summary>中间做了别的动作、隔了很久才看一眼没认出来：只算一眼，不停</summary>
    [Fact]
    public void FirstMissAfterALongPause_IsBrief()
    {
        Assert.Equal(WalkPositionState.Brief, Started().Observe(null, Target, 16));
    }

    /// <summary>突然跳到很远（离目标超过 500，或比人能走的还远）：和没认出来一样处理</summary>
    [Theory]
    [InlineData(1707, 1000)]
    [InlineData(1100, 1000)]
    public void JumpsFarAway_Stops(float x, float y)
    {
        var guard = Started();
        Assert.Equal(WalkPositionState.Brief, guard.Observe(new Point2f(x, y), Target, 10.2));
        guard.Observe(new Point2f(x, y), Target, 10.4);
        Assert.Equal(WalkPositionState.Lost, guard.Observe(new Point2f(x, y), Target, 10.8));
        Assert.Equal(new Point2f(900, 1000), guard.LastKnown);
    }

    /// <summary>冲刺、赶路技能、被大招带着走一段，都不算跳</summary>
    [Fact]
    public void FastButPossibleMove_IsKnown()
    {
        var guard = Started();
        Assert.Equal(WalkPositionState.Known, guard.Observe(new Point2f(920, 1000), Target, 10.2));
        Assert.Equal(WalkPositionState.Known, guard.Observe(new Point2f(980, 1000), Target, 11.2));
    }

    /// <summary>真的换了地方（离得不太远）：停下来等几秒后会接受新位置</summary>
    [Fact]
    public void RealMove_IsAcceptedAfterAWhile()
    {
        var guard = Started();
        Assert.False(guard.Accept(new Point2f(1100, 1000), Target, 10.4));
        Assert.True(guard.Accept(new Point2f(1100, 1000), Target, 13));
    }

    /// <summary>一开始就没认出来：没有旧位置可用，不起步</summary>
    [Fact]
    public void NeverKnown_Stops()
    {
        Assert.Equal(WalkPositionState.Lost, new WalkPositionGuard(2).Observe(null, Target, 10));
    }
}

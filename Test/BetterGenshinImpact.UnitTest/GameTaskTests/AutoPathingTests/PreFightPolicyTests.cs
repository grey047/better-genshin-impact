using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>
/// 进怪堆前先放动作（PreFightPolicy）的规则测试：沿路线算离下一个战斗点多远，中间有说不准时间的路段就不算
/// </summary>
public class PreFightPolicyTests
{
    /// <summary>路线上的一个点</summary>
    private static Waypoint Point(double x, double y, string action = "", string moveMode = "dash", string type = "path") =>
        new() { X = x, Y = y, Action = action, MoveMode = moveMode, Type = type };

    /// <summary>正在走向战斗点：就是离这个点的距离</summary>
    [Fact]
    public void HeadingToFight_UsesCurrentDistance()
    {
        Assert.Equal((33, 1), PreFightPolicy.NextFight([Point(0, 0), Point(0, 60, "fight")], 1, 33));
    }

    /// <summary>战斗点在后面：加上中间每一段；战斗前的策略脚本点和方位点不打断</summary>
    [Fact]
    public void FightFurtherAhead_AddsLegs()
    {
        Waypoint[] points = [Point(0, 0), Point(0, 10, "combat_script"), Point(0, 10, type: "orientation", moveMode: "walk"), Point(30, 50, "fight")];
        var fight = PreFightPolicy.NextFight(points, 1, 5)!.Value;
        Assert.Equal(5 + 50, fight.Distance, 3);
        Assert.Equal(3, fight.Index);
    }

    /// <summary>前面没有战斗点，或者中间要传送、飞、爬、采集时不算</summary>
    [Fact]
    public void UncertainLegs_ReturnNull()
    {
        Assert.Null(PreFightPolicy.NextFight([Point(0, 0), Point(0, 10)], 1, 10));
        Assert.Null(PreFightPolicy.NextFight([Point(0, 0), Point(0, 5, type: "teleport"), Point(0, 10, "fight")], 0, 3));
        Assert.Null(PreFightPolicy.NextFight([Point(0, 0), Point(0, 10, "fight", "fly")], 1, 10));
        Assert.Null(PreFightPolicy.NextFight([Point(0, 0), Point(0, 5, "mining"), Point(0, 10, "fight")], 1, 5));
    }

    /// <summary>45 米以内放，太近了留给战斗策略</summary>
    [Theory]
    [InlineData(60, false)]
    [InlineData(45, true)]
    [InlineData(12, true)]
    [InlineData(5, false)]
    public void ShouldCast_ByDistance(double remaining, bool expected)
    {
        Assert.Equal(expected, PreFightPolicy.ShouldCast(remaining));
    }
}

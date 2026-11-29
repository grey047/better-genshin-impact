using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 检查点上"会怎么做"（EngagementDecision）的规则测试，阈值见 Docs/design/auto-fight-engagement.md 第 5 节
/// </summary>
public class EngagementDecisionTests
{
    /// <summary>构造一个判断结果，未指定的字段取"普通战斗、有方向、刚命中过"</summary>
    private static EngagementState State(EngagementDirectionSource source = EngagementDirectionSource.HealthBar, double? bearing = 0,
        bool signal = true, bool boss = false, bool hasHit = true, double? idle = 1, bool elevated = false)
        => new(0, source, bearing, null, signal, boss, hasHit, null, idle, elevated, null);

    [Fact]
    public void Continue_WhileProgressWithinLimits()
    {
        Assert.Equal(EngagementAction.Continue, EngagementDecision.Decide(State(idle: 5.9)).Action);

        // 开场（还没打中）允许 8 秒接近
        Assert.Equal(EngagementAction.Continue, EngagementDecision.Decide(State(hasHit: false, idle: 7.5)).Action);
    }

    [Fact]
    public void NoEnemy_WhenNothingOnScreen()
    {
        Assert.Equal(EngagementAction.NoEnemy, EngagementDecision.Decide(State(EngagementDirectionSource.None, null, signal: false, idle: 20)).Action);
    }

    [Fact]
    public void NoProgress_TurnsApproachesOrScansBySource()
    {
        var turn = EngagementDecision.Decide(State(EngagementDirectionSource.Indicator, 150, idle: 7));
        Assert.Equal(EngagementAction.Turn, turn.Action);
        Assert.Equal(150, turn.Bearing);

        Assert.Equal(EngagementAction.Turn, EngagementDecision.Decide(State(EngagementDirectionSource.HealthBarBehind, -170, idle: 7)).Action);
        Assert.Equal(EngagementAction.Approach, EngagementDecision.Decide(State(EngagementDirectionSource.HealthBar, 8, idle: 7)).Action);
        Assert.Equal(EngagementAction.Turn, EngagementDecision.Decide(State(EngagementDirectionSource.HealthBar, 30, idle: 7)).Action);
        Assert.Equal(EngagementAction.Scan, EngagementDecision.Decide(State(EngagementDirectionSource.None, null, idle: 7)).Action);
    }

    [Fact]
    public void Boss_UsesStallLimitAndElevatedAbandons()
    {
        Assert.Equal(EngagementAction.Continue, EngagementDecision.Decide(State(EngagementDirectionSource.DamageCluster, 3, boss: true, idle: 5)).Action);
        Assert.Equal(EngagementAction.Approach, EngagementDecision.Decide(State(EngagementDirectionSource.DamageCluster, 3, boss: true, idle: 6.5)).Action);
        Assert.Equal(EngagementAction.AbandonElevated, EngagementDecision.Decide(State(EngagementDirectionSource.Indicator, 2, elevated: true)).Action);
    }
}

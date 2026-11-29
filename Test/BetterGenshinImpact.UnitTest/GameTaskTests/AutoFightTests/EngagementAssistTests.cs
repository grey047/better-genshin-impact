using BetterGenshinImpact.GameTask.AutoFight.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 接敌辅助（步骤 3）的规则测试：冲刺目标的远近分类和记忆（EngagementTracker），以及命令前做什么（EngagementAssistPolicy）。
/// 阈值见 Docs/design/auto-fight-engagement.md 步骤 2"远近的标尺"和步骤 3"第一轮实测"后的修改（2026-11-29）。
/// </summary>
public class EngagementAssistTests
{
    /// <summary>以画面坐标 (cx, cy) 为中心、给定长和高的普通血条</summary>
    private static EngagementBox Bar(int cx, int cy, int length, int thickness, float confidence = 0.9f)
        => new(new Rect(cx - length / 2, cy - thickness / 2, length, thickness), confidence);

    /// <summary>环上正右方（相对镜头 +90°）的指示标</summary>
    private static EngagementBox RightIndicator() => new(new Rect(1462, 509, 20, 20), 0.9f);

    /// <summary>构造一帧观测</summary>
    private static EngagementObservation Frame(double t, double? yaw = 0, EngagementBox[]? bars = null, Rect[]? damage = null,
        EngagementBox[]? indicators = null)
        => new(t, yaw, bars ?? [], indicators ?? [], null, damage ?? []);

    /// <summary>构造一个冲刺目标</summary>
    private static EngagementTarget Target(double seen = 10, bool inReach = false, bool elite = false, double? world = 90, int length = 50)
        => new(seen, 0, world, length, 6, elite, inReach);

    /// <summary>构造一帧判断结果，未指定的字段取"普通战斗、命中过、有一个现在看得见但够不着的目标"</summary>
    private static EngagementState State(double time = 10, bool hasHit = true, double? quiet = 0, EngagementTarget? target = null,
        double? outOfReach = 1.5, bool boss = false, bool elevated = false, bool noTarget = false,
        EngagementDirectionSource source = EngagementDirectionSource.HealthBar, double? indicatorWorld = null)
        => new(time, source, 0, 90, true, boss, hasHit, null, 0, elevated, null,
            quiet, noTarget ? null : target ?? Target(time), outOfReach, false, indicatorWorld);

    /// <summary>构造本场情况</summary>
    private static EngagementAssistContext Context(double now = 10, bool forced = false, double used = 0, double? sinceCheck = 10,
        double cooldown = 3, EngagementUnreachableMark[]? unreachable = null, bool sprintAllowed = true)
        => new(now, forced, used, sinceCheck, cooldown, unreachable ?? [], sprintAllowed);

    [Fact]
    public void Target_ClassifiesNormalAndEliteByLengthRatio()
    {
        // 小怪（长 ÷ 高约 10）：按最小的蕈兽定下限，长 ≥60 就算够得着
        Assert.True(new EngagementTracker().Update(Frame(0, bars: [Bar(960, 400, 65, 7)])).Target!.InReach);
        var farNormal = new EngagementTracker().Update(Frame(0, bars: [Bar(960, 400, 50, 6)])).Target!;
        Assert.False(farNormal.Elite);
        Assert.False(farNormal.InReach);

        // 大怪（长 ÷ 高 ≥13）：长 ≥125 才够得着，同样 120 长的血条对大怪来说还太远
        var nearElite = new EngagementTracker().Update(Frame(0, bars: [Bar(960, 400, 165, 9)])).Target!;
        Assert.True(nearElite.Elite);
        Assert.True(nearElite.InReach);
        var farElite = new EngagementTracker().Update(Frame(0, bars: [Bar(960, 400, 120, 8)])).Target!;
        Assert.True(farElite.Elite);
        Assert.False(farElite.InReach);
    }

    [Fact]
    public void Target_PicksClosestAfterNormalizingByClassAndRecordsWorldBearing()
    {
        // 小怪 55（差一点够到）比大怪 100（离 125 还远）更近
        var state = new EngagementTracker().Update(Frame(0, yaw: 100, bars: [Bar(1300, 380, 100, 7), Bar(700, 400, 55, 6)]));
        Assert.Equal(55, state.Target!.Length);
        Assert.True(state.Target.Bearing < 0);
        Assert.Equal(EngagementTracker.Wrap360(100 + state.Target.Bearing), state.Target.WorldBearing!.Value, 3);

        // 读不出朝向时没有世界方位
        Assert.Null(new EngagementTracker().Update(Frame(0, yaw: null, bars: [Bar(960, 400, 50, 6)])).Target!.WorldBearing);
    }

    [Fact]
    public void Target_IgnoresBarBehindCharacter()
    {
        // 画面中下方、靠近中间的血条是站在镜头和角色之间的怪，往前冲是远离它
        var state = new EngagementTracker().Update(Frame(0, bars: [Bar(960, 700, 50, 6)]));
        Assert.Null(state.Target);
        Assert.Null(state.OutOfReachSeconds);
    }

    [Fact]
    public void OutOfReach_SurvivesShortOcclusionAndResets()
    {
        var tracker = new EngagementTracker();
        Assert.Equal(0, tracker.Update(Frame(0, bars: [Bar(960, 400, 50, 6)])).OutOfReachSeconds);

        // 被特效挡住 0.5 秒：目标还记得，计时不断
        var hidden = tracker.Update(Frame(0.5));
        Assert.Equal(0, hidden.Target!.SeenTime);
        Assert.Equal(0.5, hidden.OutOfReachSeconds!.Value, 3);
        Assert.Equal(1.0, tracker.Update(Frame(1.0, bars: [Bar(960, 400, 52, 6)])).OutOfReachSeconds!.Value, 3);

        // 走近到够得着：清零
        Assert.Null(tracker.Update(Frame(1.25, bars: [Bar(960, 400, 70, 7)])).OutOfReachSeconds);

        // 又够不着，然后丢失超过 1.5 秒：清零
        Assert.Equal(0, tracker.Update(Frame(2, bars: [Bar(960, 400, 50, 6)])).OutOfReachSeconds);
        Assert.Null(tracker.Update(Frame(4)).OutOfReachSeconds);
    }

    [Fact]
    public void RotatingFrames_DoNotUpdateTarget()
    {
        var tracker = new EngagementTracker();
        Assert.False(tracker.Update(Frame(0, yaw: 0, bars: [Bar(960, 400, 50, 6)])).Rotating);

        // 镜头一帧转了 40°（持续索敌转圈）：扫到的血条不当目标，保留上一个
        var spinning = tracker.Update(Frame(0.25, yaw: 40, bars: [Bar(1200, 400, 45, 5)]));
        Assert.True(spinning.Rotating);
        Assert.Equal(0, spinning.Target!.SeenTime);
        Assert.Equal(50, spinning.Target.Length);

        // 停下来以后照常更新
        var settled = tracker.Update(Frame(0.5, yaw: 45, bars: [Bar(1200, 400, 45, 5)]));
        Assert.False(settled.Rotating);
        Assert.Equal(0.5, settled.Target!.SeenTime, 3);

        // 中间漏了很久的帧，朝向差再大也不算在转
        Assert.False(tracker.Update(Frame(3, yaw: 180, bars: [Bar(960, 400, 50, 6)])).Rotating);
    }

    [Fact]
    public void IndicatorWorldBearing_AveragesSteadyFramesOnly()
    {
        var tracker = new EngagementTracker();

        // 指示标在正右方，镜头朝向 0、10、20：世界方位 90、100、110，平均 100
        Assert.Null(tracker.Update(Frame(0, yaw: 0, indicators: [RightIndicator()])).IndicatorWorldBearing);
        Assert.Null(tracker.Update(Frame(0.25, yaw: 10, indicators: [RightIndicator()])).IndicatorWorldBearing);
        var state = tracker.Update(Frame(0.5, yaw: 20, indicators: [RightIndicator()]));
        Assert.Equal(EngagementDirectionSource.Indicator, state.Source);
        Assert.Equal(100, state.IndicatorWorldBearing!.Value, 1);

        // 镜头快速转动的帧不记（转到 200 时算出的 290 不进平均）
        Assert.Equal(100, tracker.Update(Frame(0.75, yaw: 200, indicators: [RightIndicator()])).IndicatorWorldBearing!.Value, 1);

        // 超过保留时长就没有方向了
        Assert.Null(tracker.Update(Frame(5, yaw: 200)).IndicatorWorldBearing);

        // 方向太分散时不给
        var scattered = new EngagementTracker();
        scattered.Update(Frame(0, yaw: 0, indicators: [RightIndicator()]));
        scattered.Update(Frame(1.2, yaw: 120, indicators: [RightIndicator()]));
        Assert.Null(scattered.Update(Frame(2.4, yaw: 240, indicators: [RightIndicator()])).IndicatorWorldBearing);
    }

    [Fact]
    public void QuietSeconds_CountsFromLastSignalOrHit()
    {
        var tracker = new EngagementTracker();
        Assert.Null(tracker.Update(Frame(0)).QuietSeconds);
        Assert.Equal(0, tracker.Update(Frame(1, bars: [Bar(960, 400, 90, 9)])).QuietSeconds);
        Assert.Equal(2.5, tracker.Update(Frame(3.5)).QuietSeconds!.Value, 3);

        // 只有伤害数字、没有血条，也算还有动静
        Assert.Equal(0, tracker.Update(Frame(4, damage: [new Rect(900, 500, 80, 30)])).QuietSeconds);
    }

    [Fact]
    public void ShouldEvaluate_AttackCommandsAlwaysOthersOncePerSecondNeverWhileKeysHeld()
    {
        var policy = new EngagementAssistPolicy();
        Assert.True(policy.ShouldEvaluate(true, false, 10, 9.9));
        Assert.False(policy.ShouldEvaluate(false, false, 10, 9.5));
        Assert.True(policy.ShouldEvaluate(false, false, 10, 9.0));
        Assert.True(policy.ShouldEvaluate(false, false, 10, null));

        // 策略按着键（keydown 之后、keyup 之前）时插入动作会打断连段
        Assert.False(policy.ShouldEvaluate(true, true, 10, null));
    }

    [Fact]
    public void Decide_ChecksFinishWhenQuietAfterHits()
    {
        var policy = new EngagementAssistPolicy();
        Assert.Equal(EngagementAssistAction.CheckFinish, policy.Decide(State(quiet: 3.2, noTarget: true), Context()).Action);

        // 不是冲刺角色也照样提前检查结束
        Assert.Equal(EngagementAssistAction.CheckFinish, policy.Decide(State(quiet: 3.2, noTarget: true), Context(sprintAllowed: false)).Action);

        // 安静得不够久、还没命中过、刚检查过、approach 指令触发时，都不提前检查
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(quiet: 2.5, noTarget: true), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(hasHit: false, quiet: 5, noTarget: true), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(quiet: 5, noTarget: true), Context(sinceCheck: 2)).Action);
        Assert.Equal(EngagementAssistAction.CheckFinish, policy.Decide(State(quiet: 5, noTarget: true), Context(sinceCheck: 7, cooldown: 6)).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(quiet: 5, noTarget: true), Context(sinceCheck: 5, cooldown: 6)).Action);
        Assert.NotEqual(EngagementAssistAction.CheckFinish, policy.Decide(State(quiet: 5, noTarget: true), Context(forced: true)).Action);
    }

    [Fact]
    public void Decide_SprintsWhenFreshTargetStaysOutOfReach()
    {
        var policy = new EngagementAssistPolicy();
        var sprint = policy.Decide(State(), Context());
        Assert.Equal(EngagementAssistAction.Sprint, sprint.Action);
        Assert.Equal(3, sprint.MaxSeconds);
        Assert.NotNull(sprint.Target);
        Assert.Equal(90.0, sprint.WorldBearing!.Value, 3);

        // 不是冲刺角色（或还没上场）不冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(), Context(sprintAllowed: false)).Action);

        // 够不着的时间还短：普通判断不冲，approach 指令照冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(outOfReach: 0.5), Context()).Action);
        Assert.Equal(EngagementAssistAction.Sprint, policy.Decide(State(outOfReach: 0), Context(forced: true)).Action);

        // 够得着、读不出朝向、怪在高处：不冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(target: Target(inReach: true)), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(target: Target(world: null)), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(elevated: true), Context()).Action);

        // 目标不是刚看到的（0.6 秒前、2 秒前）：不按记忆冲，approach 指令也不冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(target: Target(seen: 9.4)), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(target: Target(seen: 8)), Context(forced: true)).Action);

        // 识别结果过期不用
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(time: 8, target: Target(8)), Context(now: 10)).Action);
    }

    [Fact]
    public void Decide_SprintsTowardIndicatorWhenNoBarForAWhile()
    {
        var policy = new EngagementAssistPolicy();
        var onlyIndicator = State(noTarget: true, source: EngagementDirectionSource.Indicator, indicatorWorld: 30);
        var sprint = policy.Decide(onlyIndicator, Context());
        Assert.Equal(EngagementAssistAction.Sprint, sprint.Action);
        Assert.Null(sprint.Target);
        Assert.Equal(30.0, sprint.WorldBearing!.Value, 3);
        Assert.Equal(2, sprint.MaxSeconds);

        // 血条 1 秒前还看得到：先不按指示标冲；1.5 秒以上没有血条才冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(
            State(target: Target(seen: 9), source: EngagementDirectionSource.Indicator, indicatorWorld: 30), Context()).Action);
        Assert.Equal(EngagementAssistAction.Sprint, policy.Decide(
            State(target: Target(seen: 8), source: EngagementDirectionSource.Indicator, indicatorWorld: 30), Context()).Action);

        // 指示标方向不可靠、不是冲刺角色、怪在高处、刚判定走不过去的方位：不冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(
            State(noTarget: true, source: EngagementDirectionSource.Indicator), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(onlyIndicator, Context(sprintAllowed: false)).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(
            State(noTarget: true, elevated: true, source: EngagementDirectionSource.Indicator, indicatorWorld: 30), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(onlyIndicator, Context(unreachable: [new(5, 40)])).Action);
    }

    [Fact]
    public void Decide_RespectsSprintBudgetsAndUnreachableBearings()
    {
        var policy = new EngagementAssistPolicy();

        // 每场 12 秒：剩 0.5 秒时只冲 0.5 秒，用完就不冲
        Assert.Equal(0.5, policy.Decide(State(), Context(used: 11.5)).MaxSeconds, 3);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(), Context(used: 12)).Action);

        // 首领战 6 秒
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(boss: true), Context(used: 6)).Action);

        // 刚判定走不过去的方位（±20°、10 秒内）不冲；方位差得远或已过冷却就照冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(), Context(unreachable: [new(5, 100)])).Action);
        Assert.Equal(EngagementAssistAction.Sprint, policy.Decide(State(), Context(unreachable: [new(5, 150)])).Action);
        Assert.Equal(EngagementAssistAction.Sprint, policy.Decide(State(), Context(now: 10, unreachable: [new(-1, 90)])).Action);
    }

    [Fact]
    public void ParseSprintAvatars_SplitsCommonSeparators()
    {
        Assert.Equal(new[] { "七七", "薇斯纳", "钟离" }.OrderBy(n => n, StringComparer.Ordinal),
            EngagementAssistPolicy.ParseSprintAvatars(" 薇斯纳, 钟离；七七、 ").OrderBy(n => n, StringComparer.Ordinal));
        Assert.Empty(EngagementAssistPolicy.ParseSprintAvatars(null));
        Assert.Empty(EngagementAssistPolicy.ParseSprintAvatars("  "));
    }
}

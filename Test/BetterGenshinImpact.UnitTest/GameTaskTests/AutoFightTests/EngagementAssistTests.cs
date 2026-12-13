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

    /// <summary>环底部（身后）的指示标</summary>
    private static EngagementBox BottomIndicator() => new(new Rect(956, 930, 20, 20), 0.9f);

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
        EngagementDirectionSource source = EngagementDirectionSource.HealthBar, double? noProgress = 0,
        double bearing = 0)
        => new(time, source, bearing, 90, true, boss, hasHit, null, noProgress, elevated, null,
            quiet, noTarget ? null : target ?? Target(time), outOfReach, false);

    /// <summary>构造本场情况</summary>
    private static EngagementAssistContext Context(double now = 10, bool forced = false, double used = 0, double? sinceCheck = 10,
        double cooldown = 3, EngagementUnreachableMark[]? unreachable = null, bool sprintAllowed = true, bool opening = false,
        int searchStage = 0, EngagementGameVerdict? verdict = null, double? searchFound = null)
        => new(now, forced, used, sinceCheck, cooldown, unreachable ?? [], sprintAllowed, opening, searchStage, verdict, true, searchFound);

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
    public void IndicatorDirection_FollowsTheCurrentFrame()
    {
        // 不取平均：怪从右边绕到身后，方向下一帧就跟过去（2026-11-29 22:46 那场取 3 秒平均，晚了约 5 秒才转）
        var tracker = new EngagementTracker();
        var right = tracker.Update(Frame(0, yaw: 10, indicators: [RightIndicator()]));
        Assert.Equal(EngagementDirectionSource.Indicator, right.Source);
        Assert.Equal(100, right.WorldBearing!.Value, 1);

        var behind = tracker.Update(Frame(0.25, yaw: 10, indicators: [BottomIndicator()]));
        Assert.Equal(190, behind.WorldBearing!.Value, 1);
        Assert.False(behind.Elevated);
    }

    [Fact]
    public void FinalEnemyWorldBearings_CountsBackFromLastSighting()
    {
        var tracker = new EngagementTracker();
        Assert.Empty(tracker.FinalEnemyWorldBearings(6));

        // 镜头朝向 0：画面中间的血条世界方位约 0°；朝向 100 时约 100°；之后一直看不到敌人
        tracker.Update(Frame(0, yaw: 0, bars: [Bar(960, 400, 50, 6)]));
        tracker.Update(Frame(5, yaw: 100, bars: [Bar(960, 400, 50, 6)]));
        tracker.Update(Frame(5.25, yaw: 100, bars: [Bar(960, 400, 50, 6)]));
        tracker.Update(Frame(9, yaw: 100));

        // 按最后一次看到的时间（5.25 秒）往回 6 秒：两个方向都在，最近的在前；回看 3 秒只剩 100°
        var all = tracker.FinalEnemyWorldBearings(6);
        Assert.Equal(2, all.Count);
        Assert.Equal(100, all[0], 1);
        Assert.Equal(0, EngagementTracker.Wrap180(all[1]), 1);
        Assert.Single(tracker.FinalEnemyWorldBearings(3));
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
    public void Decide_NeverSprintsTowardIndicatorOnly()
    {
        // 只看得到指示标、画面里没有血条：不冲刺，转镜头交给持续索敌（2026-11-29 第二轮锄地实测第 8 场哨塔下盲冲 4 次）
        var policy = new EngagementAssistPolicy();
        Assert.Equal(EngagementAssistAction.None, policy.Decide(
            State(noTarget: true, source: EngagementDirectionSource.Indicator, bearing: 90), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(
            State(target: Target(seen: 8), source: EngagementDirectionSource.Indicator, bearing: 90), Context()).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(
            State(noTarget: true, source: EngagementDirectionSource.Indicator, bearing: 90), Context(opening: true)).Action);
    }

    [Fact]
    public void Decide_NeverWalksTowardIndicators_AndGivesUpWhenStalled()
    {
        // 2026-11-29 22:46 那场：顶部的箭头被当成正前方，朝它走了两次。顶部是高处；箭头只用来转镜头，不走
        var policy = new EngagementAssistPolicy();
        var top = State(noTarget: true, source: EngagementDirectionSource.Indicator, bearing: 5, elevated: true);
        var decision = policy.Decide(top, Context());
        Assert.Equal(EngagementAssistAction.None, decision.Action);
        Assert.Contains("高处", decision.Reason);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(top with { Elevated = false, Bearing = 120 }, Context()).Action);

        // 没有新命中满 20 秒、画面里也没有血条：先找怪（不知道最后看到怪的方向时原地转一圈），找过还没有才收工
        var stalled = State(time: 40, noTarget: true, source: EngagementDirectionSource.Indicator, noProgress: 21, bearing: 120);
        Assert.Equal(EngagementAssistAction.LookAround, policy.Decide(stalled, Context(now: 40)).Action);
        Assert.Equal(EngagementAssistAction.GiveUp, policy.Decide(stalled, Context(now: 40, searchStage: 2)).Action);
    }

    [Fact]
    public void Decide_OpeningSprintsWithoutWaitingForOutOfReach()
    {
        // 开打前第一次判断：刚看到的怪够不着就直接冲过去，不等"够不着"持续 1 秒
        var policy = new EngagementAssistPolicy();
        var opening = policy.Decide(State(outOfReach: 0), Context(opening: true));
        Assert.Equal(EngagementAssistAction.Sprint, opening.Action);
        Assert.Contains("开打前", opening.Reason);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(outOfReach: 0), Context()).Action);

        // 够得着、不是冲刺角色时开打前也不冲
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(target: Target(inReach: true), outOfReach: null), Context(opening: true)).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(State(outOfReach: 0), Context(opening: true, sprintAllowed: false)).Action);
    }

    [Fact]
    public void Decide_GivesUpWhenStalledWithoutBars()
    {
        var policy = new EngagementAssistPolicy();

        // 命中过以后 20 秒没有新命中，最近 3 秒画面里没有血条（只剩指示标，例如哨塔顶上的弓箭手）：放弃本场
        var tower = State(time: 40, noTarget: true, source: EngagementDirectionSource.Indicator, noProgress: 21, elevated: true);
        Assert.Equal(EngagementAssistAction.GiveUp, policy.Decide(tower, Context(now: 40, sprintAllowed: false)).Action);

        // 一直没打中过、也没有任何敌人迹象（怪藏在草里不过来）：从开打算起；先原地转一圈找，找过还没有才收工
        var grass = State(time: 23, hasHit: false, quiet: null, noTarget: true, source: EngagementDirectionSource.None, noProgress: null);
        Assert.Equal(EngagementAssistAction.LookAround, policy.Decide(grass, Context(now: 23)).Action);
        Assert.Equal(EngagementAssistAction.GiveUp, policy.Decide(grass, Context(now: 23, searchStage: 2)).Action);
        Assert.Equal(EngagementAssistAction.None, policy.Decide(grass with { Time = 15 }, Context(now: 15)).Action);

        // 时间还短、最近还看得到血条、首领战、approach 指令：不放弃
        Assert.NotEqual(EngagementAssistAction.GiveUp, policy.Decide(tower with { SecondsWithoutProgress = 15 }, Context(now: 40)).Action);
        Assert.NotEqual(EngagementAssistAction.GiveUp, policy.Decide(
            State(time: 40, target: Target(seen: 38), noProgress: 25), Context(now: 40)).Action);
        Assert.NotEqual(EngagementAssistAction.GiveUp, policy.Decide(tower with { BossFight = true }, Context(now: 40)).Action);
        Assert.NotEqual(EngagementAssistAction.GiveUp, policy.Decide(tower, Context(now: 40, forced: true)).Action);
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
    public void DecideEndVeto_BarJustSeen_KeepsFightingEvenAfterAHit()
    {
        // 2026-11-29 18:12:53 那场：认到过一个伤害数字（算打中过），判结束时血条 0.3 秒前还在画面里，怪头顶问号没进战
        var policy = new EngagementAssistPolicy();
        var veto = policy.DecideEndVeto(State(time: 10, hasHit: true, target: Target(seen: 9.7)), 10, 0, null);
        Assert.True(veto.Veto);
        Assert.Contains("血条", veto.Reason);

        // 没打中过也一样拦
        Assert.True(policy.DecideEndVeto(State(time: 10, hasHit: false, target: Target(seen: 9.7)), 10, 0, null).Veto);
    }

    [Fact]
    public void DecideEndVeto_NoRecentBar_LeavesItToTheOtherRules()
    {
        var policy = new EngagementAssistPolicy();

        // 血条是 1 秒以前看到的、没有目标、没有识别结果：这条规则不管（Reason 为 null），交给"没打中过就找一找"
        Assert.Equal(new EngagementEndVeto(false, null), policy.DecideEndVeto(State(time: 10, target: Target(seen: 8.5)), 10, 0, null));
        Assert.Equal(new EngagementEndVeto(false, null), policy.DecideEndVeto(State(time: 10, noTarget: true), 10, 0, null));
        Assert.Equal(new EngagementEndVeto(false, null), policy.DecideEndVeto(null, 10, 0, null));
    }

    [Fact]
    public void Decide_EnemyBodyOnly_LeavesTurningToSeek()
    {
        // 只有模型看到怪：没有距离标尺，不冲，由持续索敌转过去
        var policy = new EngagementAssistPolicy();
        var decision = policy.Decide(State(noTarget: true, source: EngagementDirectionSource.EnemyBody, bearing: 30), Context());
        Assert.Equal(EngagementAssistAction.None, decision.Action);
        Assert.Contains("怪物模型", decision.Reason);
    }

    [Fact]
    public void DecideEndVeto_StopsAfterThirtySecondsOrFourVetoes()
    {
        // 用户 2026-11-29："30 秒打不到就走"：从第一次拦下算起 30 秒、或者拦够 4 次，画面里还有血条也照常结束
        var policy = new EngagementAssistPolicy();
        var bar = State(time: 40, target: Target(seen: 39.8));
        Assert.True(policy.DecideEndVeto(bar, 40, 3, 11).Veto);

        var late = policy.DecideEndVeto(bar, 40, 1, 10);
        Assert.False(late.Veto);
        Assert.Contains("30 秒", late.Reason);

        var many = policy.DecideEndVeto(bar, 40, 4, 35);
        Assert.False(many.Veto);
        Assert.Contains("4 次", many.Reason);
    }

    [Fact]
    public void Decide_SearchesTowardLastSightingBeforeGivingUp()
    {
        var policy = new EngagementAssistPolicy();

        // 至冬第 7 场：21 秒没有新命中，横梁挡住了怪，最后一次看到怪是 21 秒前：收工前先朝那边找过去
        var blocked = State(time: 67, target: Target(seen: 46, world: 226), noProgress: 21, source: EngagementDirectionSource.None)
            with { LastSighting = new EngagementSighting(46, 226, EngagementDirectionSource.HealthBar) };
        var search = policy.Decide(blocked, Context(now: 67, sprintAllowed: false));
        Assert.Equal(EngagementAssistAction.Search, search.Action);
        Assert.Null(search.Target);
        Assert.Equal(226, search.WorldBearing);
        Assert.Equal(6, search.MaxSeconds);
        Assert.Contains("原地转向", search.Reason);

        // 去过了：原地转一圈；转过了：放弃
        Assert.Equal(EngagementAssistAction.LookAround, policy.Decide(blocked, Context(now: 67, searchStage: 1)).Action);
        Assert.Equal(EngagementAssistAction.GiveUp, policy.Decide(blocked, Context(now: 67, searchStage: 2)).Action);

        // 30 秒以前看到的：方向没有参考价值，原地转一圈
        Assert.Equal(EngagementAssistAction.LookAround, policy.Decide(blocked with
        {
            Target = Target(seen: 30, world: 226), LastSighting = new EngagementSighting(30, 226, EngagementDirectionSource.HealthBar),
        }, Context(now: 67)).Action);
        // 方向刚判定走不过去也照样原地转过去看：找怪不跑，不受影响（2026-12-11 起）
        Assert.Equal(EngagementAssistAction.Search, policy.Decide(blocked,
            Context(now: 67, unreachable: [new EngagementUnreachableMark(60, 230)])).Action);

        // 刚找到怪（转一圈看到了箭头）：宽限期内不收工，先让持续索敌转过去打；过了宽限期还打不中照样收工（须弥丘丘人营地第 2 场）
        Assert.NotEqual(EngagementAssistAction.GiveUp, policy.Decide(blocked, Context(now: 67, searchStage: 2, searchFound: 64)).Action);
        Assert.Equal(EngagementAssistAction.GiveUp, policy.Decide(blocked, Context(now: 67, searchStage: 2, searchFound: 58)).Action);

        // 只看得到顶部的箭头（怪在高处）：找也打不到，直接放弃
        Assert.Equal(EngagementAssistAction.GiveUp, policy.Decide(blocked with { Elevated = true }, Context(now: 67)).Action);
    }

    [Fact]
    public void Decide_SearchesWhenGameSaysFightingButNothingIsVisible()
    {
        var policy = new EngagementAssistPolicy();

        // 至冬第 7 场 50 秒前后：最后一次看到怪是 3 秒前（怪物模型，225°），游戏 1 秒前还说在战斗：不等 20 秒，现在就找过去
        var unseen = State(time: 50.5, quiet: 3.4, noTarget: true, source: EngagementDirectionSource.None, noProgress: 3.8)
            with { LastSighting = new EngagementSighting(47.1, 225, EngagementDirectionSource.EnemyBody) };
        var fighting = new EngagementGameVerdict(49.5, false);
        var search = policy.Decide(unseen, Context(now: 50.5, verdict: fighting));
        Assert.Equal(EngagementAssistAction.Search, search.Action);
        Assert.Equal(225, search.WorldBearing);
        Assert.Contains("游戏还在战斗", search.Reason);
        Assert.Contains("怪物模型", search.Reason);

        // 游戏的判断早于"看不到怪"开始（那时还看得到怪）、游戏说已结束、还没问过游戏：先做结束检测
        Assert.Equal(EngagementAssistAction.CheckFinish, policy.Decide(unseen, Context(now: 50.5, verdict: new EngagementGameVerdict(46, false))).Action);
        Assert.Equal(EngagementAssistAction.CheckFinish, policy.Decide(unseen, Context(now: 50.5, verdict: new EngagementGameVerdict(49.5, true))).Action);
        Assert.Equal(EngagementAssistAction.CheckFinish, policy.Decide(unseen, Context(now: 50.5)).Action);

        // 已经找完一轮、首领战、approach 指令：不找
        Assert.Equal(EngagementAssistAction.CheckFinish, policy.Decide(unseen, Context(now: 50.5, verdict: fighting, searchStage: 2)).Action);
        Assert.NotEqual(EngagementAssistAction.Search, policy.Decide(unseen with { BossFight = true }, Context(now: 50.5, verdict: fighting)).Action);
        Assert.NotEqual(EngagementAssistAction.Search, policy.Decide(unseen, Context(now: 50.5, verdict: fighting, forced: true)).Action);

        // 还看得到怪（不安静）：照常打
        Assert.NotEqual(EngagementAssistAction.Search, policy.Decide(unseen with { QuietSeconds = 0.5 }, Context(now: 50.5, verdict: fighting)).Action);
    }

    [Fact]
    public void Tracker_RemembersLastSightingAndPlayerBox()
    {
        var tracker = new EngagementTracker();

        // 看到血条：记下方位；之后什么都没有也保留
        var seen = tracker.Update(Frame(0, yaw: 100, bars: [Bar(960, 400, 65, 7)]));
        Assert.Equal(EngagementDirectionSource.HealthBar, seen.LastSighting!.Source);
        Assert.Equal(100, seen.LastSighting.WorldBearing, 1);
        var empty = tracker.Update(Frame(1, yaw: 100));
        Assert.Equal(0, empty.LastSighting!.Time);

        // 只有顶部的箭头（怪在高处）：不记
        var top = tracker.Update(Frame(2, yaw: 100, indicators: [new EngagementBox(new Rect(956, 88, 20, 20), 0.9f)]));
        Assert.True(top.Elevated);
        Assert.Equal(0, top.LastSighting!.Time);

        // 玩家框：模型跑了才有，取最高的一个
        Assert.False(empty.BodyRan);
        var body = tracker.Update(Frame(3, yaw: 100) with
        {
            Players = [new EngagementBox(new Rect(900, 500, 120, 300), 0.8f), new EngagementBox(new Rect(100, 500, 50, 80), 0.9f)],
        });
        Assert.True(body.BodyRan);
        Assert.Equal(300, body.Player!.Value.Height);
    }

    [Fact]
    public void DecideStick_WalksTowardWhatIsKnownAndStopsWhenClose()
    {
        var policy = new EngagementAssistPolicy();
        var tracker = new EngagementTrackerOptions();

        // 看得见血条、还没贴着：朝血条走，带上目标
        var near = policy.DecideStick(State(target: Target(seen: 10, length: 80, world: 120)), 10, [], tracker, 1.5);
        Assert.Equal(EngagementAssistAction.Walk, near.Action);
        Assert.NotNull(near.Target);
        Assert.Equal(120, near.WorldBearing);
        Assert.Equal(1.5, near.MaxSeconds);

        // 已经到停止长度（小怪 100）：不走
        Assert.Equal(EngagementAssistAction.None, policy.DecideStick(State(target: Target(seen: 10, length: 105)), 10, [], tracker, 1.5).Action);

        // 只看得到箭头、只有怪物模型看到怪：朝它走，没有目标
        var arrow = policy.DecideStick(State(noTarget: true, source: EngagementDirectionSource.Indicator), 10, [], tracker, 1.5);
        Assert.Equal(EngagementAssistAction.Walk, arrow.Action);
        Assert.Null(arrow.Target);
        Assert.Equal(90, arrow.WorldBearing);
        Assert.Equal(EngagementAssistAction.Walk,
            policy.DecideStick(State(noTarget: true, source: EngagementDirectionSource.EnemyBody), 10, [], tracker, 1.5).Action);

        // 都看不到：20 秒内看到过血条就朝它最后的方向走（至冬第 7 场横梁挡住了血条），再早就不走
        var remembered = policy.DecideStick(State(time: 30, target: Target(seen: 18, world: 226), source: EngagementDirectionSource.None),
            30, [], tracker, 1.5);
        Assert.Equal(EngagementAssistAction.Walk, remembered.Action);
        Assert.Equal(226, remembered.WorldBearing);
        Assert.Null(remembered.Target);
        Assert.Equal(EngagementAssistAction.None, policy.DecideStick(
            State(time: 40, target: Target(seen: 18), source: EngagementDirectionSource.None), 40, [], tracker, 1.5).Action);

        // 怪在高处、识别结果过期、方向刚判定走不过去：不走
        Assert.Equal(EngagementAssistAction.None, policy.DecideStick(State(elevated: true), 10, [], tracker, 1.5).Action);
        Assert.Equal(EngagementAssistAction.None, policy.DecideStick(State(time: 5), 10, [], tracker, 1.5).Action);
        Assert.Equal(EngagementAssistAction.None, policy.DecideStick(State(target: Target(seen: 10, world: 90, length: 80)), 10,
            [new EngagementUnreachableMark(9, 95)], tracker, 1.5).Action);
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

using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 移动规则（CombatMovePolicy，v5 设计 5.3"边走边打"，第 3 步）的规则测试：朝盯住的怪走、够得着就站住、冲一下按次数、走不通就记方向
/// </summary>
public class CombatMovePolicyTests
{
    /// <summary>玩家框：高 300，底边在 800</summary>
    private static readonly Rect Player = new(900, 500, 120, 300);

    /// <summary>近战、不冲刺、没在走</summary>
    private static readonly CombatMoveContext Melee = new(true, false, false);

    /// <summary>画面正中的怪框：高 h、底边在 bottom（远处的怪框小、底边靠上）</summary>
    private static Rect Body(int h, int bottom, int centerX = 960) => new(centerX - 40, bottom - h, 80, h);

    /// <summary>敌人表里的一只怪</summary>
    private static EnemyTrackView Track(int id, double world, Rect? body = null, Rect? bar = null, bool engaged = true,
        EnemyTrackState state = EnemyTrackState.Live, double age = 0, bool topBar = false) =>
        new(id, state, engaged, world, body, bar, topBar, false, age, null, null);

    /// <summary>一帧敌人表</summary>
    private static EnemyTableSnapshot Snap(double t, params EnemyTrackView[] tracks) => new(t, tracks, 0, 0, 0, 0, false, true, t, null);

    /// <summary>盯住的怪</summary>
    private static EnemyFocusTarget Focus(int id, double world, EnemyFocusKind kind = EnemyFocusKind.OnScreen) => new(id, world, kind, 0);

    [Fact]
    public void Move_WalksTowardFarTargetInFront_AndStopsWhenAnyEngagedEnemyIsInReach()
    {
        var policy = new CombatMovePolicy(new EngagementTrackerOptions());

        // 远处的怪：框高比 0.2（够得着要 0.6），在正前方 → 走
        var far = policy.Update(Snap(0, Track(1, 90, Body(60, 450))), Focus(1, 90), 90, Player, true, Melee);
        Assert.True(far.Walk);
        Assert.Equal(1, far.TargetId);
        Assert.Equal(0.333, far.Closeness!.Value, 3);

        // 另一只已仇恨的怪走到身边（框高比 0.67、底边和角色差不多）：站住打，不管盯的是谁
        var near = policy.Update(Snap(0.25, Track(1, 90, Body(60, 450)), Track(2, 70, Body(200, 750, 700))), Focus(1, 90), 90, Player, true, Melee);
        Assert.False(near.Walk);
        Assert.Equal(2, near.TargetId);

        // 框高够了但离得远（底边在角色上方 1.5 个玩家高）：还要走
        var tallFar = policy.Update(Snap(0.5, Track(1, 90, Body(200, 350))), Focus(1, 90), 90, Player, true, Melee);
        Assert.True(tallFar.Walk);

        // 框够高、底边在角色上方 1 个玩家高：差一点，挥刀多半打空，继续走近（2026-12-12 前算够得着）
        Assert.True(policy.Update(Snap(0.75, Track(1, 90, Body(200, 500))), Focus(1, 90), 90, Player, true, Melee).Walk);

        // 没框到角色、只有血条：小怪血条 60 像素就算够得着；顶部血条（离得很近的高个子怪）也算
        var barPolicy = new CombatMovePolicy(new EngagementTrackerOptions());
        Assert.True(barPolicy.Update(Snap(0, Track(1, 90, bar: new Rect(940, 300, 40, 8))), Focus(1, 90), 90, null, true, Melee).Walk);
        Assert.False(barPolicy.Update(Snap(0.25, Track(1, 90, bar: new Rect(930, 300, 64, 8))), Focus(1, 90), 90, null, true, Melee).Walk);
        Assert.False(barPolicy.Update(Snap(0.5, Track(1, 90, bar: new Rect(900, 60, 160, 10), topBar: true)), Focus(1, 90), 90, null, true, Melee).Walk);
    }

    [Fact]
    public void Mover_TapSkillDoesNotBlockWalking_ButHoldSkillChargeAndBurstDo()
    {
        // 点按 E、普攻、等待可以边走边放；长按 E、大招、重击要站住
        foreach (var free in new[] { "e", "attack(0.6)", "wait(0.5)" })
        {
            Assert.Null(CombatMover.BlockingName(new CombatCommand("钟离", free)));
        }

        foreach (var blocking in new[] { "e(hold)", "q", "charge(0.5)" })
        {
            Assert.NotNull(CombatMover.BlockingName(new CombatCommand("钟离", blocking)));
        }
    }

    [Fact]
    public void Move_StandsForRangedUnknownMenuBossBodyOnlyAndTargetsAtTheEdge()
    {
        var policy = new CombatMovePolicy(new EngagementTrackerOptions());
        var snap = Snap(0, Track(1, 90, Body(60, 450)));

        Assert.False(policy.Update(snap, Focus(1, 90), 90, Player, true, new CombatMoveContext(false, false, false)).Walk);
        Assert.False(policy.Update(snap, Focus(1, 90), 90, Player, true, new CombatMoveContext(null, false, false)).Walk);
        Assert.False(policy.Update(snap, Focus(1, 90), 90, Player, false, Melee).Walk);
        Assert.False(policy.Update(snap with { BossVisible = true }, Focus(1, 90), 90, Player, true, Melee).Walk);
        Assert.False(policy.Update(snap, null, 90, Player, true, Melee).Walk);

        // 只有模型看到的怪（没仇恨）不走过去
        var bodyOnly = Snap(0.25, Track(1, 90, Body(60, 450), engaged: false));
        Assert.False(policy.Update(bodyOnly, Focus(1, 90, EnemyFocusKind.BodyOnly), 90, Player, true, Melee).Walk);

        // 怪在画面右边 40° 左右：先等持续索敌转过去
        var edge = Snap(0.5, Track(1, 130, Body(60, 450, 1550)));
        var decision = policy.Update(edge, Focus(1, 130), 90, Player, true, Melee);
        Assert.False(decision.Walk);
        Assert.Contains("等镜头转过去", decision.Reason);
    }

    [Fact]
    public void Move_WalkingWithoutGettingCloser_BlocksThatDirectionForTenSeconds()
    {
        var policy = new CombatMovePolicy(new EngagementTrackerOptions());
        var walking = new CombatMoveContext(true, false, true);

        // 真的在走、怪一直一样远：走满 2 秒（中间远近只涨了不到 10%）记为走不通
        double t = 0;
        CombatMoveDecision decision;
        do
        {
            decision = policy.Update(Snap(t, Track(1, 90, Body(t < 1 ? 60 : 63, 450))), Focus(1, 90), 90, Player, true, walking);
            t += 0.25;
        } while (decision.Walk && t < 5);

        Assert.InRange(t, 2.0, 2.6);
        Assert.Contains("走不通", decision.Reason);
        Assert.Equal(1, policy.BlockedCount);

        // 这个方向附近（30° 以内）换了一只怪也不走；离开 30° 的照走
        Assert.False(policy.Update(Snap(t, Track(2, 110, Body(60, 450))), Focus(2, 110), 110, Player, true, walking).Walk);
        Assert.True(policy.Update(Snap(t + 0.25, Track(3, 150, Body(60, 450))), Focus(3, 150), 150, Player, true, walking).Walk);

        // 10 秒后忘掉
        Assert.True(policy.Update(Snap(t + 10.5, Track(2, 110, Body(60, 450))), Focus(2, 110), 110, Player, true, Melee).Walk);

        // 只记录（没真的在走）时不判走不通
        var shadow = new CombatMovePolicy(new EngagementTrackerOptions());
        for (t = 0; t < 5; t += 0.25)
        {
            Assert.True(shadow.Update(Snap(t, Track(1, 90, Body(60, 450))), Focus(1, 90), 90, Player, true, Melee).Walk);
        }

        // 执行器发现爬墙、踩空时记下的方向也不走
        shadow.Block(5, 90, "在爬墙");
        Assert.False(shadow.Update(Snap(5.25, Track(1, 90, Body(60, 450))), Focus(1, 90), 90, Player, true, Melee).Walk);
    }

    [Fact]
    public void Move_OffScreenTarget_NeedsSettleFacingAndFreshDirection_ThenGivesUpAfterThreeSeconds()
    {
        // 第一版默认不朝画面外的怪走：看不见的怪由找怪原地转向去找
        var defaults = new CombatMovePolicy(new EngagementTrackerOptions());
        Assert.False(defaults.Update(Snap(0, Track(1, 90)), Focus(1, 90, EnemyFocusKind.Arrow), 90, Player, true, Melee).Walk);
        var lostDefault = defaults.Update(Snap(1, Track(1, 90)), Focus(1, 90, EnemyFocusKind.Arrow), 90, Player, true, Melee);
        Assert.False(lostDefault.Walk);
        Assert.Contains("原地转向", lostDefault.Reason);

        // 打开以后的规则
        var policy = new CombatMovePolicy(new EngagementTrackerOptions(), new CombatMoveOptions { OffscreenWalk = true });
        var walking = new CombatMoveContext(true, false, true);

        // 刚盯上的箭头先不走（只出现一两帧的箭头不追）
        Assert.False(policy.Update(Snap(0, Track(1, 90)), Focus(1, 90, EnemyFocusKind.Arrow), 90, Player, true, walking).Walk);

        // 盯了 0.5 秒、镜头没朝着它：等转过去
        Assert.False(policy.Update(Snap(0.5, Track(1, 90)), Focus(1, 90, EnemyFocusKind.Arrow), 40, Player, true, walking).Walk);

        // 朝着它（差 20° 以内）、箭头新鲜：走
        Assert.True(policy.Update(Snap(0.75, Track(1, 90)), Focus(1, 90, EnemyFocusKind.Arrow), 80, Player, true, walking).Walk);

        // 箭头 0.6 秒没出现了：不按箭头走
        Assert.False(policy.Update(Snap(1.0, Track(1, 90, age: 0.6)), Focus(1, 90, EnemyFocusKind.Arrow), 90, Player, true, walking).Walk);

        // 刚丢的怪 3 秒内按最后的方位走，再旧就不走
        Assert.True(policy.Update(Snap(1.25, Track(1, 90, state: EnemyTrackState.Lost, age: 2)), Focus(1, 90, EnemyFocusKind.Remembered), 90, Player, true, walking).Walk);
        Assert.False(policy.Update(Snap(1.5, Track(1, 90, state: EnemyTrackState.Lost, age: 3.5)), Focus(1, 90, EnemyFocusKind.Remembered), 90, Player, true, walking).Walk);

        // 朝画面外的方位真的走满 3 秒还没在画面里看到：这个方向记为走不通
        var t = 1.75;
        CombatMoveDecision decision;
        do
        {
            decision = policy.Update(Snap(t, Track(1, 90)), Focus(1, 90, EnemyFocusKind.Arrow), 90, Player, true, walking);
            t += 0.25;
        } while (decision.Walk && t < 8);

        Assert.Contains("走不通", decision.Reason);
        Assert.Equal(1, policy.BlockedCount);
    }

    [Fact]
    public void Move_TargetLostRightAfterBeingInReach_DoesNotWalkPastIt()
    {
        // 这条规则只在打开"朝画面外的怪走"时起作用
        var policy = new CombatMovePolicy(new EngagementTrackerOptions(), new CombatMoveOptions { OffscreenWalk = true });

        // 1 号贴着打（够得着），然后被技能特效挡住看不到了：不朝它最后的方位往前走
        Assert.False(policy.Update(Snap(0, Track(1, 90, Body(200, 750))), Focus(1, 90), 90, Player, true, Melee).Walk);
        var lost = policy.Update(Snap(1, Track(1, 90, state: EnemyTrackState.Lost, age: 0.5)), Focus(1, 90, EnemyFocusKind.Remembered), 90, Player, true, Melee);
        Assert.False(lost.Walk);
        Assert.Contains("刚才还够得着", lost.Reason);

        // 远处丢的怪（最后看到时够不着）：打开朝画面外走以后照常按最后的方位走
        var far = new CombatMovePolicy(new EngagementTrackerOptions(), new CombatMoveOptions { OffscreenWalk = true });
        Assert.True(far.Update(Snap(0, Track(1, 90, Body(60, 450))), Focus(1, 90), 90, Player, true, Melee).Walk);
        Assert.True(far.Update(Snap(1, Track(1, 90, state: EnemyTrackState.Lost, age: 0.5)), Focus(1, 90, EnemyFocusKind.Remembered), 90, Player, true, Melee).Walk);
    }

    [Fact]
    public void Move_DashesOnlyForSprintAvatar_WhenClearlyFar_WithCooldownAndBudget()
    {
        // 这里只看冲一下的次数和间隔，把"走了没变近"放宽，免得先记成走不通
        var policy = new CombatMovePolicy(new EngagementTrackerOptions(), new CombatMoveOptions { StuckSeconds = 100 });
        var sprinter = new CombatMoveContext(true, true, true);

        // 不是冲刺角色：只走不冲
        var noSprint = policy.Update(Snap(0, Track(1, 90, Body(60, 450))), Focus(1, 90), 90, Player, true, new CombatMoveContext(true, false, true));
        Assert.Equal(0, noSprint.DashSeq);

        // 冲刺角色：先走 0.3 秒再冲一下；之后 1.5 秒内不再冲；每场最多冲 6 下
        var seqs = new List<int>();
        for (var t = 0.25; t < 30; t += 0.25)
        {
            seqs.Add(policy.Update(Snap(t, Track(1, 90, Body(60, 450))), Focus(1, 90), 90, Player, true, sprinter).DashSeq);
        }

        Assert.Equal(1, seqs[1]);
        Assert.Equal(1, seqs[6]);
        Assert.Equal(policy.Options.DashBudget, seqs[^1]);

        // 不远了（远近 ≥0.6，即框高比 ≥0.36）不冲
        var nearPolicy = new CombatMovePolicy(new EngagementTrackerOptions());
        for (var t = 0.0; t < 2; t += 0.25)
        {
            Assert.Equal(0, nearPolicy.Update(Snap(t, Track(1, 90, Body(120, 450))), Focus(1, 90), 90, Player, true, sprinter).DashSeq);
        }
    }
}

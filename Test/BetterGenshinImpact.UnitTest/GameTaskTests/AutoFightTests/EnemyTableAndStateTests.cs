using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 战斗 v5 第 1、2 步（2026-12-11，Docs/design/auto-fight-engagement-v5.md）：敌人表（EnemyTable）、战斗状态判断（CombatStateArbiter），
/// 以及第 0 步统一的转向标定（CameraTurn）
/// </summary>
public class EnemyTableAndStateTests
{
    /// <summary>以 (cx, top) 为中心上沿的怪身体框</summary>
    private static EngagementBox Body(int cx, int top, int width = 120, int height = 200, float confidence = 0.8f) =>
        new(new Rect(cx - width / 2, top, width, height), confidence);

    /// <summary>以 (cx, cy) 为中心的血条框</summary>
    private static EngagementBox Bar(int cx, int cy, int width = 80, float confidence = 0.8f) =>
        new(new Rect(cx - width / 2, cy - 4, width, 8), confidence);

    /// <summary>一帧敌人表输入</summary>
    private static EnemyTableInput Frame(double time, double? yaw = 0, IReadOnlyList<EngagementBox>? bars = null,
        IReadOnlyList<EngagementBox>? enemies = null, IReadOnlyList<EngagementBox>? arrows = null, IReadOnlyList<Rect>? damage = null,
        int? boss = null, bool mainUi = true, bool rotating = false, IReadOnlyList<EngagementBox>? players = null) =>
        new(new EngagementObservation(time, yaw, bars ?? [], arrows ?? [], boss, damage ?? [], enemies ?? [], players ?? []), mainUi, rotating);

    [Fact]
    public void Table_PairsBarWithBody_AndKeepsTopBarWithBodyAsNearEnemy()
    {
        var table = new EnemyTable();

        // 普通怪：血条在身体框上方 → 同一只怪，已仇恨
        var snap = table.Update(Frame(0.25, bars: [Bar(900, 380)], enemies: [Body(900, 400)]));
        var track = Assert.Single(snap.Tracks);
        Assert.True(track.Engaged);
        Assert.NotNull(track.Body);
        Assert.NotNull(track.Bar);
        Assert.Equal(1, snap.BarsWithBody);

        // 离得很近的高个子怪：头顶血条在画面顶部（中心 Y < 120），下面有身体框 → 不当首领，仍是这只怪
        snap = table.Update(Frame(0.5, bars: [Bar(905, 90)], enemies: [Body(905, 110, 300, 700)]));
        track = Assert.Single(snap.Tracks);
        Assert.True(track.TopBar);
        Assert.Equal(1, snap.TopBarsWithBody);
        Assert.NotNull(snap.LastAliveTime);
    }

    [Fact]
    public void CloseUpBar_WithoutBodyOrYolo_IsANearEngagedEnemyOnScreen()
    {
        // 怪贴脸：血条放大成 35 像素厚、被特效挡成两截，钉在画面顶部；首领固定血条（Y 83、厚 7）、正常血条、左侧界面、小红点都不算
        Rect[] red = [new(264, 44, 300, 35), new(620, 44, 298, 35), new(758, 83, 346, 7), new(900, 300, 80, 6), new(60, 50, 90, 20), new(458, 44, 2, 2)];
        var near = CombatColorRecognition.FindCloseUpBar(red);
        Assert.Equal(new Rect(264, 44, 654, 35), near);
        Assert.Null(CombatColorRecognition.FindCloseUpBar(red[2..]));

        // YOLO 和怪物模型都没看到它：照样有一只已仇恨、在画面里、贴脸的怪，也算"还有怪"
        var table = new EnemyTable();
        var frame = Frame(0.25, yaw: 100);
        var snap = table.Update(frame with { Observation = frame.Observation with { CloseUpBar = near } });
        var track = Assert.Single(snap.Tracks);
        Assert.True(track is { Engaged: true, TopBar: true, Bar: not null });
        Assert.Equal(0.25, snap.LastAliveTime);

        // YOLO 也看到同一条时不重复算，有身体框就配上
        frame = Frame(0.5, yaw: 100, bars: [Bar(591, 60, 600)], enemies: [Body(600, 90, 700, 800)]);
        snap = table.Update(frame with { Observation = frame.Observation with { CloseUpBar = near } });
        track = Assert.Single(snap.Tracks);
        Assert.True(track is { TopBar: true, Body: not null });
        Assert.Equal(1, snap.Bars);
    }

    [Fact]
    public void FollowableBar_IgnoresSpecksAndFixedBossBarFragments()
    {
        // 普通血条（包括快没血的）可以追
        Assert.True(CombatColorRecognition.IsFollowableBar(new Rect(900, 300, 80, 6)));
        Assert.True(CombatColorRecognition.IsFollowableBar(new Rect(900, 300, 4, 5)));
        // 一两个像素的红点、固定位置的首领血条和它被挡剩下的碎块不追
        Assert.False(CombatColorRecognition.IsFollowableBar(new Rect(458, 44, 2, 2)));
        Assert.False(CombatColorRecognition.IsFollowableBar(new Rect(758, 83, 346, 7)));
        Assert.False(CombatColorRecognition.IsFollowableBar(new Rect(874, 83, 179, 7)));
    }

    [Fact]
    public void Table_BodyOnlyEnemyIsNotEngaged_AndExpires()
    {
        var table = new EnemyTable();
        var snap = table.Update(Frame(0.25, enemies: [Body(1200, 400)]));
        var track = Assert.Single(snap.Tracks);
        Assert.False(track.Engaged);
        // 只有模型看到的怪不算"还有怪"：远处没发现角色的怪不能拦收尾
        Assert.Null(snap.LastAliveTime);

        snap = table.Update(Frame(2.5));
        Assert.Empty(snap.Tracks);
    }

    [Fact]
    public void Table_EnemyDisappearsWhileCameraFacesIt_IsDead_ButTurningAwayIsOnlyLost()
    {
        var table = new EnemyTable();
        table.Update(Frame(0.25, yaw: 100, bars: [Bar(960, 300)]));

        // 镜头还对着它，1.5 秒看不到 → 死了
        table.Update(Frame(1.0, yaw: 100));
        var snap = table.Update(Frame(2.0, yaw: 100));
        Assert.Equal(EnemyTrackState.Dead, Assert.Single(snap.Tracks).State);
        Assert.Single(table.DeathBearings());

        // 另一只：镜头转开了 → 只是暂时看不到
        var other = new EnemyTable();
        other.Update(Frame(0.25, yaw: 100, bars: [Bar(960, 300)]));
        other.Update(Frame(1.0, yaw: 220));
        snap = other.Update(Frame(2.0, yaw: 220));
        Assert.Equal(EnemyTrackState.Lost, Assert.Single(snap.Tracks).State);

        // 8 秒以后作废
        snap = other.Update(Frame(9.0, yaw: 220));
        Assert.Empty(snap.Tracks);
    }

    [Fact]
    public void Table_FollowsEnemyAcrossCameraTurn_ByWorldBearing()
    {
        var table = new EnemyTable();
        // 镜头朝 0° 时怪在画面右边（约 +18°）；镜头右转 18° 后它到了画面中间：同一只怪
        table.Update(Frame(0.25, yaw: 0, bars: [Bar(1187, 300)]));
        var snap = table.Update(Frame(0.5, yaw: 18, bars: [Bar(960, 300)]));
        Assert.Single(snap.Tracks);
    }

    [Fact]
    public void Table_ArrowJoinsOffscreenEnemy_AndTopArrowMeansElevated()
    {
        var table = new EnemyTable();
        table.Update(Frame(0.25, yaw: 0, bars: [Bar(960, 300)]));
        // 镜头右转 90°：怪在左边画面外，左侧箭头并入这只怪
        var left = new EngagementBox(new Rect(966 - 506 - 15, 519 - 15, 30, 30), 0.9f);
        var snap = table.Update(Frame(0.5, yaw: 90, arrows: [left]));
        var track = Assert.Single(snap.Tracks);
        Assert.Equal(EnemyTrackState.Live, track.State);
        Assert.False(track.Elevated);

        // 只有环顶部的箭头：新建一只在高处的怪
        var top = new EngagementBox(new Rect(966 - 15, 519 - 421 - 15, 30, 30), 0.9f);
        var high = new EnemyTable().Update(Frame(0.25, yaw: 0, arrows: [top]));
        Assert.True(Assert.Single(high.Tracks).Elevated);
    }

    [Fact]
    public void Arbiter_ConfirmsOnlyAfterEnemiesGoQuiet_AndBacksOffWhenGameSaysFighting()
    {
        var table = new EnemyTable();
        var arbiter = new CombatStateArbiter(0);

        // 有怪：不按 L
        for (var t = 0.25; t <= 3; t += 0.25)
        {
            arbiter.Observe(table.Update(Frame(t, bars: [Bar(960, 300)])), true);
        }

        Assert.Equal(CombatPhase.Engaged, arbiter.Phase);
        Assert.False(arbiter.Advise(3).Confirm);

        // 怪没了，安静不到 1 秒：不按；够了：按一次
        arbiter.Observe(table.Update(Frame(3.25)), true);
        arbiter.Observe(table.Update(Frame(3.75)), true);
        Assert.False(arbiter.Advise(3.75).Confirm);
        arbiter.Observe(table.Update(Frame(4.5)), true);
        Assert.Equal(CombatPhase.Clearing, arbiter.Phase);
        Assert.True(arbiter.Advise(4.5).Confirm);

        // 游戏说还在战斗：同一段安静里 3 秒内不再问
        arbiter.OnVerdict(4.8, false);
        arbiter.Observe(table.Update(Frame(5.5)), true);
        Assert.False(arbiter.Advise(5.5).Confirm);
        arbiter.Observe(table.Update(Frame(7.0)), true);
        Assert.False(arbiter.Advise(7.0).Confirm);
        arbiter.Observe(table.Update(Frame(8.0)), true);
        Assert.True(arbiter.Advise(8.0).Confirm);
    }

    [Fact]
    public void Arbiter_QuietTimeOnlyCountsMainUi_AndEmptyPointConfirmsAfterThreeSeconds()
    {
        var table = new EnemyTable();
        var arbiter = new CombatStateArbiter(0);

        // 开打后一直在大招动画里（不在主界面）：不算安静
        arbiter.Observe(table.Update(Frame(1.0, mainUi: false)), false);
        arbiter.Observe(table.Update(Frame(2.5, mainUi: false)), false);
        Assert.False(arbiter.Advise(2.5).Confirm);

        // 回到主界面，什么都没看到满 3 秒：这个点多半没有怪，按一次 L
        arbiter.Observe(table.Update(Frame(3.5)), true);
        arbiter.Observe(table.Update(Frame(4.5)), true);
        Assert.False(arbiter.Advise(4.5).Confirm);
        arbiter.Observe(table.Update(Frame(5.5)), true);
        Assert.Equal(CombatPhase.NotEngaged, arbiter.Phase);
        Assert.True(arbiter.Advise(5.5).Confirm);
    }

    [Fact]
    public void Arbiter_EmptyPointAsksEarlier_OnlyWhenNothingWasEverSeen()
    {
        // 开打以来什么迹象都没有（空战斗点）：2.2 秒就问，不等到补完盾、放完三 E
        var table = new EnemyTable();
        var empty = new CombatStateArbiter(0);
        empty.Observe(table.Update(Frame(1.0)), true);
        empty.Observe(table.Update(Frame(2.0)), true);
        Assert.False(empty.Advise(2.0).Confirm);
        empty.Observe(table.Update(Frame(2.3)), true);
        Assert.True(empty.Advise(2.3).Confirm);

        // 有过还没仇恨的怪物框：怪可能正在走过来，照旧等满 3 秒
        var withBody = new EnemyTable();
        var sign = new CombatStateArbiter(0);
        var first = withBody.Update(Frame(1.0, enemies: [new EngagementBox(new Rect(900, 400, 80, 160), 0.8f)]));
        Assert.Null(first.LastAliveTime);
        Assert.NotEmpty(first.Tracks);
        sign.Observe(first, true);
        sign.Observe(withBody.Update(Frame(2.0)), true);
        sign.Observe(withBody.Update(Frame(2.5)), true);
        Assert.False(sign.Advise(2.5).Confirm);
        sign.Observe(withBody.Update(Frame(3.1)), true);
        Assert.True(sign.Advise(3.1).Confirm);
    }

    [Fact]
    public void Arbiter_SafetyConfirmWhenEvidenceNeverStops()
    {
        var table = new EnemyTable();
        var arbiter = new CombatStateArbiter(0);
        for (var t = 0.25; t <= 21; t += 0.25)
        {
            arbiter.Observe(table.Update(Frame(t, bars: [Bar(960, 300)])), true);
        }

        // 一直有"怪"、20 秒没确认过：兜底按一次
        Assert.True(arbiter.Advise(21).Confirm);
        arbiter.OnVerdict(21.5, false);
        Assert.False(arbiter.Advise(22).Confirm);
    }

    [Fact]
    public void PauseTriggersBriefly_RestoresOnce_AndKeepsOuterPause()
    {
        var context = new RunnerContext();

        // 外层没暂停：按 L 期间暂停，结束后恢复；重复释放不会多减
        var pause = context.PauseTriggersBriefly();
        Assert.Equal(1, context.AutoPickTriggerStopCount);
        pause.Dispose();
        pause.Dispose();
        Assert.Equal(0, context.AutoPickTriggerStopCount);

        // 外层已经暂停（战斗中关掉自动拾取）：只还自己那一次
        using var outer = context.PauseTriggersBriefly();
        context.PauseTriggersBriefly().Dispose();
        Assert.Equal(1, context.AutoPickTriggerStopCount);

        // 期间被清零：恢复时不减成负数
        var late = context.PauseTriggersBriefly();
        context.Reset();
        late.Dispose();
        Assert.Equal(0, context.AutoPickTriggerStopCount);
    }

    [Fact]
    public void CameraTurnCalibration_UsesMedianOfRecentTurns_AndRejectsBadSamples()
    {
        var calibration = new CameraTurnCalibration(20);

        // 小角度、方向反了、大角度转身（镜头跟不满）、算出来离谱的：都不收
        Assert.False(calibration.Learn(100, 5));
        Assert.False(calibration.Learn(600, -30));
        Assert.False(calibration.Learn(3000, 140));
        Assert.False(calibration.Learn(1500, 30));
        Assert.Equal(20, calibration.UnitsPerDegree);

        // 正常样本：取中位数（初值算一个样本）
        Assert.True(calibration.Learn(660, 30));   // 22
        Assert.Equal(21, calibration.UnitsPerDegree, 3);
        Assert.True(calibration.Learn(630, 30));   // 21
        Assert.Equal(21, calibration.UnitsPerDegree, 3);

        // 一次坏读数（技能带着镜头转，量到每度 13）不会把标定拉偏：原来和旧值各占一半，会直接掉到 17（须弥那组 13～30 来回跳）
        Assert.True(calibration.Learn(390, 30));   // 13
        Assert.Equal(20.5, calibration.UnitsPerDegree, 3);
        Assert.True(calibration.Learn(900, 30));   // 30
        Assert.Equal(21, calibration.UnitsPerDegree, 3);
    }

    [Fact]
    public void CameraTurn_ConvertsDegreesWithSharedCalibration()
    {
        // 换算和边走边转（不改进程内共用的标定，免得影响别的测试）
        Assert.Equal((int)Math.Round(45 * CameraTurn.UnitsPerDegree), CameraTurn.Units(45));
        Assert.Equal(0, CameraTurn.NudgeUnits(0.5));
        Assert.True(CameraTurn.NudgeUnits(20) > 0);
        Assert.True(CameraTurn.NudgeUnits(-20) < 0);
    }
}

using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

/// <summary>
/// P2 事实判断与 P3 接近控制。场景取自 2026-11-01 实机实验和 trial5：
/// F 提示下消失即拾取、召唤物遮挡后恢复、脚边消失、F 提示无人按、走不过去、转镜头后的身份保持
/// </summary>
public class ScanPickApproachTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

    private static Rect Pillar(int cx, int bottom, int height = 160) => new(cx - 15, bottom - height, 30, height);

    private static ScanPickObservation Obs(IEnumerable<Rect> pillars, bool prompt = false, double? camera = null, long picks = 0)
    {
        var frame = new ScanPickTargetFilter(includeOre: false).Update(pillars.Select(r => new BgiYoloDetection("drops", 0.8f, r)), 1920, 1080);
        return new ScanPickObservation(frame, 1920, 1080, prompt, camera, picks);
    }

    private static ScanPickObservation Obs(Rect pillar, bool prompt = false, double? camera = null, long picks = 0) =>
        Obs([pillar], prompt, camera, picks);

    private static ScanPickObservation Empty(long picks = 0) => Obs([], picks: picks);

    [Fact]
    public void Tracker_TargetGoneRightAfterAutoPickWithPrompt_IsAcquired()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(960, 870), prompt: true), ScanPickMotion.None);
        var facts = tracker.Update(Empty(picks: 1), ScanPickMotion.None);

        Assert.Contains(facts, f => f.State == PickupTargetState.Acquired && f.Evidence == "autopick");
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void Tracker_AutoPickOneObservationBeforeLoss_IsAcquired()
    {
        // 实机 2026-11-01 第 2 轮 #2：F 提示下已按交互键，下一次观察目标才消失
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(895, 606), picks: 15), ScanPickMotion.None);
        tracker.Update(Obs(Pillar(819, 761), prompt: true, picks: 17), new ScanPickMotion(0, 500, 0));
        var facts = tracker.Update(Empty(picks: 17), ScanPickMotion.None);

        Assert.Contains(facts, f => f.State == PickupTargetState.Acquired && f.Evidence == "autopick-just-before");
    }

    [Fact]
    public void Tracker_FarTargetLostWhileOtherItemsArePicked_IsNotAcquired()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(950, 300)), ScanPickMotion.None);
        var facts = tracker.Update(Empty(picks: 2), new ScanPickMotion(0, 400, 0));

        Assert.DoesNotContain(facts, f => f.State == PickupTargetState.Acquired);
        Assert.Equal(PickupTargetState.Occluded, tracker.Current!.State);
    }

    [Fact]
    public void Tracker_WalkingTowardOffCentreTarget_KeepsIdentityDespitePerspectiveShift()
    {
        // 实机 2026-11-01 第 1 轮：左转 102 后前进，目标从 790 向外移到 512（走近时偏离中心的物体继续外移）
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(790, 612, 207)), ScanPickMotion.None);
        var id = tracker.Current!.Id;

        tracker.Update(Obs(Pillar(512, 777, 302)), new ScanPickMotion(-102, 500, 0));

        Assert.Equal(id, tracker.Current!.Id);
    }

    [Fact]
    public void Tracker_PickedTargetIsNotReplacedByFartherPillarBehindIt()
    {
        // 实机 2026-11-01 23:19 第 2 轮：近处目标被拾取，下一帧旁边更远的光柱顶替了它的编号
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(861, 584, 166), prompt: true, picks: 12), ScanPickMotion.None);
        var facts = tracker.Update(Obs(Pillar(707, 310, 94), picks: 13), new ScanPickMotion(0, 250, 0));

        Assert.Contains(facts, f => f.State == PickupTargetState.Acquired);
        Assert.Contains(facts, f => f.State == PickupTargetState.Visible && f.Evidence == "new");
    }

    [Fact]
    public void Tracker_PromptAlreadyThereWhileTargetFar_IsForeignAndDoesNotStopTheApproach()
    {
        // 实机 2026-11-01 23:27：锅的"烹饪"提示一直在，目标走近后被当成自己的 F 提示干等，最后被跳过
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        tracker.Update(Obs(Pillar(950, 300), prompt: true), ScanPickMotion.None);
        tracker.Update(Obs(Pillar(950, 320), prompt: true), new ScanPickMotion(0, 400, 0));
        Assert.True(tracker.ForeignPrompt);

        var near = Obs(Pillar(1060, 560), prompt: true);
        tracker.Update(near, new ScanPickMotion(0, 400, 0));

        Assert.False(tracker.Current!.PromptSeen);
        Assert.Equal(ScanPickActionKind.Walk, controller.Decide(tracker, near, TimeSpan.Zero).Kind);
    }

    [Fact]
    public void Tracker_ForeignPromptClearsWhenAutoPickPresses()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(950, 300), prompt: true), ScanPickMotion.None);
        tracker.Update(Obs(Pillar(950, 320), prompt: true), ScanPickMotion.None);
        tracker.Update(Obs(Pillar(1060, 560), prompt: true, picks: 1), new ScanPickMotion(0, 400, 0));

        Assert.False(tracker.ForeignPrompt);
    }

    [Fact]
    public void Tracker_CreepingForwardAgainstAnObstacle_CountsAsStuckAndTriggersAJump()
    {
        // 实机 2026-11-01 23:27：被锅挡住时框底 393→407 一点点挪，旧规则每次 +15 都算进展
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(974, 380)), ScanPickMotion.None);
        ScanPickObservation obs = Obs(Pillar(974, 380));
        foreach (var bottom in new[] { 382, 393, 400 })
        {
            obs = Obs(Pillar(974, bottom));
            tracker.Update(obs, new ScanPickMotion(0, 400, 0));
        }

        Assert.Equal(ScanPickTracker.StuckSteps, tracker.Current!.StepsWithoutProgress);
        Assert.Equal(ScanPickActionKind.Jump, new ScanPickController(Budget).Decide(tracker, obs, TimeSpan.Zero).Kind);
    }

    [Fact]
    public void Tracker_StackedItemsKeepTargetWhilePickingContinues()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(960, 870), prompt: true), ScanPickMotion.None);
        for (var picks = 1; picks <= 6; picks++)
        {
            tracker.Update(Obs(Pillar(960, 870), prompt: true, picks: picks), ScanPickMotion.None);
        }

        Assert.Equal(PickupTargetState.Visible, tracker.Current!.State);
        Assert.Equal(0, tracker.Current.PromptFramesWithoutPick);
    }

    [Fact]
    public void Tracker_MidScreenLossThenReappear_KeepsSameTarget()
    {
        // trial5 0097→0098：召唤物挡住真实掉落物一帧
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(900, 600)), ScanPickMotion.None);
        var id = tracker.Current!.Id;

        tracker.Update(Empty(), ScanPickMotion.None);
        Assert.Equal(PickupTargetState.Occluded, tracker.Current!.State);

        tracker.Update(Obs(Pillar(920, 610)), ScanPickMotion.None);
        Assert.Equal(id, tracker.Current!.Id);
        Assert.Equal(PickupTargetState.Visible, tracker.Current.State);
    }

    [Fact]
    public void Tracker_MidScreenLossForThreeObservations_IsGone()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(900, 600)), ScanPickMotion.None);
        tracker.Update(Empty(), ScanPickMotion.None);
        tracker.Update(Empty(), ScanPickMotion.None);
        var facts = tracker.Update(Empty(), ScanPickMotion.None);

        Assert.Contains(facts, f => f.State == PickupTargetState.Gone);
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void Tracker_LostAtFeetThenAutoPick_IsAcquired()
    {
        // trial5 0081→0082：目标从画面底边出画
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(940, 960)), ScanPickMotion.None);
        var lost = tracker.Update(Empty(), ScanPickMotion.None);
        Assert.Contains(lost, f => f.State == PickupTargetState.NearField && f.Evidence == "lost-at-feet");

        var picked = tracker.Update(Empty(picks: 1), new ScanPickMotion(0, 0, 120));
        Assert.Contains(picked, f => f.State == PickupTargetState.Acquired);
    }

    [Fact]
    public void Tracker_PromptWithoutAnyPick_IsSkippedAndItsBearingIgnored()
    {
        var tracker = new ScanPickTracker();
        for (var i = 0; i < 6 && tracker.Current is not { State: PickupTargetState.Skipped }; i++)
        {
            tracker.Update(Obs(Pillar(960, 870), prompt: true, camera: 100), ScanPickMotion.None);
        }

        Assert.Equal(PickupTargetState.Skipped, Assert.Single(tracker.Finished).State);
        tracker.Update(Obs(Pillar(970, 870), camera: 100), ScanPickMotion.None);
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void Tracker_StuckEvenAfterJumpAndBothSidesteps_IsUnreachable()
    {
        // 隔水或悬崖下的光柱（trial5 0100）、或被大型模型挡住：走了也不变近。依次跳、左移、右移，仍不行才放弃
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        var obs = Obs(Pillar(960, 400));
        tracker.Update(obs, ScanPickMotion.None);
        var detours = new List<ScanPickAction>();
        var outcomes = new List<PickupTargetState>();
        for (var i = 0; i < 30 && tracker.Current != null; i++)
        {
            var action = controller.Decide(tracker, obs, TimeSpan.Zero);
            if (action.Kind is ScanPickActionKind.Jump or ScanPickActionKind.Sidestep)
            {
                detours.Add(action);
            }

            outcomes.AddRange(tracker.Update(obs, action.Motion).Select(f => f.State));
        }

        Assert.Equal([ScanPickActionKind.Jump, ScanPickActionKind.Sidestep, ScanPickActionKind.Sidestep], detours.Select(d => d.Kind));
        Assert.Equal([0, -1, 1], detours.Select(d => d.SideDir));
        Assert.Contains(PickupTargetState.Unreachable, outcomes);
    }

    [Fact]
    public void Tracker_TurnCompensation_KeepsIdentityAcrossLargeScreenShift()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(1500, 300)), ScanPickMotion.None);
        var id = tracker.Current!.Id;

        // 远处目标右转 300 个鼠标单位，画面中左移约 430 像素，超过不补偿时 350 的门限
        tracker.Update(Obs(Pillar(1080, 300)), new ScanPickMotion(300, 0, 0));

        Assert.Equal(id, tracker.Current!.Id);
        Assert.Equal(PickupTargetState.Visible, tracker.Current.State);
    }

    [Fact]
    public void Tracker_PureTurn_LearnsHowFarThisTargetMovesPerMouseUnit()
    {
        // 实机 2026-11-01 23:13 第 1 轮：近处目标左转 293 单位只右移 176 像素（约 1.66 单位/像素）
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(472, 600)), ScanPickMotion.None);
        Assert.Equal(1.5, tracker.Current!.UnitsPerPixel);

        tracker.Update(Obs(Pillar(648, 563)), new ScanPickMotion(-293, 0, 0));

        Assert.InRange(tracker.Current!.UnitsPerPixel, 1.55, 1.62);
    }

    [Theory]
    [InlineData(40, 400, 0)] // 远处已在中心附近
    [InlineData(300, 400, 300)] // 远处对准正中
    [InlineData(150, 600, 0)] // 近处已在两侧安全带内
    [InlineData(30, 600, -120)] // 近处太靠中间，会被角色挡住：往外拉到 150
    [InlineData(-500, 600, -350)] // 近处偏得太远：拉回到 -150
    public void Controller_AimError_NearTargetsStayBesideTheCharacter(double ex, double bottom, double expected)
    {
        Assert.Equal(expected, ScanPickController.AimError(ex, bottom));
    }

    [Fact]
    public void Controller_NearTargetLostRightInFront_TakesOneMoreSmallStep()
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        tracker.Update(Obs(Pillar(1060, 600)), ScanPickMotion.None);
        var empty = Empty();
        tracker.Update(empty, new ScanPickMotion(0, 300, 0));

        var action = controller.Decide(tracker, empty, TimeSpan.Zero);

        Assert.Equal(ScanPickActionKind.Walk, action.Kind);
        Assert.Equal(150, action.WalkMs);
    }

    [Fact]
    public void Tracker_DoesNotSwitchToNearerNewTargetWhileCurrentIsVisible()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(700, 500)), ScanPickMotion.None);
        var id = tracker.Current!.Id;

        tracker.Update(Obs([Pillar(960, 880), Pillar(720, 520)]), ScanPickMotion.None);

        Assert.Equal(id, tracker.Current!.Id);
    }

    [Theory]
    [InlineData(1700, 600, ScanPickActionKind.Turn)]
    [InlineData(1000, 400, ScanPickActionKind.Run)]
    [InlineData(1100, 560, ScanPickActionKind.Walk)]
    [InlineData(960, 990, ScanPickActionKind.StepBack)]
    public void Controller_VisibleTarget_TurnsFirstThenWalks(int cx, int bottom, ScanPickActionKind expected)
    {
        var tracker = new ScanPickTracker();
        var obs = Obs(Pillar(cx, bottom));
        tracker.Update(obs, ScanPickMotion.None);

        var action = new ScanPickController(Budget).Decide(tracker, obs, TimeSpan.Zero);

        Assert.Equal(expected, action.Kind);
        if (expected == ScanPickActionKind.Turn)
        {
            Assert.True(action.TurnDx > 0);
        }

        if (expected == ScanPickActionKind.Run)
        {
            Assert.Equal(0, action.TurnDx);
        }

        if (expected == ScanPickActionKind.Walk)
        {
            Assert.Equal(300, action.WalkMs);
        }
    }

    [Fact]
    public void Controller_PromptInRange_WaitsForAutoPick()
    {
        var tracker = new ScanPickTracker();
        var obs = Obs(Pillar(960, 860), prompt: true);
        tracker.Update(obs, ScanPickMotion.None);

        var action = new ScanPickController(Budget).Decide(tracker, obs, TimeSpan.Zero);

        Assert.Equal(ScanPickActionKind.Wait, action.Kind);
    }

    [Fact]
    public void Controller_Occluded_WaitsThenTurnsTowardLastSide()
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        tracker.Update(Obs(Pillar(500, 600)), ScanPickMotion.None);

        var empty = Empty();
        tracker.Update(empty, ScanPickMotion.None);
        Assert.Equal(ScanPickActionKind.Wait, controller.Decide(tracker, empty, TimeSpan.Zero).Kind);

        tracker.Update(empty, ScanPickMotion.None);
        var turn = controller.Decide(tracker, empty, TimeSpan.Zero);
        Assert.Equal(ScanPickActionKind.Turn, turn.Kind);
        Assert.True(turn.TurnDx < 0);
    }

    [Fact]
    public void Controller_NoTargetsForAFullTurn_FinishesAsCleared()
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        var empty = Empty();
        var searches = 0;
        ScanPickAction action;
        while ((action = controller.Decide(tracker, empty, TimeSpan.Zero)).Kind == ScanPickActionKind.Search)
        {
            searches++;
        }

        Assert.Equal(ScanPickActionKind.Finish, action.Kind);
        Assert.Equal(ScanPickExitReason.Cleared, action.Reason);
        Assert.Equal(14, searches);
    }

    [Fact]
    public void Controller_TimeUpWhileApproaching_ExtendsOnceThenStops()
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        var obs = Obs(Pillar(960, 500));
        tracker.Update(obs, ScanPickMotion.None);

        Assert.Equal(ScanPickActionKind.Walk, controller.Decide(tracker, obs, Budget + TimeSpan.FromSeconds(1)).Kind);
        Assert.True(controller.Extended);

        var late = controller.Decide(tracker, obs, Budget + TimeSpan.FromSeconds(8));
        Assert.Equal(ScanPickActionKind.Finish, late.Kind);
        Assert.Equal(ScanPickExitReason.TimeoutWithTargets, late.Reason);
    }
}

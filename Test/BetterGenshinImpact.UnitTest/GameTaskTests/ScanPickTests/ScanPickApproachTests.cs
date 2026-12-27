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
    public void Controller_NoTargets_LooksTowardHintBearingsBeforeSweeping()
    {
        // 接敌监视记下怪最后出现在 100° 和 20°（视野朝向 10°）：20° 已经在画面里不用转，先转去 100°，之后才按固定角度转圈
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget, [100, 20]);
        var empty = Obs([], camera: 10);
        tracker.Update(empty, ScanPickMotion.None);

        // 大角度转身闭环转到位（TargetYaw），TurnDx 只是给追踪器预测画面位移的估计量
        var first = controller.Decide(tracker, empty, TimeSpan.Zero);
        Assert.Equal(ScanPickActionKind.TurnTo, first.Kind);
        Assert.Equal(100, first.TargetYaw);
        Assert.Equal((int)Math.Round(90 * ScanPickTracker.MouseUnitsPerDegree), first.TurnDx);

        var turned = Obs([], camera: 100);
        tracker.Update(turned, new ScanPickMotion(first.TurnDx, 0, 0));
        Assert.Equal(ScanPickActionKind.Search, controller.Decide(tracker, turned, TimeSpan.FromSeconds(1)).Kind);

        // 往左边的提示方向转是负的；读不出视野朝向时不消耗提示，照旧转圈
        Assert.True(new ScanPickController(Budget, [300]).Decide(tracker, empty, TimeSpan.Zero).TurnDx < 0);
        var blind = new ScanPickController(Budget, [100]);
        Assert.Equal(ScanPickActionKind.Search, blind.Decide(tracker, Empty(), TimeSpan.Zero).Kind);
        Assert.Equal(ScanPickActionKind.TurnTo, blind.Decide(tracker, empty, TimeSpan.FromSeconds(1)).Kind);
    }

    [Fact]
    public void Tracker_LetGoAfter4bLed_DropsTargetWithoutConclusionAndPicksAgain()
    {
        // 4b 接手把人从柱子上带下来：原来追的那件和画面对不上了。放下不算结论，下一眼看到哪件就重新追哪件，之前的"没进展"不带过来
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(960, 500)), ScanPickMotion.None);
        tracker.Update(Obs(Pillar(960, 500)), new ScanPickMotion(0, 400, 0));
        var before = tracker.Current!;
        Assert.True(before.StepsWithoutProgress > 0);

        tracker.LetGo();
        Assert.Null(tracker.Current);
        Assert.Empty(tracker.Finished);

        tracker.Update(Obs(Pillar(700, 520)), ScanPickMotion.None);
        Assert.NotEqual(before.Id, tracker.Current!.Id);
        Assert.Equal(PickupTargetState.Visible, tracker.Current.State);
        Assert.Equal(0, tracker.Current.StepsWithoutProgress);
        Assert.Empty(tracker.Finished);
    }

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
        Assert.Equal(ScanPickActionKind.Run, controller.Decide(tracker, near, TimeSpan.Zero).Kind);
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

        // 只跳一次，不再左右横移（2026-11-29 用户：看起来是"瞎拐弯"）
        Assert.Equal([ScanPickActionKind.Jump], detours.Select(d => d.Kind));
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
    [InlineData(40, 0)] // 已在中心附近
    [InlineData(300, 300)] // 对准正中
    [InlineData(-150, -150)] // 近处也对准正中，不再偏开 150 像素（2026-11-29 用户："接触之前要偏一下"）
    public void Controller_AimError_AlwaysAimsAtTheCentre(double ex, double expected)
    {
        Assert.Equal(expected, ScanPickController.AimError(ex));
    }

    [Fact]
    public void Controller_TargetVanishingBehindCharacter_KeepsRunningStraight()
    {
        // 2026-11-29 第三轮锄地实测：跑向正前方的目标，框底到 300～430 就钻到人物身后检测不到了
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        tracker.Update(Obs(Pillar(980, 400)), ScanPickMotion.None);
        var empty = Empty();
        var facts = tracker.Update(empty, new ScanPickMotion(0, 400, 0));

        Assert.Contains(facts, f => f.State == PickupTargetState.Occluded && f.Evidence == "behind-character");
        var action = controller.Decide(tracker, empty, TimeSpan.Zero);
        Assert.Equal(ScanPickActionKind.Run, action.Kind);
        Assert.Equal(0, action.TurnDx);
    }

    [Fact]
    public void Tracker_BehindCharacter_PickedWhileRunningThrough_IsAcquired()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(980, 380), picks: 3), ScanPickMotion.None);
        for (var i = 0; i < 7; i++)
        {
            tracker.Update(Empty(picks: 3), new ScanPickMotion(0, 400, 0));
        }

        // 远处（框底 380）的目标被挡住以后接着走，不会三次就判丢；走了一阵后自动拾取按键，算捡到了
        Assert.Equal(PickupTargetState.Occluded, tracker.Current!.State);
        var picked = tracker.Update(Empty(picks: 4), new ScanPickMotion(0, 400, 0));
        Assert.Contains(picked, f => f.State == PickupTargetState.Acquired);
    }

    [Fact]
    public void BehindCharacter_PromptAppears_StopsAndWaitsForAutoPick()
    {
        // 用户（2026-11-29）："被挡住的情况下也继续走，直到看到交互界面出来为止"
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        tracker.Update(Obs(Pillar(970, 420)), ScanPickMotion.None);
        tracker.Update(Empty(), new ScanPickMotion(0, 400, 0));
        Assert.Equal(ScanPickActionKind.Run, controller.Decide(tracker, Empty(), TimeSpan.Zero).Kind);

        // F 提示出来（目标框已经被挡住看不见）：不算别人的提示，停下等
        var prompt = Obs([], prompt: true);
        tracker.Update(prompt, new ScanPickMotion(0, 400, 0));
        tracker.Update(prompt, ScanPickMotion.None);
        Assert.False(tracker.ForeignPrompt);
        Assert.Equal(ScanPickActionKind.Wait, controller.Decide(tracker, prompt, TimeSpan.Zero).Kind);

        var picked = tracker.Update(Obs([], prompt: true, picks: 1), ScanPickMotion.None);
        Assert.Contains(picked, f => f.State == PickupTargetState.Acquired);
    }

    [Fact]
    public void Controller_LostAtFeet_StepsBackAndRaisesCamera()
    {
        // 第四轮第 16 次扫描：脚下的物品只抬镜头露不出来（4 次只挪了十几像素），要后退一小步同时抬高镜头
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        tracker.Update(Obs(Pillar(940, 960)), ScanPickMotion.None);
        var empty = Empty();
        tracker.Update(empty, ScanPickMotion.None);

        var action = controller.Decide(tracker, empty, TimeSpan.Zero);
        Assert.Equal(ScanPickActionKind.StepBack, action.Kind);
        Assert.True(action.PitchDy > 0);

        // 目标有了结论、手上没目标：先把镜头放回原来的高度再找
        tracker.Update(empty, action.Motion);
        tracker.Update(empty, ScanPickMotion.None);
        tracker.Update(empty, ScanPickMotion.None);
        tracker.Update(empty, ScanPickMotion.None);
        Assert.Null(tracker.Current);
        var back = controller.Decide(tracker, empty, TimeSpan.Zero);
        Assert.Equal(ScanPickActionKind.Raise, back.Kind);
        Assert.Equal(-action.PitchDy, back.PitchDy);
    }

    [Fact]
    public void Tracker_BehindCharacter_ReappearingAtFeet_KeepsTargetThenFallsBackToNearField()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(940, 520)), ScanPickMotion.None);
        var id = tracker.Current!.Id;
        tracker.Update(Empty(), new ScanPickMotion(0, 400, 0));

        // 跑过头以后在人物脚下又出现（框底更低、框更高）：还是同一个目标
        tracker.Update(Obs(Pillar(960, 860, 260)), new ScanPickMotion(0, 400, 0));
        Assert.Equal(id, tracker.Current!.Id);
        Assert.Equal(PickupTargetState.Visible, tracker.Current.State);

        // 再被挡住、一直没捡到也没再出现：跑完这段转为"脚边"，交给后退压低视角的找回
        var other = new ScanPickTracker();
        other.Update(Obs(Pillar(940, 520)), ScanPickMotion.None);
        var facts = new List<ScanPickFact>();
        for (var i = 0; i < 8; i++)
        {
            facts.AddRange(other.Update(Empty(), new ScanPickMotion(0, 400, 0)));
        }

        Assert.Contains(facts, f => f.State == PickupTargetState.NearField && f.Evidence == "passed-behind-character");
        Assert.Equal(PickupTargetState.NearField, other.Current!.State);
    }

    [Fact]
    public void Tracker_TurnWithBoxHeightJitter_KeepsIdentity()
    {
        // 2026-11-29 第三轮锄地第 1 次扫描：右转 405 后同一根光柱的框高 196→137（0.70 倍），原来按 0.7 的下限判成别的东西
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(1410, 361, 196)), ScanPickMotion.None);
        var id = tracker.Current!.Id;

        tracker.Update(Obs(Pillar(936, 352, 137)), new ScanPickMotion(405, 0, 0));

        Assert.Equal(id, tracker.Current!.Id);
        Assert.Equal(PickupTargetState.Visible, tracker.Current.State);
    }

    [Fact]
    public void Tracker_RaisingCameraWhileWalking_DoesNotSwapToAFartherPillar()
    {
        // 2026-11-29 第四轮实测第 2 次扫描：脚边目标 (1159,658) 边走边抬镜头后，被认成了远处 (697,289) 的另一根光柱
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(1159, 658, 226)), ScanPickMotion.None);
        var id = tracker.Current!.Id;

        tracker.Update(Obs(Pillar(697, 289, 245)), new ScanPickMotion(179, 200, 60));

        Assert.Equal(id, tracker.Current!.Id);
        Assert.NotEqual(PickupTargetState.Visible, tracker.Current.State);

        // 同一根光柱抬镜头后往上挪了一点，照样认得出
        var same = new ScanPickTracker();
        same.Update(Obs(Pillar(950, 400)), ScanPickMotion.None);
        same.Update(Obs(Pillar(955, 380)), new ScanPickMotion(0, 400, 60));
        Assert.Equal(PickupTargetState.Visible, same.Current!.State);
    }

    [Fact]
    public void Tracker_ChasingAFarPillar_SwitchesToAMuchNearerDrop()
    {
        // 同一次扫描：追着框底 357 的远处光柱跑，脚边 (1356,651) 的掉落物一直没管，跑远以后就丢下了
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(629, 359, 254)), ScanPickMotion.None);
        var farId = tracker.Current!.Id;

        var facts = tracker.Update(Obs([Pillar(888, 357, 255), Pillar(1089, 623, 204), Pillar(1356, 651, 235)]), new ScanPickMotion(-298, 400, 0));

        Assert.Contains(facts, f => f.TargetId == farId && f.Evidence == "deferred-for-nearer");
        Assert.NotEqual(farId, tracker.Current!.Id);
        Assert.Equal(651, tracker.Current.Box.Bottom);
    }

    [Fact]
    public void Tracker_PillarAtTheSkyline_IsNotTakenAsANewTarget()
    {
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(947, 90, 80)), ScanPickMotion.None);
        Assert.Null(tracker.Current);

        tracker.Update(Obs([Pillar(947, 90, 80), Pillar(1300, 650)]), ScanPickMotion.None);
        Assert.Equal(650, tracker.Current!.Box.Bottom);
    }

    [Fact]
    public void Tracker_FarPillarThatDoesNotGetCloser_IsGivenUpWithoutDetours()
    {
        // 第四轮第 2 次扫描：山头上的光，跑了好几步框底还在 104～129 打转；第 16 次扫描框底 140 的真掉落物每步都在变近
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        tracker.Update(Obs(Pillar(950, 129, 120)), ScanPickMotion.None);
        var facts = new List<ScanPickFact>();
        foreach (var bottom in new[] { 112, 120, 109, 111 })
        {
            var obs = Obs(Pillar(950, bottom, 110));
            Assert.Equal(ScanPickActionKind.Run, controller.Decide(tracker, obs, TimeSpan.Zero).Kind);
            facts.AddRange(tracker.Update(obs, new ScanPickMotion(0, 400, 0)));
        }

        Assert.Contains(facts, f => f.State == PickupTargetState.Unreachable && f.Evidence == "far-no-progress");

        var real = new ScanPickTracker();
        real.Update(Obs(Pillar(940, 142, 114)), ScanPickMotion.None);
        foreach (var bottom in new[] { 138, 139, 151, 165, 186, 217 })
        {
            real.Update(Obs(Pillar(940, bottom, 120)), new ScanPickMotion(0, 400, 0));
        }

        Assert.Equal(PickupTargetState.Visible, real.Current!.State);
    }

    [Fact]
    public void Tracker_WalkingBlindBehindCharacter_SwitchesToAVisibleNearDrop()
    {
        // 第四轮第 16 次扫描：目标被挡住后闷头往前走进了屋，右边 (1718,603) 一直看得见却没管
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(1013, 416)), ScanPickMotion.None);
        var hiddenId = tracker.Current!.Id;
        tracker.Update(Empty(), new ScanPickMotion(0, 400, 0));
        Assert.True(tracker.Current!.BehindCharacter);

        var facts = tracker.Update(Obs([Pillar(1726, 503), Pillar(1718, 603)]), new ScanPickMotion(0, 400, 0));

        Assert.Contains(facts, f => f.TargetId == hiddenId && f.Evidence == "deferred-for-nearer");
        Assert.Equal(603, tracker.Current!.Box.Bottom);
    }

    [Fact]
    public void Tracker_TargetVanishesWhileOtherDropsAreVisible_GoesForTheVisibleOnes()
    {
        // 第四轮第 20 次扫描（一大团史莱姆）：#3 (1022,387) 漏检一帧就判"被人物挡住"，闷头走 2.4 秒，
        // 右边 (1717,292)、(1674,294) 那一堆一直看得见却没管
        var tracker = new ScanPickTracker();
        tracker.Update(Obs([Pillar(968, 392, 110), Pillar(1749, 334, 142)]), ScanPickMotion.None);
        tracker.Update(Obs([Pillar(1022, 387, 110), Pillar(1664, 312, 124), Pillar(1704, 317, 142)]), new ScanPickMotion(0, 400, 0));
        var hiddenId = tracker.Current!.Id;

        var facts = tracker.Update(Obs([Pillar(1717, 292, 139), Pillar(1674, 294, 137)]), new ScanPickMotion(0, 400, 0));

        Assert.Contains(facts, f => f.TargetId == hiddenId && f.Evidence == "deferred-for-nearer");
        Assert.NotEqual(hiddenId, tracker.Current!.Id);
        Assert.Equal(PickupTargetState.Visible, tracker.Current.State);
    }

    [Fact]
    public void Tracker_StandingStillLossInFront_IsNotBehindCharacter()
    {
        // 没走也没转时在正中消失：是特效或召唤物挡住，照旧短暂等待（trial5 0097→0098）
        var tracker = new ScanPickTracker();
        tracker.Update(Obs(Pillar(960, 500)), ScanPickMotion.None);
        var facts = tracker.Update(Empty(), ScanPickMotion.None);

        Assert.Contains(facts, f => f.State == PickupTargetState.Occluded && f.Evidence == "lost");
        Assert.False(tracker.Current!.BehindCharacter);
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
    [InlineData(1100, 560, ScanPickActionKind.Run)]
    [InlineData(1100, 650, ScanPickActionKind.Walk)]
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
            // 偏离中心 70 像素以内不转，更远的边跑边转
            Assert.Equal(Math.Abs(cx - 960) <= 70, action.TurnDx == 0);
        }

        if (expected == ScanPickActionKind.Walk)
        {
            Assert.Equal(200, action.WalkMs);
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
    public void Controller_SweepWithKnownHeading_TurnsInClosedLoopFiftyDegreeSteps()
    {
        // 读得出视野朝向时每步闭环转 50°：8 步转满一圈（原来开环每步 26°、14 步，有的被吞了也不知道）
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        var heading = 340.0;
        var searches = 0;
        ScanPickAction action;
        while ((action = controller.Decide(tracker, Obs([], camera: heading), TimeSpan.Zero)).Kind == ScanPickActionKind.Search)
        {
            Assert.Equal((heading + 50) % 360, action.TargetYaw);
            heading = action.TargetYaw!.Value;
            searches++;
        }

        Assert.Equal(ScanPickExitReason.Cleared, action.Reason);
        Assert.Equal(8, searches);
    }

    [Fact]
    public void Controller_TimeUpWhileApproaching_ExtendsOnceThenStops()
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        var obs = Obs(Pillar(960, 500));
        tracker.Update(obs, ScanPickMotion.None);

        // 时间到了手上还有目标：接着捡（用户："知道地上有东西的情况下不需要这么死板的结束"），加时上限 30 秒
        Assert.Equal(ScanPickActionKind.Run, controller.Decide(tracker, obs, Budget + TimeSpan.FromSeconds(1)).Kind);
        Assert.True(controller.Extended);
        Assert.Equal(ScanPickActionKind.Run, controller.Decide(tracker, obs, Budget + TimeSpan.FromSeconds(20)).Kind);

        var late = controller.Decide(tracker, obs, Budget + ScanPickController.MaxOvertime + TimeSpan.FromSeconds(1));
        Assert.Equal(ScanPickActionKind.Finish, late.Kind);
        Assert.Equal(ScanPickExitReason.TimeoutWithTargets, late.Reason);
    }

    [Fact]
    public void Controller_TimeUpWithNothingKnown_FinishesWithoutStartingANewSweep()
    {
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget);
        var empty = Empty();
        tracker.Update(empty, ScanPickMotion.None);

        var action = controller.Decide(tracker, empty, Budget);
        Assert.Equal(ScanPickActionKind.Finish, action.Kind);
        Assert.Equal(ScanPickExitReason.Timeout, action.Reason);
    }
}

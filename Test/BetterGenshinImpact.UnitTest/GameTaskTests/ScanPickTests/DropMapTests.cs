using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

/// <summary>
/// 掉落物地图（2026-12-13 起一件一条）：方位和远近换算、配对、已捡/没了的判断、先捡哪件和转向角度，以及拾取控制怎么用它
/// </summary>
public class DropMapTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

    /// <summary>站在 <paramref name="from"/>、镜头正对 <paramref name="item"/> 看到它（画面正中），粗估距离 <paramref name="guess"/></summary>
    private static IReadOnlyList<DropSpot> LookAt(DropMap map, MapPoint from, MapPoint item, double guess, double time = 0,
        bool rough = false, bool looking = false) =>
        map.Observe(from, DropMap.BearingTo(from, item), [new DropSight(0, guess)], time, rough, looking);

    /// <summary>没有检测框、带位置和视野朝向的一次观察</summary>
    private static ScanPickObservation EmptyAt(MapPoint position, double camera)
    {
        var frame = new ScanPickTargetFilter(includeOre: false).Update(Array.Empty<BgiYoloDetection>(), 1920, 1080);
        return new ScanPickObservation(frame, 1920, 1080, false, camera, 0, position);
    }

    [Fact]
    public void Direction_AndBearingTo_AreInverse()
    {
        var from = new MapPoint(3, -2);
        var to = new MapPoint(-5, 7);
        var (dx, dy) = DropMap.Direction(DropMap.BearingTo(from, to));
        var length = from.DistanceTo(to);
        Assert.Equal((to.X - from.X) / length, dx, 6);
        Assert.Equal((to.Y - from.Y) / length, dy, 6);
    }

    [Fact]
    public void Sight_UsesBottomAndHeight_OrHeightOnlyWhenPitchIsUnknown()
    {
        // 框底 590、高 160：两张表都说 5～6 米
        var box = new Rect(945, 430, 30, 160);
        var sight = DropMap.Sight(box, 1920, 1080, 0);
        Assert.Equal(0, sight.OffsetDegrees, 3);
        Assert.InRange(sight.Distance, 5, 6.5);

        // 镜头抬高后画面上移：同一件物品框底变小，按抬高量补回，估出来的距离不变
        var raised = DropMap.Sight(new Rect(945, 430 - 60, 30, 160), 1920, 1080, 120);
        Assert.Equal(sight.Distance, raised.Distance, 3);
        Assert.True(DropMap.Sight(new Rect(1400, 430, 30, 160), 1920, 1080, 0).OffsetDegrees > 15);

        // 战斗中、走路时镜头俯仰不知道：框在画面多高的地方都不影响
        var high = DropMap.Sight(new Rect(945, 100, 30, 160), 1920, 1080, null);
        Assert.Equal(DropMap.Sight(box, 1920, 1080, null).Distance, high.Distance, 6);
    }

    [Fact]
    public void Cluster_IsOneRecordPerPillar_AndOnePressCrossesOutOnlyOne()
    {
        // 2026-12-12 名椎滩：挨着的五根原来记成一组，按一次 F 全划掉
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var yaw = DropMap.BearingTo(here, new MapPoint(2, 0));
        map.OnInteractions(here, 5, 0);
        map.Observe(here, yaw, [new DropSight(-20, 2), new DropSight(-8, 2.2), new DropSight(4, 2), new DropSight(16, 2.4), new DropSight(28, 2.1)], 0, false, false);
        Assert.Equal(5, map.Spots.Count);

        map.OnInteractions(here, 6, 0.5);
        Assert.Single(map.Spots, s => s.State == DropSpotState.Picked);
        Assert.Equal(4, map.OpenSpots.Count());
    }

    [Fact]
    public void SameFrame_MatchesOneToOne_AndNearAndFarInOneDirectionStaySeparate()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var yaw = DropMap.BearingTo(here, new MapPoint(8, 0));

        // 同一帧偏开 3°、远近差不多：两根就是两件，下一帧看到还是这两件
        var first = map.Observe(here, yaw, [new DropSight(0, 8), new DropSight(3, 8.5)], 0, false, false);
        Assert.Equal(2, map.Spots.Count);
        var second = map.Observe(here, yaw, [new DropSight(3, 8.5), new DropSight(0, 8)], 0.3, false, false);
        Assert.Equal(2, map.Spots.Count);
        Assert.Same(first[0], second[1]);

        // 同一个方向上近处又有一件：另记
        map.Observe(here, yaw, [new DropSight(0, 2)], 0.6, false, false);
        Assert.Equal(3, map.Spots.Count);

        // 同一根光柱被认成两个框：只记一条
        var twin = new DropMap();
        twin.Observe(here, yaw, [new DropSight(0, 8), new DropSight(0.5, 8.4)], 0, false, false);
        Assert.Single(twin.Spots);
    }

    [Fact]
    public void Position_TakesTheNearestLook_AndRoughLooksNeverOverrideASteadyOne()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var item = new MapPoint(10, 0);

        // 战斗中粗看估成 14 米，站定看估成 12 米：换成站定的
        LookAt(map, here, item, 14, rough: true);
        Assert.True(map.Spots[0].Rough);
        LookAt(map, here, item, 12, 1);
        Assert.False(map.Spots[0].Rough);
        Assert.Equal(12, map.Spots[0].Position.DistanceTo(here), 1);

        // 又一次粗看：不动；走近了再看一眼：换成近处那一眼
        LookAt(map, here, item, 9, 2, rough: true);
        Assert.Equal(12, map.Spots[0].Position.DistanceTo(here), 1);
        LookAt(map, new MapPoint(6, 0), item, 4, 3);
        Assert.Single(map.Spots);
        Assert.True(map.Spots[0].Position.DistanceTo(item) < 0.2);
    }

    [Fact]
    public void AutoPick_CrossesOutTheChasedOneFirst_AndSeeingItAgainLaterReopensIt()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var chased = LookAt(map, here, new MapPoint(2.5, 0), 2.5)[0];
        var other = LookAt(map, here, new MapPoint(0, 1.5), 1.5, 0.1)[0];
        map.OnInteractions(here, 5, 0.2);
        Assert.Equal(2, map.OpenSpots.Count());

        // 正在追的那件先划掉，哪怕另一件更近
        map.OnInteractions(here, 6, 0.3, chased);
        Assert.Equal(DropSpotState.Picked, chased.State);
        Assert.Equal(DropSpotState.Open, other.State);

        // 刚捡完那一两帧光柱还在：不重新打开；过一会儿又看到（同一处还剩）才打开
        LookAt(map, here, new MapPoint(2.5, 0), 2.5, 0.8);
        Assert.Equal(DropSpotState.Picked, chased.State);
        LookAt(map, here, new MapPoint(2.5, 0), 2.5, 2.0);
        Assert.Equal(DropSpotState.Open, chased.State);
    }

    [Fact]
    public void LookingWithoutSeeingIt_TwiceMarksGone_ExceptBehindTheCharacter()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var item = new MapPoint(6, 0);
        var spot = LookAt(map, here, item, 6)[0];

        // 正对着、但在人物挡住的那一列里：看不到不算
        var straight = DropMap.BearingTo(here, item);
        map.Observe(here, straight, [], 1, false, looking: true);
        Assert.Equal(0, spot.Misses);

        // 偏开约 15°、在画面里：看两次都没有，记为没了；同一眼连看两帧只算一次
        map.Observe(here, straight + 25, [], 2, false, looking: true);
        map.Observe(here, straight + 25, [], 2.2, false, looking: true);
        Assert.Equal(DropSpotState.Open, spot.State);
        map.Observe(here, straight + 25, [], 3.1, false, looking: true);
        Assert.Equal(DropSpotState.Gone, spot.State);

        // 不在找东西（追着别的目标、或者战斗中）时不记没看到
        var other = new DropMap();
        LookAt(other, here, item, 6);
        other.Observe(here, straight + 25, [], 1, rough: true, looking: false);
        Assert.Equal(0, other.Spots[0].Misses);
    }

    [Fact]
    public void AbandonedSpot_IsRecognisedAgain_NotRecordedAsANewOne()
    {
        // 走不过去、顺手捡没捡到的：再看到还是它，不会当成新的一件又去一次
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var item = new MapPoint(8, 0);
        LookAt(map, here, item, 8)[0].State = DropSpotState.Abandoned;
        LookAt(map, new MapPoint(1, 1), item, 7.5, 5);
        Assert.Single(map.Spots);
        Assert.Equal(DropSpotState.Abandoned, map.Spots[0].State);
        Assert.Null(map.PickNext(here, 0));
    }

    [Fact]
    public void PickNext_PrefersNearLessTurningAndSteadyOnes()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var ahead = LookAt(map, here, new MapPoint(8, 0), 8)[0];
        var behind = LookAt(map, here, new MapPoint(-6, 0), 6, 0.5)[0];
        var facingAhead = DropMap.BearingTo(here, new MapPoint(8, 0));

        // 前方 8 m 比身后 6 m 好：掉头 180° 折成 6 m
        Assert.Same(ahead, map.PickNext(here, facingAhead));
        Assert.Same(behind, map.PickNext(here, DropMap.BearingTo(here, new MapPoint(-6, 0))));

        // 去过没捡到的先放一放；去够次数的不再挑
        ahead.Visits = 1;
        Assert.Same(behind, map.PickNext(here, facingAhead));
        behind.Visits = DropMap.MaxVisits;
        Assert.Same(ahead, map.PickNext(here, facingAhead));
        Assert.Null(map.PickNext(here, facingAhead, maxDistance: 5));

        // 战斗中粗看到的排在看准的后面，只去一次
        var rough = LookAt(map, here, new MapPoint(3, 4), 5, 1, rough: true)[0];
        Assert.NotSame(ahead, rough);
        Assert.Same(rough, map.PickNext(here, facingAhead));
        ahead.Visits = 0;
        Assert.Same(ahead, map.PickNext(here, facingAhead));

        // 粗看到的，站定后正对着却没看到：多半是特效，不用专门再去
        ahead.Visits = 1;
        rough.Misses = 1;
        Assert.Same(ahead, map.PickNext(here, facingAhead));
        rough.Misses = 0;
        rough.Visits = 1;
        ahead.Visits = 1;
        Assert.Same(ahead, map.PickNext(here, facingAhead));
    }

    [Fact]
    public void AimYaw_PutsNearOneBesideTheCharacterColumn_AndFarOneInTheMiddle()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        LookAt(map, here, new MapPoint(5, 0), 5);
        LookAt(map, here, new MapPoint(0, 20), 20, 0.5);
        var facing = DropMap.BearingTo(here, new MapPoint(-1, -1));

        foreach (var (spot, expected) in new[] { (map.Spots[0], 12.0), (map.Spots[1], 0.0) })
        {
            var aim = DropMap.AimYaw(spot, here, facing);
            var offset = DropMap.Wrap180(DropMap.BearingTo(DropMap.CameraOrigin(here, aim), spot.Position) - aim);
            Assert.Equal(expected, Math.Abs(offset), 0);
        }
    }

    /// <summary>朝 <paramref name="yaw"/> 看时，这一件偏离画面正中多少度</summary>
    private static double OffsetAt(DropSpot spot, MapPoint position, double yaw) =>
        DropMap.Wrap180(DropMap.BearingTo(DropMap.CameraOrigin(position, yaw), spot.Position) - yaw);

    [Fact]
    public void SecondLook_GoesBackToTheViewItWasSeenFrom()
    {
        // 2026-12-14 战后第 2 次扫描：看一圈时在右边 21° 看到，转过去正好被杀生樱挡住
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var spot = map.Observe(here, 14.5, [new DropSight(21, 6.7)], 0, rough: true, looking: true)[0];

        var first = DropMap.AimYaw(spot, here, 14.5);
        spot.FailedView = new DropView(here, first);
        Assert.Equal(14.5, DropMap.AimYaw(spot, here, first), 1);

        // 又看到了：上次没看到的事不算了，照常转过去
        map.Observe(here, 14.5, [new DropSight(21, 6.7)], 1, rough: true, looking: true);
        Assert.Null(spot.FailedView);
        Assert.Equal(first, DropMap.AimYaw(spot, here, 14.5), 1);

        // 当初在画面边上看到的，转回去时往中间挪一点
        var edge = map.Observe(here, 200, [new DropSight(-38, 15)], 2, rough: false, looking: true)[0];
        edge.FailedView = new DropView(here, 160);
        Assert.Equal(187, DropMap.AimYaw(edge, here, 160), 1);
    }

    [Fact]
    public void SecondLook_AfterWalkingAway_PutsItOnTheOtherSideOfTheCharacter()
    {
        var map = new DropMap();
        var spot = LookAt(map, new MapPoint(-6, 0), new MapPoint(5, 0), 11)[0];
        var here = new MapPoint(0, 0);

        var first = DropMap.AimYaw(spot, here, 0);
        spot.FailedView = new DropView(here, first);
        var second = DropMap.AimYaw(spot, here, first);
        Assert.Equal(12, Math.Abs(OffsetAt(spot, here, first)), 0);
        Assert.Equal(-OffsetAt(spot, here, first), OffsetAt(spot, here, second), 0);

        // 走开以后从新的位置看，本来就换了角度，照常转
        var moved = new MapPoint(0, 4);
        Assert.Equal(DropMap.AimYaw(spot, moved, first), DropMap.AimYaw(LookAt(new DropMap(), new MapPoint(-6, 0), new MapPoint(5, 0), 11)[0], moved, first), 1);
    }

    [Fact]
    public void SeenWhileStanding_GetsASecondLook_EvenWhenTheSurveyWasUnreliable()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);

        // 看一圈的六眼同一时刻记：这一眼看到、旁边那一眼没认出来，不算没看到
        var spot = map.Observe(here, 14.5, [new DropSight(21, 6.7)], 10, rough: true, looking: true)[0];
        map.Observe(here, 28, [], 10, rough: true, looking: true);
        Assert.True(spot.Rough);
        Assert.Equal(0, spot.Misses);

        // 转过去没看见一次，还会再去一次；两次都没看见就不再去
        spot.Visits = 1;
        map.Observe(here, 28, [], 11, rough: false, looking: true);
        Assert.Equal(1, spot.Misses);
        Assert.Same(spot, map.PickNext(here, 28));
        spot.Visits = DropMap.MaxVisits;
        Assert.Null(map.PickNext(here, 28));
    }

    [Fact]
    public void Controller_VisitsEveryRememberedDrop_ThenSurveysAgainOnlyIfSomethingChanged()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        LookAt(map, here, new MapPoint(0, 8), 8);
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget, [200], map);
        var obs = EmptyAt(here, 0);
        tracker.Update(obs, ScanPickMotion.None);
        controller.OnSurveyed(here, 0);

        // 记下的去够次数，每次都转到对着它
        for (var i = 1; i <= DropMap.MaxVisits; i++)
        {
            var action = controller.Decide(tracker, obs, TimeSpan.Zero);
            Assert.Equal(ScanPickActionKind.TurnTo, action.Kind);
            Assert.Contains("#1", action.Why);
        }

        // 没捡到东西、也没走开：不用再看一圈，也不看"怪最后出现的方向"、不转圈，结束
        var done = controller.Decide(tracker, obs, TimeSpan.Zero);
        Assert.Equal(ScanPickActionKind.Finish, done.Kind);
        Assert.Equal(ScanPickExitReason.Cleared, done.Reason);

        // 走开过：换个位置再看一圈；看完还是没有就结束
        var moved = EmptyAt(new MapPoint(-5, 0), 0);
        Assert.Equal(ScanPickActionKind.Survey, controller.Decide(tracker, moved, TimeSpan.Zero).Kind);
        controller.OnSurveyed(new MapPoint(-5, 0), 0);
        Assert.Equal(ScanPickActionKind.Finish, controller.Decide(tracker, moved, TimeSpan.Zero).Kind);
    }

    [Fact]
    public void Controller_EmptyFirstSurvey_FinishesRightAway_AndFailedSurveyFallsBackToSweeping()
    {
        var here = new MapPoint(0, 0);
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget, [200], new DropMap());
        var obs = EmptyAt(here, 0);
        tracker.Update(obs, ScanPickMotion.None);
        Assert.Equal(ScanPickActionKind.Survey, controller.Decide(tracker, obs, TimeSpan.Zero).Kind);
        controller.OnSurveyed(here, 0);
        Assert.Equal(ScanPickActionKind.Finish, controller.Decide(tracker, obs, TimeSpan.Zero).Kind);

        // 看一圈时读不出朝向或位置：先看怪最后出现的方向，再每步 50° 转圈
        var blind = new ScanPickController(Budget, [200], new DropMap());
        blind.OnSurveyed(null, 0);
        Assert.Equal(200, blind.Decide(tracker, obs, TimeSpan.Zero).TargetYaw);
        Assert.Equal(ScanPickActionKind.Search, blind.Decide(tracker, obs, TimeSpan.Zero).Kind);
    }

    [Fact]
    public void Controller_OnTheWay_TakesOnlyNearOnes_WithoutSurveyOrOvertime()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        LookAt(map, here, new MapPoint(20, 0), 20);
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget, map: map) { OnTheWay = true };
        var obs = EmptyAt(here, 0);
        tracker.Update(obs, ScanPickMotion.None);
        Assert.Equal(ScanPickExitReason.Cleared, controller.Decide(tracker, obs, TimeSpan.Zero).Reason);

        LookAt(map, here, new MapPoint(0, 7), 7);
        Assert.Equal(ScanPickActionKind.TurnTo, controller.Decide(tracker, obs, TimeSpan.Zero).Kind);
        Assert.Equal(ScanPickActionKind.Finish, controller.Decide(tracker, obs, Budget).Kind);
    }

    [Fact]
    public void Controller_TimeUpWithRememberedDrops_KeepsPickingUntilOvertime()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        LookAt(map, here, new MapPoint(6, 6), 8);
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget, map: map);
        var obs = EmptyAt(here, 0);
        tracker.Update(obs, ScanPickMotion.None);

        Assert.Equal(ScanPickActionKind.TurnTo, controller.Decide(tracker, obs, Budget + TimeSpan.FromSeconds(1)).Kind);
        Assert.True(controller.Extended);
        var late = controller.Decide(tracker, obs, Budget + ScanPickController.MaxOvertime + TimeSpan.FromSeconds(1));
        Assert.Equal(ScanPickActionKind.Finish, late.Kind);
        Assert.Equal(ScanPickExitReason.TimeoutWithTargets, late.Reason);
    }
}

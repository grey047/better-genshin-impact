using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

/// <summary>
/// 掉落物地图（"连线"做法，2026-11-29 用户提议）：交点定位、成组、已捡/没了的判断、规划和转向角度，以及拾取控制怎么用它
/// </summary>
public class DropMapTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

    /// <summary>站在 <paramref name="from"/>、镜头正对 <paramref name="item"/> 看到它（画面正中），粗估距离 <paramref name="guess"/></summary>
    private static IReadOnlyList<DropGroup> LookAt(DropMap map, MapPoint from, MapPoint item, double guess, double time = 0,
        double weight = DropMap.PickupDistanceWeight, bool looking = false)
    {
        var yaw = DropMap.BearingTo(from, item);
        return map.Observe(from, yaw, [new DropSight(0, guess)], time, weight, looking);
    }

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
    public void Sight_CentredBoxAtPickRange_IsStraightAheadAndAFewMetresAway()
    {
        var sight = DropMap.Sight(new Rect(945, 430, 30, 160), 1920, 1080, 0);
        Assert.Equal(0, sight.OffsetDegrees, 3);
        Assert.InRange(sight.Distance, 3, 4.5);

        // 镜头抬高后画面上移：同一件物品框底变小，按抬高量补回，估出来的距离不变
        var raised = DropMap.Sight(new Rect(945, 430 - 60, 30, 160), 1920, 1080, 120);
        Assert.Equal(sight.Distance, raised.Distance, 3);
        Assert.True(DropMap.Sight(new Rect(1400, 430, 30, 160), 1920, 1080, 0).OffsetDegrees > 15);
    }

    [Fact]
    public void TwoViewsFromDifferentPlaces_IntersectAtTheItem()
    {
        // 粗估距离差了一倍（20 m，实际 10 m）：只有一条线时位置在线上 20 m 处；从侧面再看到一次，两线交点就是物品位置
        var map = new DropMap();
        var item = new MapPoint(10, 0);
        var first = new MapPoint(0, 0);
        LookAt(map, first, item, 20);
        Assert.Single(map.Groups);
        Assert.Equal(20, map.Groups[0].Position.DistanceTo(first), 1);

        LookAt(map, new MapPoint(5, 8), item, 20);
        Assert.Single(map.Groups);
        Assert.True(map.Groups[0].Position.DistanceTo(item) < 0.5, $"交点 {map.Groups[0].Position} 离物品太远");
    }

    [Fact]
    public void Clusters_BecomeOneGroup_ButNearAndFarOnOneLineStaySeparate()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var yaw = DropMap.BearingTo(here, new MapPoint(8, 0));

        // 挨在一起的一堆（同一帧偏开 3°、远近差不多）记成一组
        map.Observe(here, yaw, [new DropSight(0, 8), new DropSight(3, 8.5)], 0, DropMap.PickupDistanceWeight, false);
        Assert.Single(map.Groups);

        // 同一个方向上一近一远：分成两组
        map.Observe(here, yaw, [new DropSight(0, 2)], 0.3, DropMap.PickupDistanceWeight, false);
        Assert.Equal(2, map.Groups.Count);

        // 别的方向上的另一件：又一组
        LookAt(map, here, new MapPoint(0, 8), 8, 0.6);
        Assert.Equal(3, map.Groups.Count);
    }

    [Fact]
    public void AutoPickNearAGroup_MarksItPicked_AndSeeingItAgainLaterReopensIt()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var item = new MapPoint(2, 0);
        LookAt(map, here, item, 2);
        map.OnInteractions(here, 5, 0.1);
        Assert.Equal(DropGroupState.Open, map.Groups[0].State);

        // 自动拾取按了 F：人物附近那一组记为已捡
        map.OnInteractions(new MapPoint(1.5, 0), 6, 0.2);
        Assert.Equal(DropGroupState.Picked, map.Groups[0].State);
        Assert.Equal(1, map.Groups[0].Picks);

        // 刚捡完那一两帧光柱还在：不重新打开；过一会儿又看到（一堆里还剩的）才打开
        LookAt(map, here, item, 2, 0.6);
        Assert.Equal(DropGroupState.Picked, map.Groups[0].State);
        LookAt(map, here, item, 2, 2.0);
        Assert.Equal(DropGroupState.Open, map.Groups[0].State);
    }

    [Fact]
    public void LookingAtAGroupWithoutSeeingIt_TwiceMarksGone_ExceptBehindTheCharacter()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var item = new MapPoint(6, 0);
        LookAt(map, here, item, 6);
        var group = map.Groups[0];

        // 正对着、但在人物挡住的那一列里：看不到不算
        var straight = DropMap.BearingTo(here, item);
        map.Observe(here, straight, [], 1, DropMap.PickupDistanceWeight, looking: true);
        Assert.Equal(0, group.Misses);

        // 偏开约 15°（镜头转开 25°，镜头在人物身后，看过去约 15°）、在画面里：看两次都没有，记为没了
        map.Observe(here, straight + 25, [], 2, DropMap.PickupDistanceWeight, looking: true);
        Assert.Equal(DropGroupState.Open, group.State);
        map.Observe(here, straight + 25, [], 3, DropMap.PickupDistanceWeight, looking: true);
        Assert.Equal(DropGroupState.Gone, group.State);

        // 不在找东西（追着别的目标、或者战斗中）时不记没看到
        var other = new DropMap();
        LookAt(other, here, item, 6);
        other.Observe(here, straight + 25, [], 1, DropMap.CombatDistanceWeight, looking: false);
        Assert.Equal(0, other.Groups[0].Misses);
    }

    [Fact]
    public void PickNext_PrefersNearAndLessTurning()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var ahead = new MapPoint(8, 0);
        var behind = new MapPoint(-6, 0);
        LookAt(map, here, ahead, 8);
        LookAt(map, here, behind, 6, 0.5);
        var facingAhead = DropMap.BearingTo(here, ahead);

        // 前方 8 m 比身后 6 m 好：掉头 180° 折成 6 m
        Assert.Equal(map.Groups[0], map.PickNext(here, facingAhead));
        Assert.Equal(map.Groups[1], map.PickNext(here, DropMap.BearingTo(here, behind)));

        // 专门看够次数的不再挑
        map.Groups[0].Visits = DropMap.MaxVisits;
        Assert.Equal(map.Groups[1], map.PickNext(here, facingAhead));
    }

    [Fact]
    public void AimYaw_PutsNearGroupBesideTheCharacterColumn_AndFarGroupInTheMiddle()
    {
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        LookAt(map, here, new MapPoint(5, 0), 5);
        LookAt(map, here, new MapPoint(0, 20), 20, 0.5);
        var facing = DropMap.BearingTo(here, new MapPoint(-1, -1));

        foreach (var (group, expected) in new[] { (map.Groups[0], 12.0), (map.Groups[1], 0.0) })
        {
            var aim = DropMap.AimYaw(group, here, facing);
            var offset = DropMap.Wrap180(DropMap.BearingTo(DropMap.CameraOrigin(here, aim), group.Position) - aim);
            Assert.Equal(expected, Math.Abs(offset), 0);
        }
    }

    [Fact]
    public void Controller_NoTargets_TurnsTowardRememberedDropsBeforeHintsAndSweep()
    {
        // 捡了一件以后另一件在画面外：不再从零转圈，先转向地图里记下的那一处；看够次数还没捡到，才看怪最后出现的方向、再转圈
        var map = new DropMap();
        var here = new MapPoint(0, 0);
        var item = new MapPoint(0, 8);
        LookAt(map, here, item, 8);
        var tracker = new ScanPickTracker();
        var controller = new ScanPickController(Budget, [200], map);
        var obs = EmptyAt(here, 0);
        tracker.Update(obs, ScanPickMotion.None);

        for (var i = 1; i <= DropMap.MaxVisits; i++)
        {
            var action = controller.Decide(tracker, obs, TimeSpan.Zero);
            Assert.Equal(ScanPickActionKind.TurnTo, action.Kind);
            Assert.Contains("#1", action.Why);
            Assert.Equal(DropMap.AimYaw(map.Groups[0], here, 0), action.TargetYaw!.Value, 3);
        }

        var hint = controller.Decide(tracker, obs, TimeSpan.Zero);
        Assert.Equal(ScanPickActionKind.TurnTo, hint.Kind);
        Assert.Equal(200, hint.TargetYaw);
        Assert.Equal(ScanPickActionKind.Search, controller.Decide(tracker, obs, TimeSpan.Zero).Kind);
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

using System;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoPick;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 路上顺手捡：走路线时看到近处有掉落物（多半是上一场漏的），停下来捡了再接着走（2026-12-12 用户："为啥掉落物检测不能一直跑"）。
/// 看由 <see cref="RoadsideDropWatch"/> 管，捡用战后拾取同一套（<see cref="ScanPickTask.OnTheWay"/>），这里管什么时候能停、捡完怎么回到路线上：
/// <list type="bullet">
/// <item>只在打过怪的路线上看：掉落物只来自自己打的怪，采集、挖矿路线完全不受影响；</item>
/// <item>只在地上走、跑、冲的时候停；飞、爬、游、用技能赶路时不停，快到下一个战斗点时也不停（打完那一圈会看到）；</item>
/// <item>走回出发点再接着走路线：路线避开的墙和悬崖不会因为绕这一下撞上；</item>
/// <item>没捡到的记住，不再去；路线重试过一次，后面都不再顺手捡，先保证走完。</item>
/// </list>
/// </summary>
public partial class PathExecutor
{
    /// <summary>离下一个战斗点不到这么远（米）就不停下来捡</summary>
    private const double MinFightDistance = 25;

    /// <summary>顺手捡最多用多少秒（包含把镜头摆正的约 1 秒）</summary>
    private const int PickOnTheWaySeconds = 6;

    /// <summary>捡完离原来的路线不到这么远（米）就直接接着走，不用先走回去</summary>
    private const double OffRouteDistance = 4;

    /// <summary>看路边掉落物的，一次路线执行一个</summary>
    private RoadsideDropWatch? _roadside;

    /// <summary>这次路线不再顺手捡：重试过了，或者正在走回路线</summary>
    private bool _pickOnTheWayOff;

    /// <summary>已经在路上放过策略标记的动作的那个战斗点（段、点）：放完要马上进战斗，不再停</summary>
    private (int Segment, int Index)? _castForFight;

    /// <summary>
    /// 走路循环每一轮看一眼，该捡就停下捡了再走回来
    /// </summary>
    /// <param name="waypoint">正在走向的点</param>
    /// <param name="position">人物位置（地图图像坐标）</param>
    /// <param name="distance">离这个点多远（地图图像坐标）</param>
    /// <param name="screen">这一轮的截图</param>
    /// <returns>离开过路线去捡了，走路循环要重新开始</returns>
    private async Task<bool> PickOnTheWayAsync(WaypointForTrack waypoint, Point2f position, double distance, ImageRegion screen)
    {
        // 1. 现在能不能停
        if (_roadside == null || _pickOnTheWayOff || _skipOtherOperations || _successFightCount == 0 || waypoint.DropMap is not { } drops
            || waypoint.MoveMode != MoveModeEnum.Walk.Code && waypoint.MoveMode != MoveModeEnum.Dash.Code && waypoint.MoveMode != MoveModeEnum.Run.Code
            || RunnerContext.Instance.AutoPickTriggerStopCount > 0 || !PickOnTheWayEnabled(waypoint))
        {
            return false;
        }

        var map = MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod);
        var scale = ImageUnitsPerMeter(map);
        if (PreFightPolicy.NextFight(CurWaypoints.Item2, CurWaypoint.Item1, distance) is { } fight
            && (fight.Distance / scale < MinFightDistance || _castForFight == (CurWaypoints.Item1, fight.Index)))
        {
            return false;
        }

        // 2. 看一眼
        if (map.ConvertImageCoordinatesToGenshinMapCoordinates(position) is not { } game)
        {
            return false;
        }

        var here = new MapPoint(game.X, game.Y);
        if (_roadside.Look(_config, screen, here, drops) is not { } spot || Bv.GetMotionStatus(screen) != MotionStatus.Normal)
        {
            return false;
        }

        // 3. 停下去捡。走路时只是粗看，放开"去过几次"的限制让它再去一次
        Logger.LogInformation("[顺手捡] 路边约 {Distance:F0} 米有掉落物，去捡（离下一个点还有 {Remaining:F0} 米）",
            spot.Position.DistanceTo(here), distance / scale);
        InputHub.ReleaseAll();
        spot.Visits = 0;
        var picksBefore = AutoPickTrigger.InteractionCount;
        var scan = new ScanPickTask(_runtime, _config, includeOre: false)
        {
            OnTheWay = true,
            SharedPredictor = _roadside.Predictor,
            ApproachV2Enabled = true,
            Locator = PickupLocator.TryCreate(waypoint.MapName, waypoint.MapMatchMethod),
            DropMap = drops,
            StopCheck = new PickupEnemyWatch().Check,
        };
        await scan.Start(ct, PickOnTheWaySeconds);
        ct.ThrowIfCancellationRequested();
        _roadside.Forget();

        // 什么都没捡到，这一件就不再去：够不着、看错了，或者碰上了怪。捡到了别的、没轮到它的不算
        var picked = AutoPickTrigger.InteractionCount > picksBefore;
        if (!picked && spot.State is (DropSpotState.Open or DropSpotState.Gone))
        {
            spot.State = DropSpotState.Abandoned;
        }

        Logger.LogInformation("[顺手捡] {Outcome}，用时 {Seconds:F1} 秒", picked ? "捡到了" : "没捡到，这一件以后不再去",
            scan.LastResult?.Seconds ?? 0);

        // 4. 偏离路线就先走回出发的地方
        await ReturnToRouteAsync(waypoint, position, game, scale);
        return true;
    }

    /// <summary>这条路线的配置开着顺手捡：和自动战斗用同一份配置（地图追踪开了独立战斗配置就用它）</summary>
    /// <param name="waypoint">正在走向的点</param>
    private bool PickOnTheWayEnabled(WaypointForTrack waypoint)
    {
        var fightConfig = PartyConfig is { Enabled: true, AutoFightEnabled: true } ? PartyConfig.AutoFightConfig : _config.AutoFightConfig;
        // 只捡精英掉落的路线：小怪的掉落是故意不捡的
        var eliteOnly = waypoint.EnableMonsterLootSplit
                        && fightConfig.OnlyPickEliteDropsMode is "AllowAutoPickupForNonElite" or "DisableAutoPickupForNonElite";
        return fightConfig.PickupOnTheWayEnabled && fightConfig.PickDropsAfterFightEnabled && !eliteOnly;
    }

    /// <summary>捡完离路线（出发的地方到正在走向的点这条直线）远了，就先走回出发的地方</summary>
    /// <param name="waypoint">正在走向的点</param>
    /// <param name="departure">出发的地方（地图图像坐标）</param>
    /// <param name="departureGame">出发的地方（游戏坐标）</param>
    /// <param name="scale">1 米是多少图像坐标</param>
    private async Task ReturnToRouteAsync(WaypointForTrack waypoint, Point2f departure, Point2f departureGame, double scale)
    {
        Point2f now;
        using (var screen = _runtime.CaptureToRectArea())
        {
            (now, _) = await GetPositionAndTime(screen, waypoint);
        }

        var off = DistanceToSegment(now, departure, new Point2f((float)waypoint.X, (float)waypoint.Y)) / scale;
        if (off <= OffRouteDistance)
        {
            return;
        }

        Logger.LogDebug("[顺手捡] 离路线 {Off:F0} 米，先走回去", off);
        var back = new WaypointForTrack(new Waypoint
        {
            X = departureGame.X,
            Y = departureGame.Y,
            Type = WaypointType.Path.Code,
            MoveMode = MoveModeEnum.Walk.Code,
        }, waypoint.MapName, waypoint.MapMatchMethod);
        var before = _pickOnTheWayOff;
        _pickOnTheWayOff = true;
        await MoveTo(back);
        _pickOnTheWayOff = before;
    }

    /// <summary>1 米（游戏坐标 1 单位）是多少地图图像坐标：不同地图比例不一样</summary>
    /// <param name="map">地图</param>
    private static double ImageUnitsPerMeter(ISceneMap map)
    {
        var unit = map.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(0, 0))
                   - map.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(1, 0));
        return Math.Sqrt(unit.X * unit.X + unit.Y * unit.Y);
    }

    /// <summary>点到线段的距离</summary>
    /// <param name="p">点</param>
    /// <param name="a">线段一头</param>
    /// <param name="b">线段另一头</param>
    internal static double DistanceToSegment(Point2f p, Point2f a, Point2f b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        var length = dx * dx + dy * dy;
        var t = length <= 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0, 1);
        var ex = p.X - (a.X + t * dx);
        var ey = p.Y - (a.Y + t * dy);
        return Math.Sqrt(ex * ex + ey * ey);
    }
}

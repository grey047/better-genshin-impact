using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 原路退回（2026-12-19 用户定）：离开路线去打怪、捡东西、开宝箱，从离开那一刻起在后台每秒记位置（<see cref="RouteTrailRecorder"/>），
/// 办完事沿来时的路倒着走回离开的点，再接着走路线。原来打完直接朝下一个点走、捡完直线走回去，
/// 追出二三十米、中间隔着台子和沟时容易撞墙掉崖（12-18 的卡住约一半是这么来的）。
/// <list type="bullet">
/// <item>一套做法管所有离开路线的情况；回去路上卡住、位置丢了、往下掉，都用走路循环原来的办法（重新定位、4b 接手、卡满三次从头重走）；</item>
/// <item>半路离路线（离开的点到下一个路线点这一段）不到 4 米就算回来了，不用走到底；</item>
/// <item>退回时不顺手捡、不提前放战斗前的技能，也不再去打别的怪：先回到路线上再说；</item>
/// <item>卡住后被带着绕出去的不往回走：往回走就回到卡住的地方了。</item>
/// </list>
/// 每次退回在日志目录 route-return\{日期}.jsonl 记一行（离开的点、离开多远、用了几秒、回没回到路线上、路上卡没卡），
/// 退回 10 米以上的整段画面存进出事存图（原因"原路退回"），给 4b 出"往回走"的题
/// </summary>
public partial class PathExecutor
{
    /// <summary>办完事的位置离最后记下的点比这远（米），说明中间去过别处（例如回了神像），记下的路接不上</summary>
    private const double TrailLostDistance = 30;

    /// <summary>退回这么远（米）以上才存画面</summary>
    private const double ReturnPictureDistance = 10;

    /// <summary>一天最多存几段退回的画面，不挤占真出事的名额</summary>
    private const int MaxReturnPicturesPerDay = 40;

    /// <summary>今天存了几段退回的画面</summary>
    private static (DateOnly Day, int Count) _returnPictures;

    /// <summary>正在原路退回：不顺手捡、不提前放战斗前的技能</summary>
    private bool _returningToRoute;

    /// <summary>离开路线：从离开的点开始在后台记走过的路</summary>
    /// <param name="waypoint">路线点，取地图用</param>
    /// <param name="anchor">离开的点（游戏坐标）</param>
    /// <param name="reason">为什么离开</param>
    /// <returns>离开的记录；正在退回、没有地图名时为空（事后不退回）</returns>
    private RouteLeave? LeaveRoute(WaypointForTrack waypoint, MapPoint anchor, string reason)
    {
        if (_returningToRoute || PickupLocator.TryCreate(waypoint.MapName, waypoint.MapMatchMethod) is not { } locator)
        {
            return null;
        }

        return new RouteLeave(reason, new RouteTrailRecorder(_runtime, locator, anchor, ct));
    }

    /// <summary>离开的点之后路线往哪走：这一段里的下一个路线点；没有（路线到头、接着传送）为空</summary>
    private MapPoint? NextRoutePoint()
    {
        var points = CurWaypoints.Item2;
        var next = CurWaypoint.Item1 + 1;
        if (points == null || next >= points.Count || points[next].Type == WaypointType.Teleport.Code)
        {
            return null;
        }

        return new MapPoint(points[next].GameX, points[next].GameY);
    }

    /// <summary>
    /// 事情办完：停止记录，离路线远了就沿记下的路倒着走回离开的点
    /// </summary>
    /// <param name="leave">离开的记录</param>
    /// <param name="waypoint">路线点，取地图用</param>
    /// <param name="ahead">离开的点之后路线往哪走（游戏坐标）；为空说明后面不用走了（路线到头、接着传送），不退回</param>
    private async Task ReturnToRouteAsync(RouteLeave leave, WaypointForTrack waypoint, MapPoint? ahead)
    {
        // 1. 停止记录，看现在在哪
        var trail = await leave.Recorder.StopAsync();
        var started = Stopwatch.GetTimestamp();
        var trapsBefore = _inTrap;
        // 刚打完小地图可能还被挡着：认不出就用后台最后记下的位置
        var here = await CurrentGamePositionAsync(waypoint) ?? (trail.Points.Count > 1 ? trail.Last : null);
        double? offStart = here is { } h ? OffRoute(h, trail.Anchor, ahead) : null;
        double? offEnd = offStart;
        var steps = 0;
        var outcome = "出错";
        IDisposable? pictures = null;
        try
        {
            if (ahead == null)
            {
                outcome = "后面不用走了，不退回";
                return;
            }

            if (here is not { } now)
            {
                outcome = "认不出位置，不退回";
                return;
            }

            if (offStart <= OffRouteDistance)
            {
                outcome = "就在路线上";
                return;
            }

            if (now.DistanceTo(trail.Last) > TrailLostDistance)
            {
                outcome = "记下的路接不上，不退回";
                return;
            }

            // 2. 倒着走记下的路，半路回到路线上就停
            trail.Add(now);
            var wayBack = trail.WayBack();
            Logger.LogInformation("[原路退回] {Reason}后离路线 {Off:F0} 米，沿来时的路走回去：{Steps} 段，路长 {Length:F0} 米（最远离开 {Farthest:F0} 米）",
                leave.Reason, offStart, wayBack.Count, trail.Length, trail.Farthest);
            if (offStart >= ReturnPictureDistance)
            {
                pictures = HoldReturnPictures(leave, trail, waypoint);
            }

            _returningToRoute = true;
            outcome = "走完了还离路线远";
            foreach (var step in wayBack)
            {
                await MoveTo(new WaypointForTrack(new Waypoint
                {
                    X = step.X,
                    Y = step.Y,
                    Type = WaypointType.Path.Code,
                    MoveMode = MoveModeEnum.Walk.Code,
                }, waypoint.MapName, waypoint.MapMatchMethod));
                steps++;
                if (await CurrentGamePositionAsync(waypoint) is { } p && (offEnd = OffRoute(p, trail.Anchor, ahead)) <= OffRouteDistance)
                {
                    outcome = "回到路线上";
                    break;
                }
            }
        }
        catch (RetryException)
        {
            outcome = "从头重走";
            throw;
        }
        catch (OperationCanceledException)
        {
            outcome = "取消";
            throw;
        }
        finally
        {
            _returningToRoute = false;
            pictures?.Dispose();
            var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
            if (offStart > OffRouteDistance && ahead != null)
            {
                Logger.LogInformation("[原路退回] 结束：{Outcome}，用时 {Seconds:F1} 秒，离路线 {Off} 米，路上卡住 {Stuck} 次",
                    outcome, seconds, offEnd?.ToString("F0") ?? "?", _inTrap - trapsBefore);
            }

            WriteReturnRecord(new
            {
                time = DateTime.Now,
                route = _routeName,
                segment = CurWaypoints.Item1,
                point = CurWaypoint.Item1,
                reason = leave.Reason,
                anchor = new { x = Math.Round(trail.Anchor.X, 1), y = Math.Round(trail.Anchor.Y, 1) },
                farthest = Math.Round(trail.Farthest, 1),
                trail = Math.Round(trail.Length, 1),
                off_start = offStart is { } a ? Math.Round(a, 1) : (double?)null,
                off_end = offEnd is { } b ? Math.Round(b, 1) : (double?)null,
                steps,
                seconds = Math.Round(seconds, 1),
                stuck = _inTrap - trapsBefore,
                outcome,
            });
        }
    }

    /// <summary>离路线多远（米）：到离开的点和路线下一个点之间这一段的距离</summary>
    /// <param name="p">人物位置（游戏坐标）</param>
    /// <param name="anchor">离开的点</param>
    /// <param name="ahead">路线的下一个点；为空只看离开的点</param>
    private static double OffRoute(MapPoint p, MapPoint anchor, MapPoint? ahead) =>
        RouteTrail.DistanceToLine(p, anchor, ahead ?? anchor);

    /// <summary>现在的位置（游戏坐标），和走路循环同一套认法；没认出来为空</summary>
    /// <param name="waypoint">路线点，取地图用</param>
    private async Task<MapPoint?> CurrentGamePositionAsync(WaypointForTrack waypoint)
    {
        using var screen = _runtime.CaptureToRectArea();
        var (image, _, seen) = await GetPositionAndTime(screen, waypoint);
        if (!seen || MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod).ConvertImageCoordinatesToGenshinMapCoordinates(image) is not { } game)
        {
            return null;
        }

        return new MapPoint(game.X, game.Y);
    }

    /// <summary>整段退回存进出事存图，一天有上限</summary>
    /// <param name="leave">离开的记录</param>
    /// <param name="trail">记下的路</param>
    /// <param name="waypoint">路线点</param>
    /// <returns>退回完释放；没存为空</returns>
    private IDisposable? HoldReturnPictures(RouteLeave leave, RouteTrail trail, WaypointForTrack waypoint)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_returnPictures.Day != today)
        {
            _returnPictures = (today, 0);
        }

        if (_returnPictures.Count >= MaxReturnPicturesPerDay)
        {
            return null;
        }

        _returnPictures.Count++;
        return App.GetService<IncidentRecorder>()?.Hold("原路退回", _routeName, new
        {
            reason = leave.Reason, segment = CurWaypoints.Item1, point = CurWaypoint.Item1, map = waypoint.MapName,
            anchor = new { x = trail.Anchor.X, y = trail.Anchor.Y },
            back = trail.Points.Reverse().Select(p => new { x = Math.Round(p.X, 1), y = Math.Round(p.Y, 1) }),
        });
    }

    /// <summary>每次退回在日志目录 route-return\{日期}.jsonl 记一行，失败只提醒</summary>
    /// <param name="record">这一次的情况</param>
    private static void WriteReturnRecord(object record)
    {
        try
        {
            var directory = AppPaths.LogPath("route-return");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, $"{DateTime.Now:yyyyMMdd}.jsonl"), JsonConvert.SerializeObject(record) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Logger.LogWarning("[原路退回] 记录写不进去：{Message}", e.Message);
        }
    }

    /// <summary>一次离开路线</summary>
    /// <param name="Reason">为什么离开</param>
    /// <param name="Recorder">后台记走过的路</param>
    private sealed record RouteLeave(string Reason, RouteTrailRecorder Recorder);
}

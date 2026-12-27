using System;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Situation;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 4b 一直看在路线这一层的部分：跑路线时开着，走路循环每一轮来取 4b 要接手的话并照做；
/// 4b 在赶路时叫打，就地打一场，打完沿原路退回路线（用户 2026-12-19："打完一波怪还是需要回到原来的路线上"）
/// </summary>
public partial class PathExecutor
{
    /// <summary>走向同一个点时 4b 最多叫打几场，和带路时同一处最多打几场一样：够不着的怪不能把人一直拖在原地</summary>
    private const int MaxFightsBy4bPerPoint = 3;

    /// <summary>这条路线上的 4b 一直看；没配、读不到回话写法时为空</summary>
    private SituationWatcher? _situation;

    /// <summary>走向哪个点时 4b 叫打了几场</summary>
    private (WaypointForTrack? Waypoint, int Count) _fightsBy4b;

    /// <summary>开始看这条路线：有战斗点的是锄地，别的按赶路</summary>
    /// <param name="task">路线</param>
    private Task<SituationWatcher?> WatchRouteAsync(PathingTask task) =>
        SituationWatcher.StartAsync(_runtime, _config, _routeName,
            SituationJudge.TaskFor(task.Positions.Any(p => p.Action == ActionEnum.Fight.Code)), ct);

    /// <summary>开始走向一个点：告诉 4b 下一个点在哪，走完（或中途离开）释放</summary>
    /// <param name="waypoint">走向的点：路线点，或者原路退回路上的点</param>
    private IDisposable? TellTarget(WaypointForTrack waypoint) => _situation?.Toward(new SituationGoal(
        new MapPoint(waypoint.GameX, waypoint.GameY), waypoint.MapName, waypoint.MapMatchMethod));

    /// <summary>告诉 4b 现在人在哪。只报真认出来的</summary>
    /// <param name="waypoint">正在走向的点</param>
    /// <param name="position">位置（地图图像坐标）</param>
    private void TellPosition(WaypointForTrack waypoint, Point2f position)
    {
        if (_situation != null &&
            MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod).ConvertImageCoordinatesToGenshinMapCoordinates(position) is { } game)
        {
            _situation.At(new MapPoint(game.X, game.Y));
        }
    }

    /// <summary>走路循环每一轮来取：4b 要接手就照做</summary>
    /// <param name="waypoint">正在走向的点</param>
    /// <returns>接过手返回 true：画面、位置、镜头都变了，走路循环从头看起</returns>
    private async Task<bool> FollowSituationAsync(WaypointForTrack waypoint)
    {
        if (_situation?.TakeOrder() is not { } order)
        {
            return false;
        }

        await _situation.TakeOverAsync(order, () => FightCalledBy4bAsync(waypoint), ct);
        return true;
    }

    /// <summary>
    /// BGI 判了卡死：先交给 4b（一秒一句，最多一次接手的时长）。交还时人挪开了，就接着走；
    /// 4b 没接手、或者照它做完还在原地，交给原来的脱困（用户 2026-12-20：只开一个大模型，卡住时 4b 指挥，不行交还 BGI 自己的脱困）
    /// </summary>
    /// <param name="waypoint">正在走向的点</param>
    /// <param name="stuckAt">卡在哪（地图图像坐标）</param>
    /// <returns>4b 带着挪开了返回 true，走路循环从头看起；否则 false</returns>
    private async Task<bool> GetOutWhenStuckBy4bAsync(WaypointForTrack waypoint, Point2f stuckAt)
    {
        if (_situation == null)
        {
            return false;
        }

        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        if (!await _situation.TakeOverWhenStuckAsync(() => FightCalledBy4bAsync(waypoint), ct))
        {
            return false;
        }

        // 和判卡死用同一个尺子：横竖加起来挪了不到 3 就算还在原地。认不出位置时交给走路循环去重新认
        await _runtime.Delay(300, ct);
        using var screen = _runtime.CaptureToRectArea();
        var (here, _, seen) = await GetPositionAndTime(screen, waypoint);
        var moved = !seen || Math.Abs(here.X - stuckAt.X) + Math.Abs(here.Y - stuckAt.Y) >= 3;
        Logger.LogInformation(moved ? "[4b] 卡死时 4b 带着挪开了，接着走" : "[4b] 照 4b 做完还在原地，用原来的脱困");
        return moved;
    }

    /// <summary>4b 在赶路时叫打：就地打一场（和带路途中打怪同一套），打完沿原路退回路线</summary>
    /// <param name="waypoint">正在走向的点</param>
    private async Task FightCalledBy4bAsync(WaypointForTrack waypoint)
    {
        if (_fightsBy4b.Waypoint != waypoint)
        {
            _fightsBy4b = (waypoint, 0);
        }

        if (++_fightsBy4b.Count > MaxFightsBy4bPerPoint)
        {
            Logger.LogInformation("[4b] 走向这个点已经叫打了 {Count} 场，这次不打", MaxFightsBy4bPerPoint);
            return;
        }

        // 认得出现在在哪才记来时的路；认不出就打完直接接着走
        var here = await CurrentGamePositionAsync(waypoint);
        var leave = here is { } anchor ? LeaveRoute(waypoint, anchor, "4b叫打") : null;
        await using var recording = leave?.Recorder; // 打输了、超时了也停掉后台记录
        await FightOnTheWayAsync(waypoint);
        if (leave != null)
        {
            await ReturnToRouteAsync(leave, waypoint, new MapPoint(waypoint.GameX, waypoint.GameY));
        }
    }
}

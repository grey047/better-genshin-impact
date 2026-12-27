using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 带路，两种时候用（用户 2026-12-17：照录好的线跑，出事的那几秒由大模型接手，没事了就还给 BGI）：
/// 小地图认不出位置了，由带路服务看着路、沿着线接着走，认回来就还给普通走路；
/// 动作是 guided_walk 的点，没有录好的线，整段由带路服务带过去（练习用）。
/// 卡住时原来也由带路服务带着绕，2026-12-20 用户关掉 W2、只开一个大模型，改成第二轮的 4b 接手（PathExecutor.Situation.cs）。
/// </summary>
public partial class PathExecutor
{
    /// <summary>提问时带上录好的线接下来的几个点</summary>
    private const int RoutePointsAhead = 5;

    /// <summary>认不出位置时推算走到了哪里（地图图像坐标），下一个点接着从这里推；位置认得出来时为空</summary>
    private Point2f? _estimatedPosition;

    /// <summary>由带路服务带到这个点。没走到也不重试：结果已经记下来，接着走后面的</summary>
    /// <param name="waypoint">动作是 guided_walk 的点</param>
    private async Task GuidedWalkToAsync(WaypointForTrack waypoint)
    {
        await SwitchAvatar(PartyConfig.MainAvatarIndex);
        await LeadAsync(waypoint, GuidedWalkOptions.Parse(waypoint.ActionParams), new GuidedWalkTask(GuidedWalkReason.Practice, []));
    }

    /// <summary>
    /// 走录好的线时认不出位置了：带路服务看着路，沿着线接着走，直到认回来，或者推算走到了这个点
    /// </summary>
    /// <param name="waypoint">要去的点</param>
    /// <param name="guard">走向这个点的位置记录</param>
    /// <returns>人在哪（地图图像坐标）；推算走到时 <see cref="_estimatedPosition"/> 不为空。没配带路服务、没有地方可以推、没带成时为空，按原来的办法重新认</returns>
    private async Task<Point2f?> FollowRouteWhenLostAsync(WaypointForTrack waypoint, WalkPositionGuard guard)
    {
        var guide = _config.PathingConditionConfig.GuideWhenLost;
        var from = guard.LastKnown ?? _estimatedPosition;
        _estimatedPosition = null;
        if (string.IsNullOrWhiteSpace(guide) || from == null)
        {
            return null;
        }

        var (result, position) = await LeadAsync(waypoint, GuidedWalkOptions.Parse(guide),
            new GuidedWalkTask(GuidedWalkReason.Lost, RouteAhead(waypoint), from));
        if (position is { } here && result.Reason == GuidedWalker.LocatedReason && guard.Accept(here, waypoint, DropMap.Clock))
        {
            return here;
        }

        if (!result.Arrived)
        {
            // 大模型也没办法的地方最该留下来：看它错在哪，拿去补练
            RecordIncident("大模型没带成", waypoint);
        }

        return _estimatedPosition = result.Arrived ? position : null;
    }

    /// <summary>录好的线接下来的几个点，单位是米。这条线有人走过，往崖下跳也可能是本来就要走的路</summary>
    /// <param name="waypoint">要去的点，用它的地图</param>
    private List<GuidedWalkRoutePoint> RouteAhead(WaypointForTrack waypoint)
    {
        var scale = ImageUnitsPerMeter(MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod));
        return CurWaypoints.Item2.Skip(CurWaypoint.Item1).Take(RoutePointsAhead)
            .Select(p => new GuidedWalkRoutePoint(Math.Round(p.X / scale, 2), Math.Round(p.Y / scale, 2), p.MoveMode, p.Action)).ToList();
    }

    /// <summary>由带路服务带一段，血太低补不上来就回神像再重走</summary>
    /// <param name="waypoint">要去的点</param>
    /// <param name="options">带路参数</param>
    /// <param name="task">为什么要带、从哪里开始</param>
    /// <returns>结果，以及结束时人在哪（地图图像坐标）</returns>
    private async Task<(GuidedWalkResult Result, Point2f? Position)> LeadAsync(WaypointForTrack waypoint, GuidedWalkOptions options,
        GuidedWalkTask task)
    {
        var run = GuidedWalkRecorder.SafeName(
            $"{DateTime.Now:yyyyMMdd-HHmmss}-{System.IO.Path.GetFileNameWithoutExtension(_routeName)}-{CurWaypoints.Item1}-{task.Reason}-{options.Mode}");
        var scale = ImageUnitsPerMeter(MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod));
        // 认怪的模型第一次打开要几秒，先打开再出发
        using var vision = await Task.Run(() => WorldVision.Open(_config), ct);
        Logger.LogInformation("[带路] 开始：{Run}", run);
        var walker = new GuidedWalker(_runtime, _rotateTask, scale, OpenGliderIfFalling, vision, FightOnTheWayAsync, TryPartyHealing, ct);
        var result = await walker.WalkAsync(waypoint, options, run, task);
        Logger.LogInformation("[带路] {Outcome}：{Reason}，用时 {Seconds} 秒，离目标 {Remaining} 米，问了 {Steps} 次，撞墙 {Bumps} 次，打了 {Fights} 场",
            result.Arrived ? "走到" : "没走到", result.Reason, result.Seconds, result.Remaining, result.Steps, result.Bumps, result.Fights);
        if (result.Reason == GuidedWalker.LowHealthReason)
        {
            await TpStatueOfTheSeven();
            throw new RetryException("回血完成后重试带路");
        }

        return (result, walker.Position);
    }

    /// <summary>
    /// 带路途中就地打一场：和走到战斗点用同一套（这条路线的战斗策略、打完捡东西）。打完血还低就让队里的治疗角色回血，再换回行走位
    /// </summary>
    /// <param name="waypoint">正在走向的点</param>
    private async Task FightOnTheWayAsync(WaypointForTrack waypoint)
    {
        // 不是战斗点：掉进水里时没有"战斗点"可以游回去
        AutoFightTask.FightWaypoint = null;
        await _actionFactory.GetAfterHandler(ActionEnum.Fight.Code).RunAsync(ct, waypoint, PartyConfig);
        _successFightCount++;
        using (var screen = _runtime.CaptureToRectArea())
        {
            if (Bv.CurrentAvatarIsLowHp(screen))
            {
                await TryPartyHealing();
            }
        }

        await SwitchAvatar(PartyConfig.MainAvatarIndex);
    }
}

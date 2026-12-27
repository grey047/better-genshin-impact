using System.Diagnostics;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 走路途中出了两种意外时怎么办。
/// 认不出自己在哪：配了带路服务就由它看着路、沿路线接着走；没配或者没带成，停下来重新认，认回来接着走，认不回来从传送点重走；丢没丢由 <see cref="WalkPositionGuard"/> 判断。
/// 掉下去了：开风之翼，落地以后按原来的走；什么时候开由 <see cref="FallWatch"/> 判断。
/// </summary>
public partial class PathExecutor
{
    /// <summary>停下来重新认，最多多少秒。不在主界面（过场、黑屏、弹窗）的时间不算在内</summary>
    private const double RelocateSeconds = 5;

    /// <summary>一直回不到主界面，最多等多少秒</summary>
    private const double RelocateMenuSeconds = 30;

    /// <summary>前几眼只在上次位置附近认，还不行再在整张地图上认</summary>
    private const int RelocateLocalLooks = 3;

    /// <summary>有没有在往下掉。跨路线点连着看，所以整条路线用一个</summary>
    private readonly FallWatch _fallWatch = new();

    /// <summary>
    /// 走路途中掉下去了就开风之翼。路线本来就要飞、跳、爬的点不管，下落攻击的点直到落地都不管
    /// </summary>
    /// <param name="screen">整个游戏画面</param>
    /// <param name="waypoint">要去的点</param>
    private void OpenGliderIfFalling(ImageRegion screen, WaypointForTrack waypoint)
    {
        if (waypoint.Action == ActionEnum.StopFlying.Code)
        {
            _fallWatch.IgnoreUntilOnGround(DropMap.Clock);
            return;
        }

        if (waypoint.MoveMode == MoveModeEnum.Fly.Code || waypoint.MoveMode == MoveModeEnum.Jump.Code ||
            waypoint.MoveMode == MoveModeEnum.Climb.Code)
        {
            _fallWatch.Skip();
            return;
        }

        if (_fallWatch.Observe(FootingReader.Read(screen), DropMap.Clock))
        {
            Logger.LogInformation("走路时掉下去了，打开风之翼");
            RecordIncident("掉下去", waypoint);
            InputHub.Foreground.SimulateAction(GIActions.Jump);
        }
    }

    /// <summary>开始走向一个点时新建，记住走路途中上一次说得通的位置</summary>
    /// <param name="waypoint">要去的点</param>
    private static WalkPositionGuard NewPositionGuard(WaypointForTrack waypoint) =>
        new(ImageUnitsPerMeter(MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod)));

    /// <summary>
    /// 位置丢了：松开前进和冲刺，先让带路服务沿路线接着走，不行再站住重新认；认不回来就从传送点重走
    /// </summary>
    /// <param name="waypoint">要去的点</param>
    /// <param name="guard">走向这个点的位置记录</param>
    /// <returns>
    /// 认回来的位置（地图图像坐标）。<see cref="_estimatedPosition"/> 不为空时是推算走到了这个点，位置还没认回来，直接去下一个点。
    /// 认不回来抛出 <see cref="RetryException"/>，从传送点重走
    /// </returns>
    private async Task<Point2f> RelocateAsync(WaypointForTrack waypoint, WalkPositionGuard guard)
    {
        // 飞的时候松开前进只会原地往下落，所以飞行点不松
        if (waypoint.MoveMode != MoveModeEnum.Fly.Code)
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        }

        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        if (pathExecutorSuspend.CheckAndResetSuspendPoint())
        {
            throw new RetryNoCountException("可能暂停导致路径过远，重试一次此路线！");
        }

        if (_estimatedPosition == null)
        {
            RecordIncident("认不出位置", waypoint); // 推着走到下一个点还没认回来的，是同一件事
        }

        if (await FollowRouteWhenLostAsync(waypoint, guard) is { } followed)
        {
            return followed;
        }

        Logger.LogInformation("认不出自己在哪，停下来重新认");
        var total = Stopwatch.StartNew();
        var looking = Stopwatch.StartNew();
        for (var look = 1; looking.Elapsed.TotalSeconds < RelocateSeconds && total.Elapsed.TotalSeconds < RelocateMenuSeconds; look++)
        {
            await _runtime.Delay(200, ct);
            using var screen = _runtime.CaptureToRectArea();
            EndJudgment(screen);

            // 1. 不在主界面就没有小地图可认：处理弹窗、剧情，回来再重新计时
            if (!Bv.IsInMainUi(screen))
            {
                await ResolveAnomalies(screen);
                looking.Restart();
                continue;
            }

            OpenGliderIfFalling(screen, waypoint);

            // 2. 先在上次的位置附近认；认错的结果不能当下一眼的起点，每次都放回去
            if (guard.LastKnown is { } last)
            {
                Navigation.SetPrevPosition(last.X, last.Y);
            }

            var found = look <= RelocateLocalLooks
                ? Navigation.GetPosition(screen, waypoint.MapName, waypoint.MapMatchMethod)
                : Navigation.GetPositionStable(screen, waypoint.MapName, waypoint.MapMatchMethod);
            if (guard.Accept(found == default ? null : found, waypoint, DropMap.Clock))
            {
                Logger.LogInformation("认回来了，用时 {Seconds:F1} 秒，接着走", total.Elapsed.TotalSeconds);
                return found;
            }
        }

        // 留一张画面，事后能看到是在哪里丢的
        StuckDiagnostics.Snapshot(_runtime, _routeName, _inTrap);
        throw new RetryException("认不出自己在哪，从传送点重走！");
    }
}

using System;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 走到怪堆跟前时先放战斗策略里标记的动作。这里只管什么时候放（见 <see cref="PreFightPolicy"/>），放什么由策略决定（见 <see cref="PreFightActions"/>）
/// </summary>
public partial class PathExecutor
{
    /// <summary>按当前策略和队伍读出的动作；策略没写时为 null</summary>
    private PreFightActions? _preFightActions;

    /// <summary><see cref="_preFightActions"/> 是给哪支队伍读的，队伍重新识别后要重读</summary>
    private CombatScenes? _preFightTeam;

    /// <summary>快到战斗点时先放一个策略标记的动作</summary>
    /// <param name="waypoint">正在走向的点</param>
    /// <param name="distance">离这个点多远（地图图像坐标）</param>
    /// <param name="screen">这一轮的截图</param>
    /// <returns>这一轮放了动作</returns>
    private bool CastBeforeFight(WaypointForTrack waypoint, double distance, ImageRegion screen)
    {
        // 一直按着冲刺键的路段（run）先不插手；重试时还没走到上次的点，后面的战斗也会跳过
        if (_combatScenes == null || _skipOtherOperations || waypoint.MoveMode == MoveModeEnum.Run.Code)
        {
            return false;
        }

        if (PreFightPolicy.NextFight(CurWaypoints.Item2, CurWaypoint.Item1, distance) is not { } fight)
        {
            return false;
        }

        // 图像坐标换算成米：不同地图比例不一样
        var map = MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod);
        var unit = map.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(0, 0))
                   - map.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f(1, 0));
        var remaining = fight.Distance / Math.Sqrt(unit.X * unit.X + unit.Y * unit.Y);
        if (!PreFightPolicy.ShouldCast(remaining))
        {
            return false;
        }

        if (!ReferenceEquals(_preFightTeam, _combatScenes))
        {
            // 和自动战斗动作用同一个策略：地图追踪开了独立战斗配置就用它，否则用全局的
            var fightConfig = PartyConfig is { Enabled: true, AutoFightEnabled: true } ? PartyConfig.AutoFightConfig : _config.AutoFightConfig;
            _preFightActions = PreFightActions.Load(fightConfig.StrategyName, _combatScenes, () => _runtime.CaptureToRectArea(), Logger);
            _preFightTeam = _combatScenes;
        }

        if (_preFightActions?.Next((CurWaypoints.Item1, fight.Index), screen) is not { } action
            || Bv.GetMotionStatus(screen) != MotionStatus.Normal)
        {
            return false;
        }

        Logger.LogInformation("离战斗点还有 {Distance:F0} 米，先放 {Name}", remaining, action.Name);
        // 松开前进再放，放完由走路循环重新按下
        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        _preFightActions.Run(action, ct);
        return true;
    }
}

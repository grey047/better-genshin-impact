using System;
using System.Threading.Tasks;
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

    /// <summary>策略里标记了补血的动作；策略没写时为 null</summary>
    private PreFightActions? _healActions;

    /// <summary><see cref="_healActions"/> 是给哪支队伍读的，队伍重新识别后要重读</summary>
    private CombatScenes? _healTeam;

    /// <summary>这条路线第几次想补血，每次都从头挑动作</summary>
    private int _healCount;

    /// <summary>血低时放策略里标记了补血的动作（例如切七七放 E），放完换回行走位，边走边回血</summary>
    /// <returns>放了返回 true；策略没标记、技能还没好、不在地上都返回 false</returns>
    private async Task<bool> CastHealAsync()
    {
        if (_combatScenes == null)
        {
            return false;
        }

        if (!ReferenceEquals(_healTeam, _combatScenes))
        {
            _healActions = PreFightActions.Load(FightConfigOfRoute.StrategyName, _combatScenes, () => _runtime.CaptureToRectArea(), Logger, a => a.Heal);
            _healTeam = _combatScenes;
        }

        using var screen = _runtime.CaptureToRectArea();
        if (_healActions?.Next((-1, ++_healCount), screen) is not { } action || Bv.GetMotionStatus(screen) != MotionStatus.Normal)
        {
            return false;
        }

        Logger.LogInformation("血低，先放 {Name} 补血", action.Name);
        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        _healActions.Run(action, ct);
        await SwitchAvatar(PartyConfig.MainAvatarIndex);
        return true;
    }

    /// <summary>快到战斗点时先放一个策略标记的动作</summary>
    /// <param name="waypoint">正在走向的点</param>
    /// <param name="distance">离这个点多远（地图图像坐标）</param>
    /// <param name="screen">这一轮的截图</param>
    /// <returns>这一轮放了动作</returns>
    private bool CastBeforeFight(WaypointForTrack waypoint, double distance, ImageRegion screen)
    {
        // 一直按着冲刺键的路段（run）先不插手；重试时还没走到上次的点，后面的战斗也会跳过；
        // 打完正在原路退回时，离刚打完的战斗点越走越近，不能当成要去打它
        if (_combatScenes == null || _skipOtherOperations || _returningToRoute || waypoint.MoveMode == MoveModeEnum.Run.Code)
        {
            return false;
        }

        if (PreFightPolicy.NextFight(CurWaypoints.Item2, CurWaypoint.Item1, distance) is not { } fight)
        {
            return false;
        }

        // 图像坐标换算成米：不同地图比例不一样
        var map = MapManager.GetMap(waypoint.MapName, waypoint.MapMatchMethod);
        var remaining = fight.Distance / ImageUnitsPerMeter(map);
        if (!PreFightPolicy.ShouldCast(remaining))
        {
            return false;
        }

        if (!ReferenceEquals(_preFightTeam, _combatScenes))
        {
            // 和自动战斗动作用同一个策略：地图追踪开了独立战斗配置就用它，否则用全局的
            _preFightActions = PreFightActions.Load(FightConfigOfRoute.StrategyName, _combatScenes, () => _runtime.CaptureToRectArea(), Logger);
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
        _castForFight = (CurWaypoints.Item1, fight.Index);
        return true;
    }
}

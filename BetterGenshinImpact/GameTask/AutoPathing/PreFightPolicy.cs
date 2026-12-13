using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using System;
using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 进怪堆前要不要先放策略里标记的动作（例如先开盾）：沿路线算离下一个战斗点还有多远，够近了就先放，再冲进去。
/// 原来都要到了战斗点、怪已经在打人了才放，雨天碰到冰箭会先被冻住，长按的技能一直放不出来（2026-12-12 稻妻）
/// </summary>
public static class PreFightPolicy
{
    /// <summary>离战斗点还有这么远（米）就可以放：比弓箭手发现人的距离远，跑过去约 7 秒</summary>
    public const double CastDistance = 45;

    /// <summary>已经近到这个距离（米）就不在路上放了，到了由战斗策略放</summary>
    public const double TooCloseDistance = 10;

    /// <summary>这个距离该不该放</summary>
    /// <param name="remaining">离战斗点还有多远（米）</param>
    public static bool ShouldCast(double remaining) => remaining is >= TooCloseDistance and <= CastDistance;

    /// <summary>
    /// 沿路线走到下一个战斗点还有多远（单位和点位坐标相同）、是第几个点。前面没有战斗点，或者中间要传送、飞、爬、游、做别的事时返回 null：
    /// 那些要花多久说不准，等过了再算
    /// </summary>
    /// <param name="points">当前这一段路线的所有点</param>
    /// <param name="index">正在走向第几个点</param>
    /// <param name="toCurrent">现在离这个点多远</param>
    public static (double Distance, int Index)? NextFight(IReadOnlyList<Waypoint> points, int index, double toCurrent)
    {
        var total = toCurrent;
        for (var i = index; i >= 0 && i < points.Count; i++)
        {
            var point = points[i];
            if (point.Type == WaypointType.Teleport.Code)
            {
                return null;
            }

            // 方位点只转身，不用走过去，也不看走法
            if (point.Type != WaypointType.Orientation.Code)
            {
                if (point.MoveMode != MoveModeEnum.Dash.Code && point.MoveMode != MoveModeEnum.Walk.Code
                                                             && point.MoveMode != MoveModeEnum.Run.Code)
                {
                    return null;
                }

                if (i > index)
                {
                    total += Math.Sqrt(Math.Pow(point.X - points[i - 1].X, 2) + Math.Pow(point.Y - points[i - 1].Y, 2));
                }
            }

            if (point.Action == ActionEnum.Fight.Code)
            {
                return (total, i);
            }

            if (!string.IsNullOrEmpty(point.Action) && point.Action != ActionEnum.CombatScript.Code
                                                    && point.Action != ActionEnum.LogOutput.Code)
            {
                return null;
            }
        }

        return null;
    }
}

using System;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 离开路线以后走过的路（游戏坐标，1 单位约 1 米），办完事沿它倒着走回离开的点（原路退回，2026-12-19 用户定：
/// "反正打完一波怪还是需要回到原来的路线上的……别打完了跑不回去了"）。来时走得通，回去也走得通。
/// 打架时来回闪躲绕的圈去掉，只每隔几米留一个点；倒着走时直的地方只留两头，拐弯的地方留下
/// </summary>
/// <param name="anchor">离开的点：在路线上</param>
public sealed class RouteTrail(MapPoint anchor)
{
    /// <summary>离上一个留下的点不到这么远（米）不留</summary>
    public const double Spacing = 3;

    /// <summary>走回到之前某个点这么近（米）以内，中间绕的圈去掉</summary>
    public const double LoopRadius = 3;

    /// <summary>倒着走时偏离直线不到这么远（米）的拐点不留，直接走直线</summary>
    public const double BendTolerance = 2;

    /// <summary>倒着走时相邻两个点至少隔这么远（米）：再近一步就到，走路循环到点的范围也有几米</summary>
    public const double StepLength = 5;

    /// <summary>留下的点，第一个是离开的点</summary>
    private readonly List<MapPoint> _points = [anchor];

    /// <summary>离开的点</summary>
    public MapPoint Anchor { get; } = anchor;

    /// <summary>最后留下的点</summary>
    public MapPoint Last => _points[^1];

    /// <summary>离开以后，最远到过离开的点多远（米）</summary>
    public double Farthest { get; private set; }

    /// <summary>留下的点，第一个是离开的点</summary>
    public IReadOnlyList<MapPoint> Points => _points;

    /// <summary>去掉绕的圈以后，从离开的点走到最后一个点有多长（米）</summary>
    public double Length
    {
        get
        {
            var length = 0.0;
            for (var i = 1; i < _points.Count; i++)
            {
                length += _points[i].DistanceTo(_points[i - 1]);
            }

            return length;
        }
    }

    /// <summary>记一个位置</summary>
    /// <param name="p">人物位置（游戏坐标）</param>
    public void Add(MapPoint p)
    {
        Farthest = Math.Max(Farthest, p.DistanceTo(Anchor));

        // 1. 走回到之前留下的某个点附近：那之后绕的圈不要了（最后一个点不算，离它近只是还没走开）
        for (var i = 0; i < _points.Count - 1; i++)
        {
            if (p.DistanceTo(_points[i]) < LoopRadius)
            {
                _points.RemoveRange(i + 1, _points.Count - i - 1);
                return;
            }
        }

        // 2. 走开几米才留一个点
        if (p.DistanceTo(Last) >= Spacing)
        {
            _points.Add(p);
        }
    }

    /// <summary>
    /// 从最后一个点倒着走回离开的点要依次走到的点（不含最后一个点本身，最后一个是离开的点）
    /// </summary>
    public List<MapPoint> WayBack()
    {
        // 1. 倒过来，直的地方只留两头
        var reversed = new List<MapPoint>(_points);
        reversed.Reverse();
        var kept = Simplify(reversed);

        // 2. 太近的点省掉，离开的点一定留
        var steps = new List<MapPoint>();
        var from = kept[0];
        for (var i = 1; i < kept.Count - 1; i++)
        {
            if (kept[i].DistanceTo(from) >= StepLength)
            {
                steps.Add(kept[i]);
                from = kept[i];
            }
        }

        if (kept.Count > 1)
        {
            steps.Add(kept[^1]);
        }

        return steps;
    }

    /// <summary>直的地方只留两头（偏离两头连线不到 <see cref="BendTolerance"/> 的点不要）</summary>
    /// <param name="points">按走的顺序排好的点</param>
    private static List<MapPoint> Simplify(List<MapPoint> points)
    {
        if (points.Count < 3)
        {
            return points;
        }

        // 找离两头连线最远的点：够远就在那里拐弯，两边各自再看；都不远就只留两头
        var (index, farthest) = (0, 0.0);
        for (var i = 1; i < points.Count - 1; i++)
        {
            var d = DistanceToLine(points[i], points[0], points[^1]);
            if (d > farthest)
            {
                (index, farthest) = (i, d);
            }
        }

        if (farthest < BendTolerance)
        {
            return [points[0], points[^1]];
        }

        var left = Simplify(points.GetRange(0, index + 1));
        var right = Simplify(points.GetRange(index, points.Count - index));
        left.RemoveAt(left.Count - 1);
        left.AddRange(right);
        return left;
    }

    /// <summary>点到线段的距离（米）</summary>
    /// <param name="p">点</param>
    /// <param name="a">线段一头</param>
    /// <param name="b">线段另一头</param>
    public static double DistanceToLine(MapPoint p, MapPoint a, MapPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        var length = dx * dx + dy * dy;
        var t = length <= 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0, 1);
        return p.DistanceTo(new MapPoint(a.X + t * dx, a.Y + t * dy));
    }
}

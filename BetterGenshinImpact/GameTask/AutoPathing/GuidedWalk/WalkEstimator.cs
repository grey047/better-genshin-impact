using System;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;

/// <summary>
/// 小地图认不出来时估人在哪，纯计算，便于单元测试：从上一次认出来的地方起，按镜头朝向和按着前进键的时间往前推。
/// 越走越不准，只够用来判断路线的下一个点大概在哪边；一认出真位置就从真位置重新推
/// </summary>
public sealed class WalkEstimator
{
    /// <summary>
    /// 按着前进键一秒走多少米。2026-12-16～17 四趟带路记录里位置认得出来的 79 小段，中位 4.6（中间一半在 4.2～5.6）
    /// </summary>
    private const double WalkSpeed = 4.6;

    /// <summary>现在估在哪（米）；还从来没认出来过为空</summary>
    public MapPoint? Position { get; private set; }

    /// <summary>现在的位置是不是推出来的</summary>
    public bool IsEstimated { get; private set; }

    /// <summary>认出真位置了，从这里重新推</summary>
    /// <param name="position">认出来的位置（米）</param>
    public void Set(MapPoint position)
    {
        Position = position;
        IsEstimated = false;
    }

    /// <summary>这一眼没认出来，往前推一步。人总是朝镜头的方向走</summary>
    /// <param name="heading">镜头朝向（度，0 为正东，顺时针增加）</param>
    /// <param name="seconds">上一眼到现在按着前进键多少秒</param>
    public void Advance(double heading, double seconds)
    {
        if (Position is not { } from)
        {
            return;
        }

        var radians = heading * Math.PI / 180;
        var meters = WalkSpeed * seconds;
        Position = new MapPoint(from.X + meters * Math.Cos(radians), from.Y + meters * Math.Sin(radians));
        IsEstimated = true;
    }
}

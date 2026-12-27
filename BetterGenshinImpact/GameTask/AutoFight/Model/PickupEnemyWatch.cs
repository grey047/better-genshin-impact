using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 战后拾取时看有没有又出现敌人（"战斗状态"在拾取中的部分）。拾取每次检测本来就跑 YOLO，箭头和血条都识别出来了，
/// 原来只当作"不是掉落物"丢掉（2026-12-08 至冬第 7 场收工后拾取了 45 秒：106 次检测里 70 次看到箭头、都指向同一个方向，
/// 中途怪就站在画面里、血条也认出来了，怪一直在打人，下一场开打时奥黛塔只剩 10% 血）。
/// 规则：最近 <see cref="Window"/> 次检测里有 <see cref="MinHits"/> 次看到敌人迹象，就叫停拾取、交回寻路的战斗点再打一轮：
/// <list type="bullet">
/// <item>箭头：在环上、置信度够，而且不在环顶部（顶部是怪在高处，回去也打不到，和接敌判断的"在高处"同一个口径）；</item>
/// <item>血条：普通血条（不在画面顶部首领血条区），置信度够。还没发现角色的怪也有血条，回去把它打掉。</item>
/// </list>
/// 怪物身体的框不用：远处没发现角色的怪也会框出来，看到就回去打会一直捡不完。掉血也还没用上（拾取时不读队伍血量），以后再加。
/// 一次拾取一个实例，只在拾取线程上调用
/// </summary>
public sealed class PickupEnemyWatch
{
    /// <summary>看最近几次检测</summary>
    public const int Window = 5;

    /// <summary>最近 <see cref="Window"/> 次检测里至少几次看到敌人迹象才叫停（一两次可能是误报）</summary>
    public const int MinHits = 3;

    /// <summary>接敌判断的几何（指示标环、画面方位），参数和战斗中一致</summary>
    private readonly EngagementTracker _geometry = new();

    /// <summary>最近几次检测是否看到敌人迹象</summary>
    private readonly Queue<bool> _recent = new();

    /// <summary>叫停时的说明（写日志、交给调用方），还没叫停时为 null</summary>
    public string? Alert { get; private set; }

    /// <summary>
    /// 看一次拾取检测：该叫停时返回原因，否则返回 null。给 <see cref="ScanPickTask.StopCheck"/> 用
    /// </summary>
    /// <param name="obs">拾取的一次检测</param>
    public string? Check(ScanPickObservation obs)
    {
        var (arrows, bars, bearing) = Evidence(Boxes(obs), obs.Width, obs.Height);
        _recent.Enqueue(arrows + bars > 0);
        while (_recent.Count > Window)
        {
            _recent.Dequeue();
        }

        var hits = _recent.Count(seen => seen);
        if (hits < MinHits || arrows + bars == 0)
        {
            return null;
        }

        var what = string.Join("、", new[] { arrows > 0 ? $"箭头 {arrows} 个" : null, bars > 0 ? $"血条 {bars} 个" : null }.Where(s => s != null));
        var where = bearing is { } b && obs.CameraDeg is { } yaw ? $"，世界方位约 {EngagementTracker.Wrap360(yaw + b):F0}°" : "";
        Alert = $"拾取中又看到敌人（最近 {_recent.Count} 次检测有 {hits} 次，这次是{what}{where}）";
        return Alert;
    }

    /// <summary>这一次检测里有没有敌人迹象（箭头、血条），只看这一次。走路途中用它决定要不要停下来顺手捡</summary>
    /// <param name="obs">一次检测</param>
    public static bool SeesEnemy(ScanPickObservation obs) => SeesEnemy(Boxes(obs), obs.Width, obs.Height);

    /// <summary>这一张图的识别结果里有没有敌人迹象（箭头、血条），给不经过拾取过滤的地方用（带路）</summary>
    /// <param name="boxes">一张图的全部检测框</param>
    /// <param name="width">图宽</param>
    /// <param name="height">图高</param>
    public static bool SeesEnemy(IEnumerable<BgiYoloDetection> boxes, int width, int height) =>
        new PickupEnemyWatch().Evidence(boxes, width, height) is var (arrows, bars, _) && arrows + bars > 0;

    /// <summary>一次拾取检测里的全部检测框</summary>
    private static IEnumerable<BgiYoloDetection> Boxes(ScanPickObservation obs) => obs.Frame.Candidates.Select(c => c.Detection);

    /// <summary>
    /// 一次检测里的敌人迹象：箭头数、血条数，以及最先看到的那个的相对方位（度，箭头优先），没有时为 null
    /// </summary>
    /// <param name="boxes">一张图的全部检测框</param>
    /// <param name="width">图宽</param>
    /// <param name="height">图高</param>
    private (int Arrows, int Bars, double? Bearing) Evidence(IEnumerable<BgiYoloDetection> boxes, int width, int height)
    {
        var options = _geometry.Options;
        var sx = 1920.0 / Math.Max(1, width);
        var sy = 1080.0 / Math.Max(1, height);
        var arrows = 0;
        var bars = 0;
        double? arrowBearing = null;
        double? barBearing = null;
        foreach (var detection in boxes)
        {
            var r = detection.Rect;
            var rect = new Rect((int)(r.X * sx), (int)(r.Y * sy), (int)(r.Width * sx), (int)(r.Height * sy));
            if (detection.Name == "enemy identify" && detection.Confidence >= options.IndicatorMinConfidence
                && _geometry.IndicatorBearing(rect) is { } arrow && Math.Abs(arrow) > options.IndicatorAboveDegrees)
            {
                arrows++;
                arrowBearing ??= arrow;
            }
            else if (detection.Name == "health bar" && detection.Confidence >= options.HealthBarMinConfidence
                     && rect.Y + rect.Height / 2.0 >= options.HealthBarMinCenterY)
            {
                bars++;
                barBearing ??= _geometry.ScreenBearing(rect.X + rect.Width / 2.0);
            }
        }

        return (arrows, bars, arrowBearing ?? barBearing);
    }
}

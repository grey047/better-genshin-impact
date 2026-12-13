using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Core.Recognition.ONNX;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 候选框被过滤的原因
/// </summary>
public enum PickupRejectReason
{
    None,

    /// <summary>类别不在本次扫描范围内</summary>
    Category,

    /// <summary>中心落在固定 HUD 图标区域（小地图、技能键）</summary>
    HudMask,

    /// <summary>drops 框不是竖长条，不像光柱</summary>
    Shape,
}

/// <summary>
/// 一次检测中的一个候选框及其过滤结论
/// </summary>
/// <param name="Detection">检测框</param>
/// <param name="Reject">过滤原因，None 表示可追</param>
/// <param name="SeenFrames">连续被看到的检测次数（含本次）</param>
/// <param name="Confirmed">连续帧确认过的目标，排序时优先于新出现的框</param>
public sealed record PickupCandidate(BgiYoloDetection Detection, PickupRejectReason Reject, int SeenFrames, bool Confirmed)
{
    public bool Accepted => Reject == PickupRejectReason.None;
}

/// <summary>
/// 一次检测的过滤结果
/// </summary>
/// <param name="Candidates">全部检测框（含被过滤的），顺序与模型输出一致</param>
/// <param name="Targets">可追目标，按追踪优先级排序</param>
public sealed record ScanPickFrame(IReadOnlyList<PickupCandidate> Candidates, IReadOnlyList<PickupCandidate> Targets);

/// <summary>
/// 战后拾取的候选过滤，不需要训练：
/// 1. 类别：只保留本次扫描接受的类别；
/// 2. HUD：中心落在小地图或右下技能区的框不是场景物体；
/// 3. 形状：drops 光柱是竖长条（矿物本身是块状，不套用这一条）；
/// 4. 连续帧确认：与上一次检测中同类框位置、大小相近的框记为已确认，排序时优先于新出现的框。
///    新框在没有已确认目标时仍可追，所以不会比旧逻辑更慢。
/// 坐标按 1920×1080 归一化，阈值来自 trial5 的 119 帧离线重放。
/// enabled 为 false 时只做类别过滤，与旧逻辑一致。
/// </summary>
public sealed class ScanPickTargetFilter(bool includeOre, bool enabled = true)
{
    /// <summary>drops 最小高宽比：trial5 中 106 个 drops 框最低 2.77，ore 误检最高 1.73</summary>
    public const double MinDropsAspect = 2.5;

    private const int ConfirmFrames = 2;

    // 相邻两次检测之间同一光柱的最大位移（1920×1080 下），trial5 实测横向约 550、纵向约 260
    private const double MaxShiftX = 600;
    private const double MaxShiftY = 280;
    private const double MinHeightRatio = 0.4;
    private const double MaxHeightRatio = 2.5;

    /// <summary>
    /// 固定 HUD 图标区域（1920×1080）。队伍栏和顶部图标不屏蔽：远处真实光柱会出现在那附近
    /// </summary>
    private static readonly Rect2d[] HudMasks =
    [
        new(0, 0, 330, 300), // 小地图
        new(1640, 780, 280, 300), // E/Q 技能与快捷道具
    ];

    private List<PickupCandidate> _previous = [];

    public bool Enabled => enabled;

    /// <summary>
    /// 镜头大幅转动（回正、扫圈）后调用，上一次检测的位置不再可比
    /// </summary>
    public void Reset() => _previous = [];

    /// <summary>
    /// 这些框里有没有可追的目标；只看类别、HUD 区域和形状，不影响连续帧确认
    /// </summary>
    public bool HasTarget(IEnumerable<BgiYoloDetection> detections, int width, int height) =>
        detections.Any(d => StaticReject(d, width / 1920.0, height / 1080.0) == PickupRejectReason.None);

    public ScanPickFrame Update(IEnumerable<BgiYoloDetection> detections, int width, int height)
    {
        var sx = width / 1920.0;
        var sy = height / 1080.0;
        var staticVerdicts = detections.Select(d => (Detection: d, Reject: StaticReject(d, sx, sy))).ToList();
        var seen = MatchPrevious(staticVerdicts, sx, sy);

        var candidates = staticVerdicts
            .Select((v, i) => new PickupCandidate(v.Detection, v.Reject, seen[i], seen[i] >= ConfirmFrames))
            .ToList();
        _previous = candidates.Where(c => c.Accepted).ToList();

        var accepted = candidates.Where(c => c.Accepted);
        var ordered = enabled
            ? accepted.OrderByDescending(c => c.Confirmed).ThenBy(c => SortKey(c.Detection.Rect))
            : accepted.OrderBy(c => SortKey(c.Detection.Rect));
        return new ScanPickFrame(candidates, ordered.ToList());
    }

    /// <summary>
    /// 旧逻辑的选目标公式（假定 1080p）：dist = (x-960)^2 + 14*(bottom-888.88)^2
    /// </summary>
    public static double SortKey(Rect rect) => Math.Pow(rect.X - 960, 2) + 14 * Math.Pow(rect.Bottom - 888.88, 2);

    private PickupRejectReason StaticReject(BgiYoloDetection d, double sx, double sy)
    {
        if (!ScanPickTask.AcceptsCategory(d.Name, includeOre))
        {
            return PickupRejectReason.Category;
        }

        if (!enabled)
        {
            return PickupRejectReason.None;
        }

        var cx = (d.Rect.X + d.Rect.Width / 2.0) / sx;
        var cy = (d.Rect.Y + d.Rect.Height / 2.0) / sy;
        if (HudMasks.Any(m => cx >= m.X && cx < m.X + m.Width && cy >= m.Y && cy < m.Y + m.Height))
        {
            return PickupRejectReason.HudMask;
        }

        if (d.Name == "drops" && d.Rect.Width > 0 && (double)d.Rect.Height / d.Rect.Width < MinDropsAspect)
        {
            return PickupRejectReason.Shape;
        }

        return PickupRejectReason.None;
    }

    /// <summary>
    /// 与上一次检测的可追框一对一贪心匹配（最近者优先），返回每个框连续被看到的次数
    /// </summary>
    private int[] MatchPrevious(List<(BgiYoloDetection Detection, PickupRejectReason Reject)> current, double sx, double sy)
    {
        var seen = new int[current.Count];
        var pairs = new List<(int Cur, int Prev, double Dist)>();
        for (var i = 0; i < current.Count; i++)
        {
            seen[i] = 1;
            if (current[i].Reject != PickupRejectReason.None)
            {
                continue;
            }

            var a = current[i].Detection;
            for (var j = 0; j < _previous.Count; j++)
            {
                var b = _previous[j].Detection;
                if (a.Name != b.Name || b.Rect.Height <= 0)
                {
                    continue;
                }

                var dx = Math.Abs(CenterX(a.Rect) - CenterX(b.Rect)) / sx;
                var dy = Math.Abs(CenterY(a.Rect) - CenterY(b.Rect)) / sy;
                var heightRatio = (double)a.Rect.Height / b.Rect.Height;
                if (dx <= MaxShiftX && dy <= MaxShiftY && heightRatio >= MinHeightRatio && heightRatio <= MaxHeightRatio)
                {
                    pairs.Add((i, j, dx / MaxShiftX + dy / MaxShiftY));
                }
            }
        }

        var usedPrev = new HashSet<int>();
        var usedCur = new HashSet<int>();
        foreach (var (cur, prev, _) in pairs.OrderBy(p => p.Dist))
        {
            if (usedCur.Contains(cur) || usedPrev.Contains(prev))
            {
                continue;
            }

            usedCur.Add(cur);
            usedPrev.Add(prev);
            seen[cur] = _previous[prev].SeenFrames + 1;
        }

        return seen;
    }

    private static double CenterX(Rect r) => r.X + r.Width / 2.0;

    private static double CenterY(Rect r) => r.Y + r.Height / 2.0;
}

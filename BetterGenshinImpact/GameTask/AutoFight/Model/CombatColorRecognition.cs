using BetterGenshinImpact.Core.Recognition.OpenCv;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 伤害数字颜色模式找到的一个色块（通常是一个字）
/// </summary>
/// <param name="Rect">色块外接框，整图坐标</param>
/// <param name="Area">色块像素数</param>
public readonly record struct DamageNumberBlob(Rect Rect, int Area);

/// <summary>
/// 战斗中按颜色识别的纯函数：输入一张 BGR 图和搜索区域，输出结果，不依赖运行环境和配置。
/// <see cref="AvatarRecognition"/> 的血条和伤害数字颜色模式都调用这里，离线探针也直接调用，保证两边是同一套算法。
/// </summary>
public static class CombatColorRecognition
{
    /// <summary>敌人血条的红色（RGB），要求像素颜色完全相等</summary>
    public static readonly Scalar BloodBarRgb = new(255, 90, 90);

    /// <summary>伤害数字的 7 种元素色（RGB），要求像素颜色完全相等</summary>
    public static readonly Scalar[] DamageNumberRgb =
    [
        new(225, 155, 255), // 雷 #E19BFF
        new(153, 255, 255), // 冰 #99FFFF
        new(51, 204, 255),  // 水 #33CCFF
        new(102, 255, 204), // 风 #66FFCC
        new(255, 155, 0),   // 火 #FF9B00
        new(0, 234, 82),    // 草 #00EA52
        new(255, 204, 102), // 岩 #FFCC66
    ];

    /// <summary>
    /// 在搜索区域内找红色血条的连通域
    /// </summary>
    /// <param name="bgr">BGR 三通道整图</param>
    /// <param name="roi">搜索区域，超出图像的部分会被裁掉</param>
    /// <returns>每个连通域的外接框，整图坐标</returns>
    public static List<Rect> FindBloodBars(Mat bgr, Rect roi)
    {
        var results = new List<Rect>();
        var area = roi.Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return results;
        }

        using var cropped = new Mat(bgr, area);
        using var mask = OpenCvCommonHelper.Threshold(cropped, BloodBarRgb);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var numLabels = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
            connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);
        for (var i = 1; i < numLabels; i++)
        {
            results.Add(new Rect(
                stats.At<int>(i, (int)ConnectedComponentsTypes.Left) + area.X,
                stats.At<int>(i, (int)ConnectedComponentsTypes.Top) + area.Y,
                stats.At<int>(i, (int)ConnectedComponentsTypes.Width),
                stats.At<int>(i, (int)ConnectedComponentsTypes.Height)));
        }

        return results;
    }

    /// <summary>
    /// 在搜索区域内按 7 种元素色找伤害数字的色块：所有颜色合成一张掩码后做连通域分析，舍弃高度不足的色块
    /// </summary>
    /// <param name="bgr">BGR 三通道整图</param>
    /// <param name="roi">搜索区域，超出图像的部分会被裁掉</param>
    /// <param name="minHeight">色块最小高度（像素）</param>
    /// <returns>色块列表，整图坐标</returns>
    public static List<DamageNumberBlob> FindDamageNumberBlobs(Mat bgr, Rect roi, int minHeight)
    {
        var results = new List<DamageNumberBlob>();
        var area = roi.Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return results;
        }

        using var cropped = new Mat(bgr, area);
        using var rgbMat = new Mat();
        Cv2.CvtColor(cropped, rgbMat, ColorConversionCodes.BGR2RGB);
        using var combinedMask = new Mat(cropped.Size(), MatType.CV_8UC1, Scalar.All(0));
        foreach (var color in DamageNumberRgb)
        {
            using var mask = new Mat();
            Cv2.InRange(rgbMat, color, color, mask);
            Cv2.BitwiseOr(combinedMask, mask, combinedMask);
        }

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var numLabels = Cv2.ConnectedComponentsWithStats(combinedMask, labels, stats, centroids,
            connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);
        for (var i = 1; i < numLabels; i++)
        {
            var height = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            if (height < minHeight)
            {
                continue;
            }

            results.Add(new DamageNumberBlob(
                new Rect(
                    stats.At<int>(i, (int)ConnectedComponentsTypes.Left) + area.X,
                    stats.At<int>(i, (int)ConnectedComponentsTypes.Top) + area.Y,
                    stats.At<int>(i, (int)ConnectedComponentsTypes.Width),
                    height),
                stats.At<int>(i, (int)ConnectedComponentsTypes.Area)));
        }

        return results;
    }

    /// <summary>
    /// 把同一行上相邻的色块合并成一行文字的框（一个伤害数字通常由多个字的色块组成）。
    /// 两个色块竖直方向重叠超过较矮者的一半、水平间隔不超过较高者的 0.8 倍时归为同一行。
    /// </summary>
    /// <param name="blobs">色块</param>
    /// <returns>每行文字的外接框</returns>
    public static List<Rect> MergeDamageNumberLines(IReadOnlyList<DamageNumberBlob> blobs)
    {
        var lines = new List<Rect>();
        foreach (var blob in blobs.OrderBy(b => b.Rect.X))
        {
            var r = blob.Rect;
            var merged = false;
            for (var k = 0; k < lines.Count; k++)
            {
                var line = lines[k];
                var overlap = Math.Min(line.Bottom, r.Bottom) - Math.Max(line.Top, r.Top);
                var gap = r.X - line.Right;
                var tall = Math.Max(line.Height, r.Height);
                if (overlap >= 0.5 * Math.Min(line.Height, r.Height) && gap <= 0.8 * tall && r.X >= line.X - tall)
                {
                    lines[k] = line | r;
                    merged = true;
                    break;
                }
            }

            if (!merged)
            {
                lines.Add(r);
            }
        }

        return lines;
    }
}

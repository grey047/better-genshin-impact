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

    /// <summary>伤害数字 7 种元素色的名字，和 <see cref="DamageNumberRgb"/> 一一对应</summary>
    public static readonly string[] DamageNumberColorNames = ["雷", "冰", "水", "风", "火", "草", "岩"];

    /// <summary>白色（物理）伤害数字的最低亮度（RGB 三个通道都不低于此值）。只做影子记录，阈值待实机校准</summary>
    private const int WhiteNumberMin = 245;

    /// <summary>左侧界面（队伍头像等）的宽度（像素，1080P），里面的红色不是怪</summary>
    private const int LeftUiWidth = 200;

    /// <summary>特写血条的上沿最低到哪（像素，1080P）</summary>
    private const int CloseUpBarMaxTop = 70;

    /// <summary>特写血条的最小厚度（像素，1080P）：正常血条 5～12</summary>
    private const int CloseUpBarMinHeight = 13;

    /// <summary>特写血条一截的最小宽度（像素，1080P）</summary>
    private const int CloseUpBarMinWidth = 25;

    /// <summary>红色连通域宽高都不小于此值（像素）才可能是血条，再小的是零星红点</summary>
    private const int MinBarPixels = 3;

    /// <summary>固定位置的首领血条所在区域（1080P）：上沿 Y 的范围、最大厚度、左右边界（不同首领的血条长短不一，左端有 722 和 758 两种）</summary>
    private const int BossStripTop = 80, BossStripBottom = 88, BossStripMaxHeight = 12, BossStripLeft = 715, BossStripRight = 1205;

    /// <summary>白色伤害数字一个字的最小高度（像素，1080P）</summary>
    private const int WhiteDigitMinHeight = 20;

    /// <summary>白色伤害数字一个字的最大高度（像素，1080P）：再高的是雪地、天空这类大块亮色</summary>
    private const int WhiteDigitMaxHeight = 60;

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
    /// 从红色连通域里找特写血条：怪贴脸或很高大时，它头顶的血条被放大（厚 14～44 像素、最宽一千多像素），钉在画面最上面（上沿 Y 42～50）。
    /// YOLO 只认得正常大小的血条，怪物模型又常被这么近的身体难住，2026-12-12 的截图里有 11% 是这种画面，其中 69% 两个模型都没看到，
    /// 怪就在眼前却判成"不在画面里"。固定位置的首领血条在 Y 83、厚 7，不会混进来
    /// </summary>
    /// <param name="redBars"><see cref="FindBloodBars"/> 的结果（1080P）</param>
    /// <returns>合成一条的外接框（血条会被特效、界面挡成几截），没有时为 null</returns>
    public static Rect? FindCloseUpBar(IEnumerable<Rect> redBars)
    {
        Rect? merged = null;
        foreach (var bar in redBars.Where(r => r is { X: > LeftUiWidth, Y: <= CloseUpBarMaxTop, Height: >= CloseUpBarMinHeight, Width: >= CloseUpBarMinWidth }))
        {
            merged = merged is { } m ? m.Union(bar) : bar;
        }

        return merged;
    }

    /// <summary>
    /// 一个红色连通域能不能当作怪的位置去追（持续索敌转镜头用）：一两个像素的红点不是血条；固定位置的首领血条是界面，
    /// 不代表首领在画面里的位置。首领血条被特效挡住左边时，剩下的碎块原来会被当成普通血条，每次都把"多久没看到目标"清零，
    /// 镜头就一直不去转向画面外的怪（2026-12-12 丘丘岩盔王那场，箭头在背后，镜头 4 秒没动）
    /// </summary>
    /// <param name="bar">红色连通域（1080P）</param>
    public static bool IsFollowableBar(Rect bar)
    {
        if (bar.Width < MinBarPixels || bar.Height < MinBarPixels)
        {
            return false;
        }

        var bossStrip = bar is { Y: >= BossStripTop and <= BossStripBottom, Height: <= BossStripMaxHeight, X: >= BossStripLeft }
                        && bar.Right <= BossStripRight;
        return !bossStrip;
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
    /// 一行伤害数字的主色：数行内每种元素色的像素，取最多的那种，返回颜色名（雷冰水风火草岩）；一个像素都没有时返回 null
    /// </summary>
    /// <param name="bgr">BGR 三通道整图</param>
    /// <param name="line">伤害数字行的外接框，整图坐标</param>
    public static string? DominantDamageColor(Mat bgr, Rect line)
    {
        var area = line.Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return null;
        }

        using var cropped = new Mat(bgr, area);
        using var rgbMat = new Mat();
        Cv2.CvtColor(cropped, rgbMat, ColorConversionCodes.BGR2RGB);
        var best = -1;
        var bestCount = 0;
        for (var i = 0; i < DamageNumberRgb.Length; i++)
        {
            using var mask = new Mat();
            Cv2.InRange(rgbMat, DamageNumberRgb[i], DamageNumberRgb[i], mask);
            var count = Cv2.CountNonZero(mask);
            if (count > bestCount)
            {
                best = i;
                bestCount = count;
            }
        }

        return best >= 0 ? DamageNumberColorNames[best] : null;
    }

    /// <summary>
    /// 在搜索区域内找白色（物理）伤害数字的色块：三个通道都不低于 <see cref="WhiteNumberMin"/>，
    /// 高度在一个字的范围内、宽度不超过高度的 1.3 倍（数字是窄的）。只做影子记录，用 OCR 复核后才算
    /// </summary>
    /// <param name="bgr">BGR 三通道整图</param>
    /// <param name="roi">搜索区域，超出图像的部分会被裁掉</param>
    /// <returns>色块列表，整图坐标</returns>
    public static List<DamageNumberBlob> FindWhiteNumberBlobs(Mat bgr, Rect roi)
    {
        var results = new List<DamageNumberBlob>();
        var area = roi.Intersect(new Rect(0, 0, bgr.Width, bgr.Height));
        if (area.Width <= 0 || area.Height <= 0)
        {
            return results;
        }

        using var cropped = new Mat(bgr, area);
        using var mask = new Mat();
        Cv2.InRange(cropped, new Scalar(WhiteNumberMin, WhiteNumberMin, WhiteNumberMin), new Scalar(255, 255, 255), mask);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var numLabels = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
            connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);
        for (var i = 1; i < numLabels; i++)
        {
            var width = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
            var height = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);
            if (height < WhiteDigitMinHeight || height > WhiteDigitMaxHeight || width > height * 1.3)
            {
                continue;
            }

            results.Add(new DamageNumberBlob(
                new Rect(
                    stats.At<int>(i, (int)ConnectedComponentsTypes.Left) + area.X,
                    stats.At<int>(i, (int)ConnectedComponentsTypes.Top) + area.Y,
                    width,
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

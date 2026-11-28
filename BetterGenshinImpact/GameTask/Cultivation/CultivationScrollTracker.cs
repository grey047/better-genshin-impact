using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 测量两张截图之间材料列表滚动了多少像素：从上一张截取几条横带，分别在下一张里做模板匹配，按多数结果定移动量。
/// 用于把每张截图里的行换算成整页坐标，跨截图去重。
/// </summary>
public static class CultivationScrollTracker
{
    /// <summary>实测：连续 8 次单格滚轮约移动 145 像素。</summary>
    public const int ExpectedStep = 145;

    /// <summary>横带左边界。</summary>
    private const int BandLeft = 650;

    /// <summary>横带宽度（避开右侧滚动条）。</summary>
    private const int BandWidth = 1180;

    /// <summary>横带高度。</summary>
    private const int BandHeight = 80;

    /// <summary>单条横带的匹配分数下限；被鼠标悬停高亮改变的横带达不到，会被排除。</summary>
    private const double MinScore = 0.97;

    /// <summary>横带灰度标准差下限，太平的横带（空白间隔）匹配不出位置。</summary>
    private const double MinTexture = 8;

    /// <summary>向下滚动时移动量的搜索范围：最少（允许一点误差）。</summary>
    private const int MinOffset = -5;

    /// <summary>向下滚动时移动量的搜索范围：最多。</summary>
    private const int MaxOffset = 300;

    /// <summary>两条横带的结果相差不超过这么多算同一票。</summary>
    private const int VoteTolerance = 2;

    /// <summary>横带的上边界：覆盖整个可见列表。</summary>
    private static readonly int[] BandTops = [330, 450, 570, 690, 810, 930];

    /// <summary>
    /// 测量从 <paramref name="previous"/> 到 <paramref name="current"/> 列表向上移动的像素数（向下滚动为正）。
    /// 每条横带只在「向下滚动可能到达」的范围里找最高分；相邻几行长得像、鼠标悬停的行会变亮，单条横带可能对错，
    /// 所以按多数结果决定。
    /// </summary>
    /// <param name="previous">上一张 1080P 截图。</param>
    /// <param name="current">这一张 1080P 截图。</param>
    /// <returns>移动的像素数；没有任何横带可信时为空。</returns>
    public static int? MeasureOffset(Mat previous, Mat current)
    {
        var votes = new List<(int Offset, double Score)>();
        foreach (var bandTop in BandTops)
        {
            using var band = new Mat(previous, new Rect(BandLeft, bandTop, BandWidth, BandHeight));
            if (!HasTexture(band)) continue;

            // 移动量 offset 对应下一张里的位置 bandTop - offset，只在可能的范围里找
            var searchTop = Math.Max(CultivationGuideLayout.ListTop, bandTop - MaxOffset);
            var searchBottom = Math.Min(CultivationGuideLayout.ListBottom, bandTop - MinOffset + BandHeight);
            if (searchBottom - searchTop < BandHeight) continue;
            using var search = new Mat(current, new Rect(BandLeft, searchTop, BandWidth, searchBottom - searchTop));
            using var scores = new Mat();
            Cv2.MatchTemplate(search, band, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var max, out _, out var location);
            if (!double.IsFinite(max) || max < MinScore) continue;
            votes.Add((bandTop - (location.Y + searchTop), max));
        }

        if (votes.Count == 0)
        {
            return null;
        }

        // 票数最多的移动量；票数相同时取总分高的
        var best = votes
            .Select(vote => votes.Where(other => Math.Abs(other.Offset - vote.Offset) <= VoteTolerance).ToList())
            .OrderByDescending(group => group.Count)
            .ThenByDescending(group => group.Sum(item => item.Score))
            .First();
        return best.OrderBy(item => item.Offset).ElementAt(best.Count / 2).Offset;
    }

    /// <summary>
    /// 横带是否有足够的纹理（文字、图标）可供匹配。
    /// </summary>
    /// <param name="band">横带。</param>
    /// <returns>有纹理时为 true。</returns>
    private static bool HasTexture(Mat band)
    {
        using var gray = new Mat();
        Cv2.CvtColor(band, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.MeanStdDev(gray, out _, out var stddev);
        return stddev.Val0 >= MinTexture;
    }
}

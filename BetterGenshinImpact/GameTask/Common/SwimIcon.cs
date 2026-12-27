using System;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>
/// 看画面右下角有没有游泳图标。游泳时右下角会出现鼠标图标，带有黄色色块，不受改按键影响。
/// 战斗、走路赶路、4b 一直看都用这一份，不各写各的。
/// </summary>
/// <remarks>
/// 只要求"有黄色"会误报：钟离等角色的大招图标亮着时，金色的边也会落进这块小方格（2026-12-19 训练会话看图确认）。
/// 2026-12-20 用 BGI 这份代码逐张查了战斗存图里判成游泳的 34 张：真游泳的 29 张黄色 41～45 个像素，
/// 大招图标亮着的 5 张只有 2～9 个。所以按最大一块黄色的大小判，至少 <see cref="MinArea"/> 个像素才算。
/// </remarks>
public static class SwimIcon
{
    /// <summary>看的那块小方格（1080p）：鼠标图标里黄色的部分</summary>
    private static readonly Rect Box = new(1819, 1025, 9, 11);

    /// <summary>黄色的下限（RGB）</summary>
    private static readonly Scalar Low = new(242, 223, 39);

    /// <summary>黄色的上限（RGB）</summary>
    private static readonly Scalar High = new(255, 233, 44);

    /// <summary>最大一块黄色至少多少个像素才算游泳图标：真图标 41～45，大招图标的金边 2～9</summary>
    internal const int MinArea = 20;

    /// <summary>画面上有没有游泳图标</summary>
    /// <param name="region">游戏画面</param>
    public static bool IsVisible(Region region)
    {
        var image = region.ToImageRegion();
        var own = !ReferenceEquals(image, region);
        try
        {
            using var crop = image.DeriveCrop(Box.X, Box.Y, Box.Width, Box.Height);
            return LargestYellowArea(crop.SrcMat) >= MinArea;
        }
        finally
        {
            if (own)
            {
                image.Dispose();
            }
        }
    }

    /// <summary>一块小图里最大一块黄色有多少个像素</summary>
    /// <param name="crop">右下角那块小方格（BGR）</param>
    internal static int LargestYellowArea(Mat crop)
    {
        using var mask = OpenCvCommonHelper.Threshold(crop, Low, High);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity4, MatType.CV_32S);
        var largest = 0;
        // 第 0 块是背景
        for (var i = 1; i < count; i++)
        {
            largest = Math.Max(largest, stats.At<int>(i, (int)ConnectedComponentsTypes.Area));
        }

        return largest;
    }
}

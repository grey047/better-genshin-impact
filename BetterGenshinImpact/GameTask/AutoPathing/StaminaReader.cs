using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 看体力回满了没有。体力没满时，人右边有一条弧，里面剩多少体力就有多长一段黄色；满了整条弧就消失。
/// 赶路技能那边按像素数算体力的多少（<see cref="SkillBoostHelper"/>），这里只要知道满没满。
/// </summary>
public static class StaminaReader
{
    /// <summary>弧所在方框的左边（1080p）</summary>
    private const int BoxLeft = 1000;

    /// <summary>弧所在方框的上边（1080p）</summary>
    private const int BoxTop = 430;

    /// <summary>弧所在方框的宽（1080p）</summary>
    private const int BoxWidth = 100;

    /// <summary>弧所在方框的高（1080p）</summary>
    private const int BoxHeight = 200;

    /// <summary>黄色的下限（BGR）。弧的黄色是 0,199,255，留一点余量给截图压缩</summary>
    private static readonly Scalar YellowLow = new(0, 177, 235);

    /// <summary>黄色的上限（BGR）</summary>
    private static readonly Scalar YellowHigh = new(50, 221, 255);

    /// <summary>连成一片的黄色至少这么多像素（1080p）才算，满的时候约 240</summary>
    private const int MinArea = 20;

    /// <summary>弧很细，一段最宽这么多（1080p）；更宽的是别的黄色东西</summary>
    private const int MaxWidth = 22;

    /// <summary>
    /// 弧里的黄色一共有多少像素（折算成 1080p），0 是没有弧。
    /// 只看颜色和粗细会认错：别的黄色东西正好在这一块也算进来，要靠它长不长来分（<see cref="StaminaWait"/>）
    /// </summary>
    /// <param name="screen">整个游戏画面（BGR）</param>
    public static double ReadArc(Mat screen)
    {
        var scale = screen.Height / 1080d;
        var box = new Rect((int)(BoxLeft * scale), (int)(BoxTop * scale), (int)(BoxWidth * scale), (int)(BoxHeight * scale));
        if (box.Width <= 0 || box.Height <= 0 || box.Right > screen.Width || box.Bottom > screen.Height)
        {
            return 0;
        }

        using var area = new Mat(screen, box);
        using var yellow = new Mat();
        Cv2.InRange(area, YellowLow, YellowHigh, yellow);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(yellow, labels, stats, centroids);

        // 弧分成几格，每格是一块。第 0 块是背景
        var total = 0;
        for (var i = 1; i < count; i++)
        {
            var size = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (size >= MinArea * scale * scale
                && stats.At<int>(i, (int)ConnectedComponentsTypes.Width) <= MaxWidth * scale)
            {
                total += size;
            }
        }

        return total / (scale * scale);
    }
}

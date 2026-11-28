using System.Collections.Generic;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 在提升指南角色页截图里找出完整可见的材料图标。纯图像处理，不做 OCR。
/// 做法：材料图标是彩色或深色方块，背景是米色卡片；只扫描图标右半部分这一窄列，
/// 逐行统计「不是米色」的像素，连续成段且高度合适的就是一个图标。
/// </summary>
public static class CultivationRowLocator
{
    /// <summary>一行像素里不是米色的比例达到多少算作图标。</summary>
    private const double FilledRatio = 0.7;

    /// <summary>
    /// 找出完整可见的材料图标。
    /// </summary>
    /// <param name="frame">1920×1080 的 BGR 或 BGRA 截图。</param>
    /// <returns>图标矩形，按从上到下排序；被列表上下边缘截断的不返回。</returns>
    public static List<Rect> FindIcons(Mat frame)
    {
        var icons = new List<Rect>();
        var width = CultivationGuideLayout.IconProbeRight - CultivationGuideLayout.IconProbeLeft + 1;
        var channels = frame.Channels();
        var start = -1;
        for (var y = CultivationGuideLayout.ListTop; y <= CultivationGuideLayout.ListBottom; y++)
        {
            var filled = 0;
            for (var x = CultivationGuideLayout.IconProbeLeft; x <= CultivationGuideLayout.IconProbeRight; x++)
            {
                byte b, g, r;
                if (channels == 4)
                {
                    var pixel = frame.At<Vec4b>(y, x);
                    (b, g, r) = (pixel.Item0, pixel.Item1, pixel.Item2);
                }
                else
                {
                    var pixel = frame.At<Vec3b>(y, x);
                    (b, g, r) = (pixel.Item0, pixel.Item1, pixel.Item2);
                }

                if (!IsPanel(r, g, b)) filled++;
            }

            var on = filled >= width * FilledRatio && y < CultivationGuideLayout.ListBottom;
            if (on && start < 0)
            {
                start = y;
            }
            else if (!on && start >= 0)
            {
                AddIfComplete(icons, start, y);
                start = -1;
            }
        }

        return icons;
    }

    /// <summary>
    /// 一段连续的图标行：高度合适、上下都没有贴着列表边缘时才算完整图标。
    /// </summary>
    /// <param name="icons">结果列表。</param>
    /// <param name="top">起始行（含）。</param>
    /// <param name="bottom">结束行（不含）。</param>
    private static void AddIfComplete(List<Rect> icons, int top, int bottom)
    {
        var height = bottom - top;
        if (height < CultivationGuideLayout.IconMinHeight || height > CultivationGuideLayout.IconMaxHeight) return;
        if (top <= CultivationGuideLayout.ListTop + 1 || bottom >= CultivationGuideLayout.ListBottom - 1) return;
        icons.Add(new Rect(CultivationGuideLayout.IconLeft, top, CultivationGuideLayout.IconRight - CultivationGuideLayout.IconLeft, height));
    }

    /// <summary>
    /// 是否是米色或白色的面板、卡片背景。
    /// </summary>
    /// <param name="r">红。</param>
    /// <param name="g">绿。</param>
    /// <param name="b">蓝。</param>
    /// <returns>是背景时为 true。</returns>
    private static bool IsPanel(byte r, byte g, byte b) => r > 200 && g > 190 && b > 170;
}

using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using System;

namespace BetterGenshinImpact.GameTask.AutoPick;

/// <summary>画面上的 F 交互提示指的是什么</summary>
public enum PickPromptKind
{
    /// <summary>没有 F 提示</summary>
    None,

    /// <summary>F 停在能捡的东西上</summary>
    Item,

    /// <summary>列表里没有能捡的东西：烹饪、观察、拆除、开机关、和人说话等</summary>
    Other,

    /// <summary>F 停在不能捡的那一行，上面几行里有能捡的东西：要把选中行往上滚</summary>
    ItemAbove,
}

/// <summary>
/// 看 F 交互列表里有没有能捡的东西。只看图标不读字：能捡的是彩色的物品图标，
/// 烹饪、观察、拆除、激活机关、称赞、宝箱这些动作都是纯白的单色图标。
/// </summary>
/// <remarks>
/// 来历：以前只看有没有 F 键，站在锅或机关旁边时会一直等自动拾取按键，等不到就放弃掉落物
/// （2026-12-13～16 共 27 次放弃，25 次是这样）。用 1790 张带 F 提示的拾取截图核对过：
/// 动作图标的纯白部分占 29% 以上，物品图标（含数量角标）最多约 10%。
/// </remarks>
public static class PickPromptReader
{
    /// <summary>图标所在列的左边（1080p）。按下 F 时 F 键会左右晃，图标不动，所以不从 F 键的横坐标推</summary>
    private const int IconLeft = 1169;

    /// <summary>取图标的方框边长（1080p）</summary>
    private const int IconSize = 40;

    /// <summary>图标方框比 F 键高出多少（1080p）</summary>
    private const int IconRise = 4;

    /// <summary>相邻两行隔多远（1080p）</summary>
    private const int RowHeight = 72;

    /// <summary>列表只有一行时 F 键的上边（1080p）。列表总是上下居中，所以由 F 键的高度能算出上面比下面多几行</summary>
    private const int SingleRowTop = 523;

    /// <summary>纯白：三个通道都不低于这个值</summary>
    private const int WhiteLevel = 235;

    /// <summary>深色底：三个通道都不高于这个值</summary>
    private const int DarkLevel = 110;

    /// <summary>动作图标的纯白部分至少占这么多</summary>
    private const double MinWhite = 0.18;

    /// <summary>动作图标的纯白部分最多占这么多：再多就是整片发白的特效</summary>
    private const double MaxWhite = 0.6;

    /// <summary>动作图标旁边露出的深色底至少占这么多</summary>
    private const double MinDark = 0.3;

    /// <summary>找 F 键并判断提示指的是什么</summary>
    /// <param name="region">整个游戏画面</param>
    /// <param name="pickKey">F 键（或自定义拾取键）的识别对象</param>
    public static PickPromptKind Read(ImageRegion region, RecognitionObject pickKey)
    {
        using var key = region.Find(pickKey);
        return key.IsEmpty() ? PickPromptKind.None : Classify(region.SrcMat, key.Y);
    }

    /// <summary>已经找到 F 键时，判断提示指的是什么</summary>
    /// <param name="screen">整个游戏画面（BGR）</param>
    /// <param name="keyTop">F 键上边的纵坐标</param>
    public static PickPromptKind Classify(Mat screen, int keyTop)
    {
        var scale = screen.Height / 1080.0;
        if (!IsActionRow(screen, keyTop, scale))
        {
            return PickPromptKind.Item;
        }

        // 下面还有几行动作：列表上下居中，下面多一行，上面就也多一行
        var below = 0;
        while (IsActionRow(screen, keyTop + (below + 1) * RowHeight * scale, scale))
        {
            below++;
        }

        // 上面的行数由居中规则定，不靠画面认，背景再花也不会多认出一行
        var above = (int)Math.Round((keyTop / scale - SingleRowTop) / (RowHeight / 2.0)) + below;
        for (var row = 1; row <= above; row++)
        {
            var top = keyTop - row * RowHeight * scale;
            if (IconRect(screen, top, scale) is null)
            {
                break;
            }

            if (!IsActionRow(screen, top, scale))
            {
                return PickPromptKind.ItemAbove;
            }
        }

        return PickPromptKind.Other;
    }

    /// <summary>这一行是不是动作：深色底上的纯白单色图标</summary>
    /// <param name="screen">整个游戏画面（BGR）</param>
    /// <param name="keyTop">F 键停在这一行时的上边</param>
    /// <param name="scale">画面相对 1080p 的比例</param>
    private static bool IsActionRow(Mat screen, double keyTop, double scale)
    {
        if (IconRect(screen, keyTop, scale) is not { } rect)
        {
            return false;
        }

        using var icon = new Mat(screen, rect);
        using var white = new Mat();
        using var dark = new Mat();
        Cv2.InRange(icon, Scalar.All(WhiteLevel), Scalar.All(255), white);
        Cv2.InRange(icon, Scalar.All(0), Scalar.All(DarkLevel), dark);
        double area = rect.Width * rect.Height;
        var whitePart = Cv2.CountNonZero(white) / area;
        return whitePart is >= MinWhite and <= MaxWhite && Cv2.CountNonZero(dark) / area >= MinDark;
    }

    /// <summary>这一行图标的位置，超出画面为空</summary>
    /// <param name="screen">整个游戏画面</param>
    /// <param name="keyTop">F 键停在这一行时的上边</param>
    /// <param name="scale">画面相对 1080p 的比例</param>
    private static Rect? IconRect(Mat screen, double keyTop, double scale)
    {
        var rect = new Rect((int)(IconLeft * scale), (int)Math.Round(keyTop - IconRise * scale), (int)(IconSize * scale), (int)(IconSize * scale));
        return rect.X >= 0 && rect.Y >= 0 && rect.Right <= screen.Width && rect.Bottom <= screen.Height ? rect : null;
    }
}

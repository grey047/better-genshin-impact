using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>人脚下有没有着落</summary>
public enum FootingState
{
    /// <summary>看不出来：队伍栏没显示，或被浅色背景盖住</summary>
    Unknown,

    /// <summary>站在地上</summary>
    OnGround,

    /// <summary>换不了人，也没有开风之翼、没在攀爬：在空中往下掉。跳起来、刚换过人、游泳时也是这样，要看持续多久</summary>
    Unsupported,

    /// <summary>开着风之翼，或在攀爬</summary>
    GliderOrClimb,
}

/// <summary>
/// 看人是不是在空中。在空中不能换人，所以右边队伍栏里其他角色的名字都会变暗，站在地上时是纯白的。
/// </summary>
/// <remarks>
/// 来历：用 2026-11-29 的六段手动游玩录像核对，冲刺变暗约 0.3 秒，跳一次 0.8～1.1 秒，换人 1 秒，再长的是掉下去、滑翔、攀爬和游泳。
/// </remarks>
public static class FootingReader
{
    /// <summary>编号框里取一条竖带：离画面右边多远（1080p）</summary>
    private const int BoxStripRight = 61;

    /// <summary>竖带的宽（1080p）</summary>
    private const int BoxStripWidth = 26;

    /// <summary>队伍栏的上边（1080p）</summary>
    private const int PartyTop = 180;

    /// <summary>队伍栏的高（1080p）</summary>
    private const int PartyHeight = 460;

    /// <summary>编号框最矮多高（1080p），实际约 24</summary>
    private const int MinBoxHeight = 18;

    /// <summary>编号框最高多高（1080p），再高就是浅色背景</summary>
    private const int MaxBoxHeight = 30;

    /// <summary>编号框一行里白色至少占这么多，剩下的是数字</summary>
    private const double MinBoxWhite = 0.45;

    /// <summary>名字所在方框离画面右边多远（1080p）。名字靠右对齐，一个字的名字也在里面</summary>
    private const int NameRight = 220;

    /// <summary>名字所在方框的宽（1080p）</summary>
    private const int NameWidth = 65;

    /// <summary>名字所在方框的高（1080p）</summary>
    private const int NameHeight = 38;

    /// <summary>名字方框的上边比编号框中心高多少（1080p）</summary>
    private const int NameRise = 24;

    /// <summary>编号框的白色：三个通道都不低于这个值</summary>
    private const int BoxWhiteLevel = 225;

    /// <summary>名字没变暗时的白色：三个通道都不低于这个值</summary>
    private const int NameWhiteLevel = 235;

    /// <summary>名字没变暗时，白色至少占方框这么多</summary>
    private const double MinNameWhite = 0.03;

    /// <summary>看一眼画面，判断人脚下有没有着落</summary>
    /// <param name="region">整个游戏画面</param>
    public static FootingState Read(ImageRegion region)
    {
        return AreOthersDimmed(region.SrcMat) switch
        {
            null => FootingState.Unknown,
            false => FootingState.OnGround,
            _ => Bv.GetMotionStatus(region) == MotionStatus.Normal ? FootingState.Unsupported : FootingState.GliderOrClimb,
        };
    }

    /// <summary>队伍栏里没出战的角色是不是都变暗了；一个都没看到时为空</summary>
    /// <param name="screen">整个游戏画面（BGR）</param>
    public static bool? AreOthersDimmed(Mat screen)
    {
        var scale = screen.Height / 1080d;
        var strip = Scaled(screen.Width - BoxStripRight * scale, PartyTop * scale, BoxStripWidth, PartyHeight, scale);
        if (!IsInside(strip, screen))
        {
            return null;
        }

        // 1. 没出战的角色后面是白底黑字的编号框，出战的是半透明的。几个人的队伍、在哪个位置都能找到
        using var box = new Mat(screen, strip);
        using var white = new Mat();
        Cv2.InRange(box, Scalar.All(BoxWhiteLevel), Scalar.All(255), white);
        using var rows = new Mat();
        Cv2.Reduce(white, rows, ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_32F);

        var found = false;
        var top = -1;
        for (var y = 0; y <= rows.Rows; y++)
        {
            if (y < rows.Rows && rows.At<float>(y, 0) >= 255 * MinBoxWhite)
            {
                top = top < 0 ? y : top;
                continue;
            }

            var height = top < 0 ? 0 : y - top;
            var center = strip.Y + top + height / 2d;
            top = -1;
            if (height < MinBoxHeight * scale || height > MaxBoxHeight * scale)
            {
                continue;
            }

            // 2. 编号框左边的名字只要有一个还是纯白的，就能换人，人站在地上
            var name = Scaled(screen.Width - NameRight * scale, center - NameRise * scale, NameWidth, NameHeight, scale);
            if (!IsInside(name, screen))
            {
                continue;
            }

            found = true;
            if (HasWhiteText(screen, name))
            {
                return false;
            }
        }

        return found ? true : null;
    }

    /// <summary>方框里有没有纯白的字</summary>
    /// <param name="screen">整个游戏画面（BGR）</param>
    /// <param name="rect">方框</param>
    private static bool HasWhiteText(Mat screen, Rect rect)
    {
        using var area = new Mat(screen, rect);
        using var white = new Mat();
        Cv2.InRange(area, Scalar.All(NameWhiteLevel), Scalar.All(255), white);
        return Cv2.CountNonZero(white) >= MinNameWhite * rect.Width * rect.Height;
    }

    /// <summary>按画面大小换算方框</summary>
    /// <param name="left">左边（实际像素）</param>
    /// <param name="top">上边（实际像素）</param>
    /// <param name="width">宽（1080p）</param>
    /// <param name="height">高（1080p）</param>
    /// <param name="scale">实际高度是 1080p 的几倍</param>
    private static Rect Scaled(double left, double top, int width, int height, double scale) =>
        new((int)left, (int)top, (int)(width * scale), (int)(height * scale));

    /// <summary>方框是不是整个在画面里</summary>
    /// <param name="rect">方框</param>
    /// <param name="screen">整个游戏画面</param>
    private static bool IsInside(Rect rect, Mat screen) =>
        rect.X >= 0 && rect.Y >= 0 && rect.Width > 0 && rect.Height > 0 && rect.Right <= screen.Width && rect.Bottom <= screen.Height;
}

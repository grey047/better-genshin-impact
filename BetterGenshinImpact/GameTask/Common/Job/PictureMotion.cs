using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 两帧画面之间镜头转了多少
/// </summary>
/// <param name="Degrees">横向转过的角度（度，绝对值）；超过约 25° 就量不准了，这时 <paramref name="Response"/> 很低</param>
/// <param name="Response">把握（0～1）：同一个画面约 0.9，转得太多、对不上时约 0.2</param>
/// <param name="Identical">两帧一模一样：截图来源还没给出新的一帧，不能拿来判断</param>
public readonly record struct PictureShift(double Degrees, double Response, bool Identical)
{
    /// <summary>差在这以内（度）算没动</summary>
    private const double StillDegrees = 1;

    /// <summary>把握至少要到这里才算数</summary>
    private const double MinResponse = 0.5;

    /// <summary>画面没动：两帧确实是前后两帧，并且对得上、几乎没有位移</summary>
    public bool Still => !Identical && Degrees <= StillDegrees && Response >= MinResponse;
}

/// <summary>
/// 看画面停了没有：取画面中上部一条（避开小地图、血条、人物），缩小后做相位相关量横向位移，一次不到 2 毫秒。
/// 转镜头以后画面 0.2 秒内就停稳了，小地图的视野朝向要 0.45 秒左右才跟上，所以快速看一圈时看画面、不等小地图。
/// 用户 2026-11-29 的录像验证：相邻两帧的位移和特征点匹配量出来的差 0.1° 左右
/// </summary>
public sealed class PictureMotion : IDisposable
{
    /// <summary>缩小后的宽、高（像素）</summary>
    private const int StripWidth = 240;

    private const int StripHeight = 68;

    /// <summary>取画面的哪一条（占画面宽高的比例）</summary>
    private const double Left = 0.2, Right = 0.8, Top = 0.07, Bottom = 0.36;

    /// <summary>缩小后每像素对应多少度</summary>
    private const double DegreesPerStripPixel = 1920 * (Right - Left) / StripWidth * ScanPickTracker.DegreesPerPixel1080;

    /// <summary>相位相关用的窗函数，压住两边</summary>
    private readonly Mat _window = new();

    /// <summary>创建窗函数</summary>
    public PictureMotion()
    {
        Cv2.CreateHanningWindow(_window, new Size(StripWidth, StripHeight), MatType.CV_32FC1);
    }

    /// <summary>从整张截图取出要比的那一条（灰度、缩小），由调用方释放</summary>
    /// <param name="bgr">整张截图（BGR）</param>
    public static Mat Strip(Mat bgr)
    {
        var roi = new Rect((int)(bgr.Width * Left), (int)(bgr.Height * Top), (int)(bgr.Width * (Right - Left)), (int)(bgr.Height * (Bottom - Top)));
        using var part = new Mat(bgr, roi);
        using var small = new Mat();
        using var grey = new Mat();
        Cv2.Resize(part, small, new Size(StripWidth, StripHeight), 0, 0, InterpolationFlags.Area);
        Cv2.CvtColor(small, grey, small.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        var result = new Mat();
        grey.ConvertTo(result, MatType.CV_32FC1);
        return result;
    }

    /// <summary>比两条，量出横向转了多少度</summary>
    /// <param name="before">前一帧的那一条</param>
    /// <param name="after">后一帧的那一条</param>
    public PictureShift Compare(Mat before, Mat after)
    {
        if (Cv2.Norm(before, after, NormTypes.INF) == 0)
        {
            return new PictureShift(0, 1, true);
        }

        var shift = Cv2.PhaseCorrelate(before, after, _window, out var response);
        return new PictureShift(Math.Abs(shift.X) * DegreesPerStripPixel, response, false);
    }

    /// <inheritdoc />
    public void Dispose() => _window.Dispose();
}

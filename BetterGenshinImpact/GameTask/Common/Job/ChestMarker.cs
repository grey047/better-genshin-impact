using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 游戏打在画面上的宝箱图标：附近没开的宝箱、地脉之花的奖励用的是同一个。
/// </summary>
/// <param name="X">图标中心的横坐标（1080p 画面）。</param>
/// <param name="Y">图标中心的纵坐标（1080p 画面）。</param>
/// <param name="DistanceMeters">图标正下方显示的距离（米）；图标贴在屏幕边缘作方向指示、或没读出来时为空。</param>
public readonly record struct ChestMarker(double X, double Y, int? DistanceMeters)
{
    /// <summary>
    /// 箱子在画面外，图标只是贴在边上指个方向。贴边的图标都落在同一个椭圆上（415 张实际截图），
    /// 椭圆里面没有距离的是数字被人物、特效挡住没读出来。
    /// </summary>
    public bool IsEdgeArrow => DistanceMeters == null && Square((X - 960) / 597) + Square((Y - CenterY) / 333) > 0.93;

    /// <summary>贴边的图标绕着转的中心纵坐标（1080p）</summary>
    public const double CenterY = 502;

    /// <summary>平方</summary>
    private static double Square(double value) => value * value;
}

/// <summary>
/// 在画面上找宝箱图标并读出距离。地脉花领奖和打完后开宝箱共用。
/// </summary>
public static class ChestMarkerReader
{
    /// <summary>图标下方的距离文字，例如「4m」「12 m」；OCR 偶尔把 m 读成 rn。</summary>
    private static readonly Regex DistanceRegex = new(@"(\d{1,4})\s*(?:m|rn|M|米)", RegexOptions.Compiled);

    /// <summary>找最像的一个宝箱图标，没有为空。</summary>
    /// <param name="capture">整个游戏画面。</param>
    /// <param name="ocr">读距离用的文字识别，不传用全局的。</param>
    public static ChestMarker? Find(ImageRegion capture, IOcrService? ocr = null)
    {
        using var icon = capture.Find(IconOf(capture));
        return icon.IsEmpty() ? null : Read(capture, icon, ocr ?? OcrFactory.Paddle);
    }

    /// <summary>找画面上全部宝箱图标：附近可能不止一个箱子。</summary>
    /// <param name="capture">整个游戏画面。</param>
    /// <param name="ocr">读距离用的文字识别，不传用全局的。</param>
    public static List<ChestMarker> FindAll(ImageRegion capture, IOcrService? ocr = null) =>
        capture.FindMulti(IconOf(capture)).Select(icon => Read(capture, icon, ocr ?? OcrFactory.Paddle)).ToList();

    /// <summary>
    /// 从图标下方的 OCR 文字里取出距离（米）。读不出来返回空。
    /// </summary>
    /// <param name="text">OCR 文字。</param>
    /// <returns>距离（米）或空。</returns>
    public static int? ParseDistance(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = DistanceRegex.Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, out var meters) ? meters : null;
    }

    /// <summary>宝箱图标的识别对象</summary>
    private static RecognitionObject IconOf(ImageRegion capture) => RecognitionAssets.Get("AutoOpenChest", "ChestIcon", capture);

    /// <summary>
    /// 读图标正下方的距离（例如「4m」）。图标贴在屏幕边缘作方向指示时下方没有距离，距离为空。
    /// </summary>
    /// <param name="capture">整个游戏画面。</param>
    /// <param name="icon">图标的位置。</param>
    /// <param name="ocr">文字识别。</param>
    private static ChestMarker Read(ImageRegion capture, Region icon, IOcrService ocr)
    {
        var scale = capture.Height / 1080.0;
        int? distance = null;
        var labelRect = new Rect((int)(icon.X - 30 * scale), (int)(icon.Bottom + 3 * scale), (int)(icon.Width + 60 * scale), (int)(28 * scale))
            .ClampTo(capture.Width, capture.Height);
        if (labelRect.Width > 0 && labelRect.Height > 0)
        {
            using var label = capture.DeriveCrop(labelRect);
            distance = ParseDistance(ocr.OcrWithoutDetector(label.SrcMat));
        }

        return new ChestMarker((icon.X + icon.Width / 2.0) / scale, (icon.Y + icon.Height / 2.0) / scale, distance);
    }
}

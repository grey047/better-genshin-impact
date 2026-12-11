using System;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;

/// <summary>
/// 走向地脉之花奖励时，每一帧要做的动作。
/// </summary>
public enum LeyLineRewardStep
{
    /// <summary>离花太近却没有「接触地脉之花」提示：站在花上或卡在花里，先后退下来。</summary>
    StepOff,

    /// <summary>宝箱图标不在正前方：转视角对准。</summary>
    Turn,

    /// <summary>已对准、离得还远：按住前进。</summary>
    Forward,

    /// <summary>已对准、已经很近：点按前进，一小步一小步贴近，避免冲过头爬到花上。</summary>
    Creep,

    /// <summary>画面上没有宝箱图标：停下等待或重置视角再找。</summary>
    Search
}

/// <summary>
/// 一帧里看到的地脉之花宝箱图标。
/// </summary>
/// <param name="X">图标中心的横坐标（1080p 画面）。</param>
/// <param name="Y">图标中心的纵坐标（1080p 画面）。</param>
/// <param name="DistanceMeters">图标正下方显示的距离（米）；图标贴在屏幕边缘作方向指示、或没读出来时为空。</param>
public readonly record struct LeyLineRewardMarker(double X, double Y, int? DistanceMeters);

/// <summary>
/// 地脉之花领奖的走位判定，纯计算，便于单元测试。
/// 依据是花头顶的宝箱图标：图标在画面上的位置决定朝哪转，图标下方的距离就是角色和花的相对距离。
/// 「到了」只由任务里的「接触地脉之花」提示决定，这里只管没到时怎么走。
/// </summary>
public static class LeyLineRewardApproach
{
    /// <summary>画面中心横坐标（1080p），角色默认在这一列。</summary>
    public const int ScreenCenterX = 960;

    /// <summary>画面中心纵坐标（1080p）。</summary>
    public const int ScreenCenterY = 540;

    /// <summary>图标偏离正上方不超过这个角度（度）就算对准。沿用旧导航的 10 度。</summary>
    public const double AlignAngleDegrees = 10;

    /// <summary>
    /// 距离不超过这个值（米）还没有「接触地脉之花」提示，就认为站在花上或卡在花里。
    /// 站在花正上方时游戏不给领奖提示，必须先下来（2026-12-11 用户确认）。
    /// </summary>
    public const int OnTopDistanceMeters = 1;

    /// <summary>距离不超过这个值（米）就改成点按前进。</summary>
    public const int CreepDistanceMeters = 5;

    /// <summary>到点后图标在这个距离（米）以内，就认为是这里已打完、还没领的地脉之花。</summary>
    public const int NearbyBloomDistanceMeters = 15;

    /// <summary>图标下方的距离文字，例如「4m」「12 m」；OCR 偶尔把 m 读成 rn。</summary>
    private static readonly Regex DistanceRegex = new(@"(\d{1,4})\s*(?:m|rn|M|米)", RegexOptions.Compiled);

    /// <summary>
    /// 决定这一帧怎么走。调用前任务已确认画面上没有「接触地脉之花」提示。
    /// </summary>
    /// <param name="marker">这一帧的宝箱图标；没找到为空。</param>
    /// <param name="lastDistance">上一次读到的距离（米）；找不到图标时用它判断是不是已经走到花上。</param>
    /// <returns>这一帧的动作。</returns>
    public static LeyLineRewardStep Decide(LeyLineRewardMarker? marker, int? lastDistance)
    {
        if (marker is not { } m)
        {
            // 刚才已经贴着花，现在图标突然找不到：多半是走到花上、图标到了头顶外面
            return lastDistance is { } last && last <= OnTopDistanceMeters ? LeyLineRewardStep.StepOff : LeyLineRewardStep.Search;
        }

        if (m.DistanceMeters is { } distance && distance <= OnTopDistanceMeters)
        {
            return LeyLineRewardStep.StepOff;
        }

        if (!IsAligned(m))
        {
            return LeyLineRewardStep.Turn;
        }

        return m.DistanceMeters is { } near && near <= CreepDistanceMeters ? LeyLineRewardStep.Creep : LeyLineRewardStep.Forward;
    }

    /// <summary>
    /// 图标是否在角色正前方：在画面中心上方，且偏离竖直方向不超过 <see cref="AlignAngleDegrees"/>。
    /// </summary>
    /// <param name="marker">宝箱图标。</param>
    /// <returns>已对准返回 true。</returns>
    public static bool IsAligned(LeyLineRewardMarker marker)
    {
        var xOffset = marker.X - ScreenCenterX;
        var yOffset = ScreenCenterY - marker.Y;
        if (yOffset <= 0)
        {
            return false;
        }

        var angle = Math.Atan2(Math.Abs(xOffset), yOffset) * 180 / Math.PI;
        return angle <= AlignAngleDegrees;
    }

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
}

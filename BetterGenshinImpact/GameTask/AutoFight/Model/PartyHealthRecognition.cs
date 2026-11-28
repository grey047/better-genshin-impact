using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>普通四人队伍 HUD 的可见生命状态；未知不等同于满血或倒下。</summary>
public sealed record PartyMemberHealth(int Index, double? Ratio, bool Defeated)
{
    /// <summary>已读到的存活角色血量低于阈值。</summary>
    public bool IsLow(double threshold = .35) => !Defeated && Ratio is > 0 && Ratio < threshold;
}

/// <summary>只读普通四人 HUD：场上读底部血条，场下读侧栏；不打开菜单、不切人。</summary>
public static class PartyHealthRecognition
{
    /// <summary>识别 16:9 截图中四人的生命状态，动画或菜单缺失血条时返回未知。</summary>
    public static IReadOnlyList<PartyMemberHealth> Read(Mat source, int activeIndex)
    {
        if (source.Empty() || source.Width * 9 != source.Height * 16)
            return Enumerable.Range(1, 4).Select(i => new PartyMemberHealth(i, null, false)).ToArray();
        using var frame = new Mat();
        Cv2.Resize(source, frame, new Size(1920, 1080), 0, 0, InterpolationFlags.Area);
        using var hsv = new Mat();
        Cv2.CvtColor(frame, hsv, ColorConversionCodes.BGR2HSV);
        int[] barY = [289, 381, 473, 565];
        int[] portraitY = [225, 315, 410, 500];
        var result = new List<PartyMemberHealth>();
        for (var i = 0; i < 4; i++)
        {
            var active = activeIndex == i + 1;
            var ratio = active ? ReadBar(hsv, 807, 1107, 1010, 4, 16)
                : ReadBar(hsv, 1690, 1760, barY[i], 4);
            // 空血条不能单独证明死亡；同时要求侧栏灰色头像和可见暗色空血槽。
            var defeated = !active && ratio == null && HasEmptyTrack(frame, barY[i])
                && HasGreyPortrait(hsv, portraitY[i]);
            result.Add(new(i + 1, defeated ? 0 : ratio, defeated));
        }
        return result;
    }

    /// <summary>沿血条左端读取连续填充，忽略右端的生命契约红边和零散特效。</summary>
    private static double? ReadBar(Mat hsv, int left, int right, int y, int halfHeight, int maxGap = 2)
    {
        var first = -1;
        var last = -1;
        var gap = 0;
        for (var x = left; x < right; x++)
        {
            var matches = 0;
            for (var row = y - halfHeight; row <= y + halfHeight; row++)
            {
                var p = hsv.At<Vec3b>(row, x);
                if (p.Item1 > 100 && p.Item2 > 120 &&
                    (p.Item0 is >= 20 and <= 95 || p.Item0 < 10 || p.Item0 > 170)) matches++;
            }
            if (matches >= 2)
            {
                if (first < 0) first = x;
                if (first - left > 5) return null;
                last = x;
                gap = 0;
            }
            // 底部血条被白色生命值数字遮住，允许跨过单个字形；侧栏仍只容忍2像素缝隙。
            else if (first >= 0 && ++gap > maxGap) break;
            else if (first < 0 && x - left > 5) return null;
        }
        return first >= 0 && last - first >= 1 ? Math.Clamp((last - left + 1d) / (right - left), 0, 1) : null;
    }

    /// <summary>要求预期血槽的大部分像素为暗色近灰，排除亮背景和缺失 HUD。</summary>
    private static bool HasEmptyTrack(Mat frame, int y)
    {
        var count = 0;
        for (var x = 1690; x < 1760; x++)
        {
            var p = frame.At<Vec3b>(y, x);
            if (Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) < 105 &&
                Math.Abs(p.Item2 - p.Item1) < 20 && Math.Abs(p.Item1 - p.Item0) < 30) count++;
        }
        return count >= 55;
    }

    /// <summary>只统计头像内部亮像素，避免白发角色周围的暗背景造成灰色误判。</summary>
    private static bool HasGreyPortrait(Mat hsv, int top)
    {
        var bright = 0;
        var grey = 0;
        for (var y = top + 8; y < top + 66; y++)
        for (var x = 1780; x < 1826; x++)
        {
            var p = hsv.At<Vec3b>(y, x);
            if (p.Item2 <= 85) continue;
            bright++;
            if (p.Item1 < 40) grey++;
        }
        return bright >= 200 && grey >= bright * .75;
    }
}

/// <summary>死亡需跨帧确认，防止单帧切人动画或特效触发停止。</summary>
public sealed class PartyDefeatConfirmation
{
    private readonly Dictionary<int, (DateTimeOffset First, int Count)> _candidates = new();

    /// <summary>至少两次观测且相隔 200ms 才返回已确认倒下的队伍位。</summary>
    public int? Observe(IReadOnlyList<PartyMemberHealth> members, DateTimeOffset now)
    {
        foreach (var member in members)
        {
            if (!member.Defeated) { _candidates.Remove(member.Index); continue; }
            var state = _candidates.TryGetValue(member.Index, out var old) ? (old.First, old.Count + 1) : (now, 1);
            _candidates[member.Index] = state;
            if (state.Item2 >= 2 && now - state.Item1 >= TimeSpan.FromMilliseconds(200)) return member.Index;
        }
        return null;
    }
}

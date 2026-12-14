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

/// <summary>
/// 全项目唯一的血量读法：场上角色读底部血条，场下角色读右侧小血条；不打开菜单、不切人。
/// 读不准就返回未知，不猜
/// </summary>
public static class PartyHealthRecognition
{
    /// <summary>右侧小血条和头像所在的区域（1080P 坐标）。边界取 6 的倍数，常见分辨率缩放后都落在整数像素上</summary>
    private static readonly Rect SideArea = new(1680, 210, 150, 390);

    /// <summary>底部血条所在的区域（1080P 坐标），边界同样取 6 的倍数</summary>
    private static readonly Rect ActiveBarArea = new(798, 990, 318, 36);

    /// <summary>四个位置小血条的中线</summary>
    private static readonly int[] SideBarY = [290, 381, 472, 563];

    /// <summary>四个位置头像脸部的上沿</summary>
    private static readonly int[] PortraitY = [245, 335, 430, 520];

    /// <summary>小血条左端</summary>
    private const int SideBarLeft = 1690;

    /// <summary>小血条总长</summary>
    private const int SideBarLength = 70;

    /// <summary>两端是尖角，各有这么多列不参与比较</summary>
    private const int SideBarTip = 3;

    /// <summary>参与比较的列数</summary>
    private const int SideBarSpan = SideBarLength - 2 * SideBarTip;

    /// <summary>血量到 30% 变红：红色不会比这更长，绿色不会比这更短（1.8 万张截图里没有例外）</summary>
    private const int SideBarRedLength = 21;

    /// <summary>底部血条左端</summary>
    private const int ActiveBarLeft = 807;

    /// <summary>底部血条总长</summary>
    private const int ActiveBarLength = 300;

    /// <summary>单列颜色误差的上限，免得一小块特效盖过整条的判断</summary>
    private const double MaxColumnError = 60;

    /// <summary>小血条的一种画法：填充色、空槽色（BGR）、整体不透明度、是不是红色</summary>
    /// <param name="Fill">填充色</param>
    /// <param name="Track">空槽色，自身还是半透明的</param>
    /// <param name="Opacity">整条的不透明度：刚换过人时是 1，平时淡下去到约 0.42</param>
    /// <param name="IsRed">红色（低于 30%）还是绿色</param>
    private sealed record BarLook(double[] Fill, double[] Track, double Opacity, bool IsRed);

    /// <summary>小血条只有这四种画法</summary>
    private static readonly BarLook[] BarLooks = new[] { 1, .42 }.SelectMany(opacity => new[]
    {
        new BarLook([34, 215, 150], [1, 91, 29], opacity, false),
        new BarLook([102, 102, 255], [37, 38, 80], opacity, true)
    }).ToArray();

    /// <summary>识别 16:9 截图中四人的生命状态，动画或菜单缺失血条时返回未知。</summary>
    /// <param name="source">游戏截图，任意 16:9 分辨率</param>
    /// <param name="activeIndex">场上角色的位置（1 起）；0 表示不知道，这时只读右侧小血条，场上那位是未知</param>
    public static IReadOnlyList<PartyMemberHealth> Read(Mat source, int activeIndex)
    {
        if (!IsSupported(source))
            return Enumerable.Range(1, 4).Select(i => new PartyMemberHealth(i, null, false)).ToArray();
        using var side = Crop1080P(source, SideArea);
        return Enumerable.Range(0, 4).Select(slot => activeIndex == slot + 1
            ? new PartyMemberHealth(slot + 1, ReadActive(source), false)
            : ReadSide(side, slot)).ToArray();
    }

    /// <summary>
    /// 读场上角色的底部血条，读不到返回 null。底部血条不透明，颜色固定：绿色（有生命之契时盖一层黄色）或红色；
    /// 中间有白色数字，外圈的粉红描边是生命之契，都不算血量
    /// </summary>
    /// <param name="source">游戏截图，任意 16:9 分辨率</param>
    public static double? ReadActive(Mat source)
    {
        if (!IsSupported(source)) return null;
        using var area = Crop1080P(source, ActiveBarArea);
        const int left = ActiveBarLeft - 798;
        const int top = 1006 - 990;

        // 左端尖角后面的一小块决定是绿是红，都不是就是没有血条
        bool isRed;
        if (Count(IsHealthyFill, 2, 4) >= 9) isRed = false;
        else if (Count(IsRedFill, 2, 2) >= 5) isRed = true;
        else return null;
        Func<Vec3b, bool> isFill = isRed ? IsRedFill : IsHealthyFill;

        var last = 2;
        if (!isRed)
        {
            // 空槽后面不会再出现绿色，取最右边一列就行，不用管数字挡住的地方
            for (var x = ActiveBarLength - 1; x > last; x--)
                if (IsFilled(x)) last = x;
        }
        else
        {
            // 红色到不了数字的位置，沿左端往右走，允许断一列
            while (last + 1 < ActiveBarLength && (IsFilled(last + 1) || IsFilled(Math.Min(last + 2, ActiveBarLength - 1)))) last++;
        }

        var ratio = (last + 1d) / ActiveBarLength;
        // 红色超过 30%，或者血条上下的画面也是同一种红：是背景，不是血条
        if (isRed && (ratio > .32 || IsRedAround())) return null;
        return ratio;

        // 左端中间三行、从第 from 列起 width 列里符合颜色的像素数
        int Count(Func<Vec3b, bool> match, int from, int width)
        {
            var count = 0;
            for (var y = top + 3; y < top + 6; y++)
            for (var x = left + from; x < left + from + width; x++)
                if (match(area.At<Vec3b>(y, x))) count++;
            return count;
        }

        // 这一列九行里至少三行是填充色
        bool IsFilled(int x)
        {
            var count = 0;
            for (var y = top; y < top + 9; y++)
                if (isFill(area.At<Vec3b>(y, left + x))) count++;
            return count >= 3;
        }

        // 血条上下外侧、左端附近有没有同样的红色
        bool IsRedAround()
        {
            foreach (var y in (int[]) [7, 8, 32, 33])
                for (var x = left + 2; x < left + 6; x++)
                    if (IsRedFill(area.At<Vec3b>(y, x))) return true;
            return false;
        }
    }

    /// <summary>底部血条的绿色或黄色填充</summary>
    private static bool IsHealthyFill(Vec3b p) =>
        p.Item1 >= 190 && p.Item2 >= 130 && p.Item0 <= 100 && p.Item1 - p.Item0 >= 110;

    /// <summary>底部血条的红色填充（255,90,90）</summary>
    private static bool IsRedFill(Vec3b p) =>
        p.Item2 >= 215 && Math.Abs(p.Item1 - 90) <= 20 && Math.Abs(p.Item0 - 90) <= 20 && Math.Abs(p.Item1 - p.Item0) <= 10;

    /// <summary>
    /// 读一条右侧小血条。它是半透明的，颜色跟着背景变，固定的颜色范围认不准（同一条血在雪地和草地上颜色完全不同）。
    /// 所以先从血条上下紧挨着的地方取背景，算出四种画法在这个背景上各该是什么颜色，再找哪种画法、填到哪一列和画面最像；
    /// 都不像，或者几种长度差不多像，就是未知
    /// </summary>
    /// <param name="side">1080P 的 <see cref="SideArea"/> 区域</param>
    /// <param name="slot">位置，0 起</param>
    private static PartyMemberHealth ReadSide(Mat side, int slot)
    {
        var unknown = new PartyMemberHealth(slot + 1, null, false);
        var barY = SideBarY[slot] - SideArea.Y;
        var left = SideBarLeft - SideArea.X;
        var bar = AverageRows(side, left, barY - 1, barY, barY + 1);
        // 紧贴血条的几行会被生命之契的描边盖住，隔开一点取
        var back = AverageRows(side, left, barY - 8, barY - 7, barY + 7, barY + 8);

        // 没有血条时的误差：画面就是背景
        var plainError = 0d;
        for (var i = 0; i < SideBarSpan; i++)
            plainError += ColumnError(bar, back, SideBarTip + i, back[SideBarTip + i], 0) / SideBarSpan;

        // errors[画法, n]：前 n 列是填充、后面是空槽时，整条的平均误差
        var errors = new double[BarLooks.Length, SideBarSpan + 1];
        var best = (Error: double.MaxValue, Look: 0, Filled: 0);
        for (var look = 0; look < BarLooks.Length; look++)
        {
            var (fill, track, opacity, isRed) = BarLooks[look];
            var fillErrors = new double[SideBarSpan];
            var trackErrors = new double[SideBarSpan];
            for (var i = 0; i < SideBarSpan; i++)
            {
                fillErrors[i] = ColumnError(bar, back, SideBarTip + i, fill, opacity) / SideBarSpan;
                // 空槽本身只有一半不透明
                trackErrors[i] = ColumnError(bar, back, SideBarTip + i, track, opacity * .5) / SideBarSpan;
            }

            var error = trackErrors.Sum();
            for (var filled = 0; filled <= SideBarSpan; filled++)
            {
                if (filled > 0) error += fillErrors[filled - 1] - trackErrors[filled - 1];
                var length = filled + SideBarTip;
                var possible = isRed ? length <= SideBarRedLength : length >= SideBarRedLength;
                errors[look, filled] = possible ? error : double.MaxValue;
                if (possible && error < best.Error) best = (error, look, filled);
            }
        }

        // 要明显比“没有血条”更像，本身误差也不能大
        if (best.Error >= plainError * .5 || best.Error >= 20) return unknown;

        // 误差几乎一样的长度相差超过一成：看不清填到哪里
        var similar = Enumerable.Range(0, SideBarSpan + 1)
            .Where(filled => Enumerable.Range(0, BarLooks.Length).Any(look => errors[look, filled] <= best.Error + 1)).ToArray();
        if (ToRatio(similar[^1]) - ToRatio(similar[0]) > .1) return unknown;
        if (best.Filled > 0) return unknown with { Ratio = ToRatio(best.Filled) };

        // 只看到空槽：没有血色佐证，背景里一道暗纹也可能像，要求更严
        if (best.Error >= 5 || best.Error >= plainError * .25) return unknown;
        var opaque = BarLooks[best.Look].Opacity;
        var colour = ReadPortraitColour(side, slot, back, opaque);
        // 倒下的人头像是纯灰的；头像有颜色就是还剩一丝血
        if (colour < 10) return new PartyMemberHealth(slot + 1, 0, true);
        return opaque >= 1 && colour >= 20 ? unknown with { Ratio = .02 } : unknown;
    }

    /// <summary>填充列数换算成血量比例</summary>
    private static double ToRatio(int filled) =>
        filled == SideBarSpan ? 1 : (filled + SideBarTip) / (double)SideBarLength;

    /// <summary>逐列取几行的平均颜色，从小血条左端开始</summary>
    private static double[][] AverageRows(Mat side, int left, params int[] rows)
    {
        var result = new double[SideBarLength][];
        for (var x = 0; x < SideBarLength; x++)
        {
            result[x] = new double[3];
            foreach (var y in rows)
            {
                var p = side.At<Vec3b>(y, left + x);
                result[x][0] += p.Item0 / (double)rows.Length;
                result[x][1] += p.Item1 / (double)rows.Length;
                result[x][2] += p.Item2 / (double)rows.Length;
            }
        }
        return result;
    }

    /// <summary>这一列的颜色，和把 <paramref name="colour"/> 按不透明度盖在背景上的颜色差多少</summary>
    private static double ColumnError(double[][] bar, double[][] back, int x, double[] colour, double opacity)
    {
        var sum = 0d;
        for (var c = 0; c < 3; c++)
            sum += Math.Abs(bar[x][c] - (opacity * colour[c] + (1 - opacity) * back[x][c]));
        return Math.Min(sum / 3, MaxColumnError);
    }

    /// <summary>
    /// 头像脸部有多少颜色：最大和最小通道之差的中位数，纯灰是 0。头像跟血条一起变淡，先把透过来的背景去掉再量
    /// </summary>
    private static double ReadPortraitColour(Mat side, int slot, double[][] back, double opacity)
    {
        // 头像旁边那几列的背景
        var near = new double[3];
        for (var c = 0; c < 3; c++)
            near[c] = back.Skip(SideBarLength - 10).Average(column => column[c]);

        var values = new List<double>();
        var top = PortraitY[slot] - SideArea.Y;
        for (var y = top; y < top + 40; y++)
        for (var x = 1788 - SideArea.X; x < 1818 - SideArea.X; x++)
        {
            var p = side.At<Vec3b>(y, x);
            var b = (p.Item0 - (1 - opacity) * near[0]) / opacity;
            var g = (p.Item1 - (1 - opacity) * near[1]) / opacity;
            var r = (p.Item2 - (1 - opacity) * near[2]) / opacity;
            values.Add(Math.Max(b, Math.Max(g, r)) - Math.Min(b, Math.Min(g, r)));
        }
        values.Sort();
        return values[values.Count / 2];
    }

    /// <summary>只支持 16:9 的画面</summary>
    private static bool IsSupported(Mat source) => !source.Empty() && source.Width * 9 == source.Height * 16;

    /// <summary>从截图里取一块 1080P 坐标的区域，其他分辨率缩放到 1080P 的大小</summary>
    private static Mat Crop1080P(Mat source, Rect area)
    {
        var scale = source.Width / 1920d;
        using var crop = source.SubMat(new Rect((int)Math.Round(area.X * scale), (int)Math.Round(area.Y * scale),
            (int)Math.Round(area.Width * scale), (int)Math.Round(area.Height * scale)));
        var result = new Mat();
        Cv2.Resize(crop, result, area.Size, 0, 0, InterpolationFlags.Area);
        return result;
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

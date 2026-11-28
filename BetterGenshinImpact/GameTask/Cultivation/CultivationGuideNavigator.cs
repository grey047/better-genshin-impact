using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 提升指南角色页的游戏内操作：打开页面、选中角色、切换页签、滚动列表、截图。
/// 只点击导航用的文字、头像和页签，不点击「前往」、加减号等会改变状态的按钮。
/// </summary>
public sealed class CultivationGuideNavigator
{
    /// <summary>培养计划小图标模板的路径。</summary>
    private const string PlanMarkPath = @"GameTask\Cultivation\Assets\1920x1080\plan_mark.png";

    /// <summary>培养计划小图标的匹配分数下限。</summary>
    private const double PlanMarkThreshold = 0.8;

    /// <summary>每步滚动发送的单格滚轮次数。实测一次事件只移动约 18 像素，不论滚几格，所以要连续发多次。</summary>
    private const int WheelEventsPerStep = 8;

    /// <summary>运行环境。</summary>
    private readonly GameRuntime _runtime;

    /// <summary>取消令牌。</summary>
    private readonly CancellationToken _ct;

    /// <summary>
    /// 创建导航器。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="ct">取消令牌。</param>
    public CultivationGuideNavigator(GameRuntime runtime, CancellationToken ct)
    {
        _runtime = runtime;
        _ct = ct;
    }

    /// <summary>
    /// 截一张 1080P 的 BGR 图，调用方负责释放。
    /// </summary>
    /// <returns>截图。</returns>
    public Mat Capture()
    {
        using var region = _runtime.CaptureToRectArea();
        var bgr = new Mat();
        if (region.SrcMat.Channels() == 4) Cv2.CvtColor(region.SrcMat, bgr, ColorConversionCodes.BGRA2BGR);
        else region.SrcMat.CopyTo(bgr);
        return bgr;
    }

    /// <summary>
    /// 从主界面打开提升指南角色页：冒险之证 → 秘境 → 左侧「提升指南」→ 右下角「提升指南」按钮。
    /// </summary>
    public async Task OpenCharacterPageAsync()
    {
        await new ReturnMainUiTask(_runtime).Start(_ct);
        InputHub.Foreground.SimulateAction(GIActions.OpenAdventurerHandbook);
        await _runtime.Delay(1200, _ct);
        await ClickTextAsync("秘境", CultivationGuideLayout.HandbookTabs);
        await ClickTextAsync("提升指南", CultivationGuideLayout.DomainList);
        await ClickTextAsync("提升指南", CultivationGuideLayout.GuideButton);
        await _runtime.Delay(800, _ct);
    }

    /// <summary>
    /// 选中目标角色：用培养计划小图标找出候选头像，逐个点开读标题；当前屏没有就往下滚头像列表再找。
    /// </summary>
    /// <param name="name">角色名。</param>
    /// <returns>找到且标题显示「培养中」时为 true；不在养成计划里时为 false。</returns>
    public async Task<bool> SelectCharacterAsync(string name)
    {
        using var template = Cv2.ImRead(Global.Absolute(PlanMarkPath), ImreadModes.Color);
        if (template.Empty()) throw new InvalidOperationException("培养计划小图标模板缺失：" + PlanMarkPath);

        Mat? previous = null;
        try
        {
            for (var page = 0; page < 4; page++)
            {
                // 1. 当前屏所有带培养计划小图标的头像，从上到下、从左到右逐个点开
                var frame = Capture();
                foreach (var mark in FindPlanMarks(frame, template))
                {
                    _runtime.GameRegion1080PPosClick(mark.X + CultivationGuideLayout.MarkToCardCenter.X, mark.Y + CultivationGuideLayout.MarkToCardCenter.Y);
                    await _runtime.Delay(900, _ct);
                    var title = ReadTitle();
                    if (title.Contains(name, StringComparison.Ordinal))
                    {
                        frame.Dispose();
                        return title.Contains("培养中", StringComparison.Ordinal);
                    }
                }

                // 2. 头像列表滚不动了就结束
                if (previous != null && IsSameRegion(previous, frame, CultivationGuideLayout.Grid))
                {
                    frame.Dispose();
                    break;
                }

                previous?.Dispose();
                previous = frame;
                await ScrollAsync(CultivationGuideLayout.GridScrollPoint, -1);
            }
        }
        finally
        {
            previous?.Dispose();
        }

        return false;
    }

    /// <summary>
    /// 读标题区域的文字（角色名和「培养中 / 加入培养计划」）。
    /// </summary>
    /// <returns>去空白后的文字。</returns>
    public string ReadTitle()
    {
        using var region = _runtime.CaptureToRectArea();
        var rect = CultivationGuideLayout.Title;
        var matches = region.FindMulti(RecognitionObject.Ocr(rect.X, rect.Y, rect.Width, rect.Height));
        try
        {
            return CultivationSourceParser.Normalize(string.Concat(matches.OrderBy(match => match.X).Select(match => match.Text)));
        }
        finally
        {
            foreach (var match in matches) match.Dispose();
        }
    }

    /// <summary>
    /// 切换页签。
    /// </summary>
    /// <param name="tab">页签。</param>
    public async Task SwitchTabAsync(CultivationTab tab)
    {
        var point = CultivationGuideLayout.TabCenter(tab);
        _runtime.GameRegion1080PPosClick(point.X, point.Y);
        await _runtime.Delay(1000, _ct);
    }

    /// <summary>
    /// 把材料列表滚到顶部。切页签会沿用上一个页签的滚动位置，所以每次读之前都要先滚回去。
    /// </summary>
    public async Task ScrollListToTopAsync()
    {
        for (var step = 0; step < 15; step++)
        {
            using var before = Capture();
            await ScrollAsync(CultivationGuideLayout.ListScrollPoint, 1);
            using var after = Capture();
            if (IsSameRegion(before, after, CultivationGuideLayout.Panel)) return;
        }
    }

    /// <summary>
    /// 材料列表向下滚一步（约 145 像素）。
    /// </summary>
    public Task ScrollListDownAsync() => ScrollAsync(CultivationGuideLayout.ListScrollPoint, -1);

    /// <summary>
    /// 在指定位置连续发送单格滚轮，然后等画面稳定。
    /// </summary>
    /// <param name="point">鼠标位置（1080P）。</param>
    /// <param name="direction">1 向上，-1 向下。</param>
    private async Task ScrollAsync(Point point, int direction)
    {
        _runtime.GameRegion1080PPosMove(point.X, point.Y);
        await _runtime.Delay(150, _ct);
        for (var i = 0; i < WheelEventsPerStep; i++)
        {
            InputHub.Foreground.Mouse.VerticalScroll(direction);
            await _runtime.Delay(60, _ct);
        }

        // 鼠标挪到列表下方的空白处，避免悬停的行变亮影响截图比较
        _runtime.GameRegion1080PPosMove(CultivationGuideLayout.MouseRestPoint.X, CultivationGuideLayout.MouseRestPoint.Y);
        await _runtime.Delay(800, _ct);
    }

    /// <summary>
    /// 在指定区域用 OCR 找到完全相同的文字并点击，最多重试 10 次。
    /// </summary>
    /// <param name="text">要点击的文字。</param>
    /// <param name="area">搜索区域（1080P）。</param>
    /// <exception cref="InvalidOperationException">找不到文字。</exception>
    private async Task ClickTextAsync(string text, Rect area)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            _ct.ThrowIfCancellationRequested();
            using var region = _runtime.CaptureToRectArea();
            var matches = region.FindMulti(RecognitionObject.Ocr(area.X, area.Y, area.Width, area.Height));
            try
            {
                var match = matches.FirstOrDefault(m => m.Text.Replace(" ", "") == text);
                if (match != null)
                {
                    match.Click();
                    await _runtime.Delay(1000, _ct);
                    return;
                }
            }
            finally
            {
                foreach (var match in matches) match.Dispose();
            }

            await _runtime.Delay(400, _ct);
        }

        throw new InvalidOperationException($"提升指南：未找到「{text}」，请检查游戏语言和界面");
    }

    /// <summary>
    /// 在头像格区域找培养计划小图标，返回模板左上角坐标，从上到下、从左到右排序。
    /// </summary>
    /// <param name="frame">1080P BGR 截图。</param>
    /// <param name="template">小图标模板。</param>
    /// <returns>小图标位置。</returns>
    public static List<Point> FindPlanMarks(Mat frame, Mat template)
    {
        var grid = CultivationGuideLayout.Grid;
        using var area = new Mat(frame, grid);
        using var scores = new Mat();
        Cv2.MatchTemplate(area, template, scores, TemplateMatchModes.CCoeffNormed);
        var marks = new List<Point>();
        for (var i = 0; i < 30; i++)
        {
            Cv2.MinMaxLoc(scores, out _, out var max, out _, out var location);
            if (!double.IsFinite(max) || max < PlanMarkThreshold) break;
            marks.Add(new Point(location.X + grid.X, location.Y + grid.Y));
            // 抹掉这个位置附近的分数，继续找下一个
            Cv2.Rectangle(scores, new Rect(location.X - template.Width, location.Y - template.Height, template.Width * 2, template.Height * 2),
                Scalar.All(-1), -1);
        }

        return marks.OrderBy(mark => mark.Y / 60).ThenBy(mark => mark.X).ToList();
    }

    /// <summary>
    /// 两张截图在指定区域是否几乎相同，用于判断滚动是否到头。
    /// </summary>
    /// <param name="a">截图一。</param>
    /// <param name="b">截图二。</param>
    /// <param name="area">比较区域。</param>
    /// <returns>相同时为 true。</returns>
    private static bool IsSameRegion(Mat a, Mat b, Rect area)
    {
        using var left = new Mat(a, area);
        using var right = new Mat(b, area);
        using var diff = new Mat();
        Cv2.Absdiff(left, right, diff);
        var mean = Cv2.Mean(diff);
        return (mean.Val0 + mean.Val1 + mean.Val2) / 3 < 1.5;
    }
}

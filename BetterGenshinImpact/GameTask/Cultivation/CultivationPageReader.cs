using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 读一张提升指南角色页截图：找出材料图标，读材料名、数字条和获取途径。
/// 只做识别，不点击、不滚动；截图必须是 1920×1080 的 BGR 图。
/// </summary>
public sealed class CultivationPageReader
{
    /// <summary>不算小节标题的状态文字。</summary>
    private static readonly string[] StatusWords = ["升级材料不足", "材料不足", "可升级", "已达到目标", "已满级", "升级至", "需要角色突破"];

    /// <summary>OCR 服务。</summary>
    private readonly IOcrService _ocr;

    /// <summary>物品图标识别器；为空时不识别材料名（只用于没有模型的测试）。</summary>
    private readonly IItemIconRecognizer? _icons;

    /// <summary>
    /// 创建读取器。
    /// </summary>
    /// <param name="ocr">OCR 服务。</param>
    /// <param name="icons">物品图标识别器，调用方负责释放。</param>
    public CultivationPageReader(IOcrService ocr, IItemIconRecognizer? icons)
    {
        _ocr = ocr;
        _icons = icons;
    }

    /// <summary>
    /// 读一张截图。
    /// </summary>
    /// <param name="frame">1920×1080 的 BGR 截图。</param>
    /// <param name="tab">当前页签。</param>
    /// <returns>这张截图里的材料行、小节标题和结束标记。</returns>
    public CultivationPageReading Read(Mat frame, CultivationTab tab)
    {
        var reading = new CultivationPageReading();

        // 1. 整个右侧面板做一次 OCR，后面按位置分给各行
        var lines = ReadPanelLines(frame);
        var icons = CultivationRowLocator.FindIcons(frame);
        foreach (var line in lines)
        {
            if (line.Text.Contains("暂无可提升事项", StringComparison.Ordinal)) reading.NothingToImprove = true;
            if (line.Text.Contains("使用率较高的武器参考", StringComparison.Ordinal)) reading.WeaponReferenceY = line.Rect.Y;
        }

        // 2. 小节标题：左边界在天赋名、武器名的位置，且不是状态文字、不落在材料行里
        foreach (var line in lines)
        {
            if (line.Rect.X < CultivationGuideLayout.SectionLeftMin || line.Rect.X > CultivationGuideLayout.SectionLeftMax) continue;
            if (StatusWords.Any(word => line.Text.Contains(word, StringComparison.Ordinal))) continue;
            var centerY = line.Rect.Y + line.Rect.Height / 2;
            if (icons.Any(icon => centerY >= icon.Top - 10 && centerY <= icon.Bottom + 10)) continue;
            reading.Sections.Add(new CultivationSection(line.Rect.Y, line.Text));
        }

        // 3. 每个材料图标：图标识别材料名，数字条读已有/需要，右侧文字读获取途径
        foreach (var icon in icons)
        {
            if (reading.WeaponReferenceY is { } referenceY && icon.Top > referenceY) continue;
            var rowLines = JoinVisualLines(lines
                .Where(line => line.Rect.X >= CultivationGuideLayout.TextLeft && line.Rect.X < CultivationGuideLayout.TextRight)
                .Where(line => line.Rect.Y + line.Rect.Height / 2 >= icon.Top - 14 && line.Rect.Y + line.Rect.Height / 2 <= icon.Bottom + 14));
            var title = rowLines.FirstOrDefault(line => !CultivationSourceParser.IsCostLine(line)) ?? string.Empty;
            var cost = rowLines.Select(CultivationSourceParser.ParseCost).FirstOrDefault(value => value != null);
            var source = CultivationSourceParser.Parse(title, cost);

            var isLeyLine = source.Kind is CultivationSourceKind.LeyLineExp or CultivationSourceKind.LeyLineMora;
            var (material, guess) = RecognizeIcon(frame, icon, !isLeyLine);
            var row = new CultivationNeedRow
            {
                Tab = tab,
                Source = source,
                ListY = icon.Top,
                Material = material,
                MaterialGuess = guess
            };

            // 地脉花行没有数字条，不读
            if (!isLeyLine)
            {
                row.CountText = ReadBadge(frame, icon);
                if (CultivationCountText.TryParse(row.CountText, out var held, out var needed))
                {
                    row.Held = held;
                    row.Needed = needed;
                }
            }

            reading.Rows.Add(row);
        }

        return reading;
    }

    /// <summary>
    /// 判断页签是否已完成：页签左侧图标为绿色对勾。只在明确是绿色时返回 true，拿不准时照常读。
    /// </summary>
    /// <param name="frame">1080P BGR 截图。</param>
    /// <param name="tab">页签。</param>
    /// <returns>已完成时为 true。</returns>
    public static bool IsTabComplete(Mat frame, CultivationTab tab)
    {
        var point = CultivationGuideLayout.TabIcon(tab);
        using var patch = new Mat(frame, new Rect(point.X - 5, point.Y - 5, 11, 11));
        var mean = Cv2.Mean(patch);
        var (b, g, r) = (mean.Val0, mean.Val1, mean.Val2);
        return g > 120 && g > r + 30 && g > b + 30;
    }

    /// <summary>
    /// 把同一视觉行的 OCR 片段按横坐标拼起来。消耗行中间有树脂图标，OCR 会拆成「收获奖励消耗」和「20」两段。
    /// </summary>
    /// <param name="fragments">一行材料里的 OCR 片段。</param>
    /// <returns>从上到下的视觉行文字。</returns>
    private static List<string> JoinVisualLines(IEnumerable<(Rect Rect, string Text)> fragments)
    {
        var lines = new List<List<(Rect Rect, string Text)>>();
        foreach (var fragment in fragments.OrderBy(fragment => fragment.Rect.Y + fragment.Rect.Height / 2))
        {
            var centerY = fragment.Rect.Y + fragment.Rect.Height / 2;
            var line = lines.LastOrDefault();
            if (line != null && Math.Abs(line[0].Rect.Y + line[0].Rect.Height / 2 - centerY) <= 12)
            {
                line.Add(fragment);
            }
            else
            {
                lines.Add([fragment]);
            }
        }

        return lines.Select(line => string.Concat(line.OrderBy(fragment => fragment.Rect.X).Select(fragment => fragment.Text))).ToList();
    }

    /// <summary>
    /// 右侧面板 OCR，坐标换算回整张截图。
    /// </summary>
    /// <param name="frame">截图。</param>
    /// <returns>文字行。</returns>
    private List<(Rect Rect, string Text)> ReadPanelLines(Mat frame)
    {
        using var panel = new Mat(frame, CultivationGuideLayout.Panel);
        var result = _ocr.OcrResult(panel);
        return result.Regions
            .Select(region =>
            {
                var box = region.Rect.BoundingRect();
                return (new Rect(box.X + CultivationGuideLayout.Panel.X, box.Y + CultivationGuideLayout.Panel.Y, box.Width, box.Height),
                    CultivationSourceParser.Normalize(region.Text));
            })
            .Where(line => line.Item2.Length > 0)
            .ToList();
    }

    /// <summary>
    /// 识别材料图标，缩放到 125×125 后交给物品图标模型。
    /// 有数字条的图标先用图标左上角的底色把数字条填掉：离线实测深色数字条会明显拉低分数
    /// （空羽蛾 0.70→0.90，凛风奔狼的怀乡 0.58→0.87）；地脉花图标没有数字条，整块识别。
    /// </summary>
    /// <param name="frame">截图。</param>
    /// <param name="icon">图标矩形。</param>
    /// <param name="hasBadge">图标底部是否有数字条。</param>
    /// <returns>材料名（分数达标时）和候选（分数不够时，含分数）。</returns>
    private (string? Material, string? Guess) RecognizeIcon(Mat frame, Rect icon, bool hasBadge)
    {
        if (_icons == null) return (null, null);
        using var region = new Mat(frame, icon);
        using var crop = region.Clone();
        if (hasBadge)
        {
            var background = crop.At<Vec3b>(10, 4);
            using var badge = new Mat(crop, new Rect(0, crop.Height - CultivationGuideLayout.BadgeHeight, crop.Width, CultivationGuideLayout.BadgeHeight));
            badge.SetTo(new Scalar(background.Item0, background.Item1, background.Item2));
        }

        using var normalized = new Mat();
        Cv2.Resize(crop, normalized, new Size(125, 125), 0, 0, InterpolationFlags.Cubic);
        if (_icons is not ItemRecognizer recognizer)
        {
            return (_icons.Recognize(normalized), null);
        }

        var candidate = recognizer.Match(normalized);
        return candidate.Score >= ItemRecognizer.MatchThreshold
            ? (candidate.Name, null)
            : (null, candidate.Name.Length > 0 ? $"{candidate.Name}({candidate.Score:F2})" : null);
    }

    /// <summary>
    /// 读图标底部数字条。数字是白色和红色，压在深色底条上：取三个通道的最大值，亮的是字；
    /// 反相成白底黑字、加边、放大三倍后用不带检测框的 OCR 读，读不出格式再用带检测框的 OCR 重试一次。
    /// </summary>
    /// <param name="frame">截图。</param>
    /// <param name="icon">图标矩形。</param>
    /// <returns>OCR 原文。</returns>
    private string ReadBadge(Mat frame, Rect icon)
    {
        var rect = new Rect(icon.X + 2, icon.Bottom - CultivationGuideLayout.BadgeHeight, icon.Width - 4, CultivationGuideLayout.BadgeHeight - 1);
        using var crop = new Mat(frame, rect);
        var channels = Cv2.Split(crop);
        try
        {
            using var brightest = new Mat();
            Cv2.Max(channels[0], channels[1], brightest);
            Cv2.Max(brightest, channels[2], brightest);
            using var binary = new Mat();
            Cv2.Threshold(brightest, binary, 150, 255, ThresholdTypes.Binary);
            Cv2.BitwiseNot(binary, binary);
            using var padded = new Mat();
            Cv2.CopyMakeBorder(binary, padded, 8, 8, 12, 12, BorderTypes.Constant, Scalar.White);
            using var enlarged = new Mat();
            Cv2.Resize(padded, enlarged, new Size(padded.Width * 3, padded.Height * 3), 0, 0, InterpolationFlags.Cubic);
            using var bgr = new Mat();
            Cv2.CvtColor(enlarged, bgr, ColorConversionCodes.GRAY2BGR);

            var text = _ocr.OcrWithoutDetector(bgr);
            if (CultivationCountText.TryParse(text, out _, out _)) return text;
            var retry = _ocr.Ocr(bgr);
            return CultivationCountText.TryParse(retry, out _, out _) ? retry : text;
        }
        finally
        {
            foreach (var channel in channels) channel.Dispose();
        }
    }
}

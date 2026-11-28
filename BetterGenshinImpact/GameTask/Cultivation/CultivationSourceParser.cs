using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BetterGenshinImpact.GameTask.AutoBoss;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 把提升指南材料行的获取途径文字分类成 <see cref="CultivationSource"/>。纯文本处理，不访问游戏。
/// </summary>
public static class CultivationSourceParser
{
    /// <summary>「N级以上X掉落」或「N级以上「X」挑战奖励」。</summary>
    private static readonly Regex DropPattern = new(@"^\d+级以上(?<name>.+?)(?<suffix>掉落|挑战奖励)$", RegexOptions.Compiled);

    /// <summary>「精通秘境：X（限时开放）」「炼武秘境：X（周一/周四/周日）」。</summary>
    private static readonly Regex DomainPattern = new(@"^(?:精通|炼武)秘境:?(?<name>[^(]+)(?:\((?<note>[^)]*)\)?)?$", RegexOptions.Compiled);

    /// <summary>「收获奖励消耗20」。</summary>
    private static readonly Regex CostPattern = new(@"^收获奖励消耗(?<cost>\d+)", RegexOptions.Compiled);

    /// <summary>已知的 OCR 错字，键为错字，值为正确写法。</summary>
    private static readonly (string Wrong, string Right)[] KnownTypos =
    [
        ("董染", "菫染"),
        ("堇染", "菫染"),
        ("野代众", "野伏众"),
        ("迪奧娜", "迪奥娜")
    ];

    /// <summary>
    /// 归一化 OCR 文字：去空白，全角括号和冒号转半角，各种间隔点统一为「·」，修正已知错字。
    /// </summary>
    /// <param name="text">OCR 原文。</param>
    /// <returns>归一化后的文字。</returns>
    public static string Normalize(string text)
    {
        var value = Regex.Replace(text, @"\s+", "")
            .Replace('（', '(').Replace('）', ')').Replace('：', ':')
            .Replace('・', '·').Replace('•', '·').Replace('‧', '·').Replace('.', '·');
        foreach (var (wrong, right) in KnownTypos)
        {
            value = value.Replace(wrong, right);
        }

        return value;
    }

    /// <summary>
    /// 从「收获奖励消耗 NN」这一行读出树脂数。
    /// </summary>
    /// <param name="line">OCR 原文。</param>
    /// <returns>树脂数；不是这一行时为空。</returns>
    public static int? ParseCost(string line)
    {
        var match = CostPattern.Match(Normalize(line));
        return match.Success && int.TryParse(match.Groups["cost"].Value, out var cost) ? cost : null;
    }

    /// <summary>
    /// 判断一行 OCR 文字是不是「收获奖励消耗」行。
    /// </summary>
    /// <param name="line">OCR 原文。</param>
    /// <returns>是消耗行时为 true。</returns>
    public static bool IsCostLine(string line) => Normalize(line).StartsWith("收获奖励消耗", StringComparison.Ordinal);

    /// <summary>
    /// 分类一行材料的获取途径。
    /// </summary>
    /// <param name="title">获取途径标题文字（不含消耗行）。</param>
    /// <param name="resinCost">消耗行读出的树脂数，没有时为空。</param>
    /// <param name="bossNames">世界首领名称列表；为空时使用 <see cref="AutoBossData.SupportedBossNames"/>。</param>
    /// <returns>分类结果。</returns>
    public static CultivationSource Parse(string title, int? resinCost = null, IReadOnlyCollection<string>? bossNames = null)
    {
        var text = Normalize(title);
        var source = new CultivationSource { Text = text, ResinCost = resinCost };

        // 1. 固定文字的几类
        if (text.Contains("启示之花", StringComparison.Ordinal))
        {
            source.Kind = CultivationSourceKind.LeyLineExp;
            return source;
        }

        if (text.Contains("藏金之花", StringComparison.Ordinal))
        {
            source.Kind = CultivationSourceKind.LeyLineMora;
            return source;
        }

        if (text.StartsWith("前往采集", StringComparison.Ordinal))
        {
            source.Kind = CultivationSourceKind.Gather;
            return source;
        }

        if (text.Contains("讨伐页签", StringComparison.Ordinal))
        {
            source.Kind = CultivationSourceKind.Gem;
            return source;
        }

        // 2. 秘境：名称 + 括号里的开放日或「限时开放」
        var domain = DomainPattern.Match(text);
        if (domain.Success)
        {
            source.Kind = CultivationSourceKind.Domain;
            source.Target = domain.Groups["name"].Value;
            var note = domain.Groups["note"].Success ? domain.Groups["note"].Value : string.Empty;
            source.LimitedTimeOpen = note.Contains("限时开放", StringComparison.Ordinal);
            source.OpenDays = !source.LimitedTimeOpen && note.Contains('周') ? note : null;
            return source;
        }

        // 3. 掉落与挑战奖励：名字在首领列表里是首领，否则是怪物；挑战奖励是周本
        var drop = DropPattern.Match(text);
        if (drop.Success)
        {
            var name = drop.Groups["name"].Value.Trim('「', '」', '"', '“', '”');
            if (drop.Groups["suffix"].Value == "挑战奖励")
            {
                source.Kind = CultivationSourceKind.Weekly;
                source.Target = name;
                return source;
            }

            var bosses = bossNames ?? AutoBossData.SupportedBossNames;
            source.Target = name;
            source.Kind = bosses.Any(boss => Normalize(boss) == name) ? CultivationSourceKind.Boss : CultivationSourceKind.Enemy;
            return source;
        }

        source.Kind = CultivationSourceKind.Other;
        return source;
    }
}

using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 解析材料图标底部数字条的「已有/需要」文字。
/// </summary>
public static class CultivationCountText
{
    /// <summary>必须同时读到两个数字，中间是斜杠。</summary>
    private static readonly Regex CountPattern = new(@"^(?<held>\d{1,5})/(?<needed>\d{1,5})$", RegexOptions.Compiled);

    /// <summary>
    /// 解析「已有/需要」。常见的 OCR 混淆字符先替换成数字或斜杠；格式不对时返回 false，不猜。
    /// </summary>
    /// <param name="text">OCR 原文，例如「12 / 21」。</param>
    /// <param name="held">已有数量。</param>
    /// <param name="needed">需要数量。</param>
    /// <returns>读到两个数字时为 true。</returns>
    public static bool TryParse(string? text, out int held, out int needed)
    {
        held = 0;
        needed = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = Regex.Replace(text, @"\s+", "")
            .Replace('／', '/').Replace('|', '/').Replace('\\', '/')
            .Replace('O', '0').Replace('o', '0').Replace('D', '0')
            .Replace('l', '1').Replace('I', '1').Replace('i', '1');
        var match = CountPattern.Match(value);
        if (!match.Success)
        {
            return false;
        }

        held = int.Parse(match.Groups["held"].Value);
        needed = int.Parse(match.Groups["needed"].Value);
        // 提升指南只列还缺的材料，需要量必须大于 0
        return needed > 0;
    }
}

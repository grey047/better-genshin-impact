using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 合并之后的一种材料需求：已有只取一次，需要按所有出现的位置加总。
/// </summary>
public sealed class CultivationNeed
{
    /// <summary>材料名；图标识别不到时为空，此时 <see cref="Status"/> 为待确认。</summary>
    public string? Material { get; set; }

    /// <summary>材料名识别不到时最像的候选及分数，只用于人工核对。</summary>
    public string? MaterialGuess { get; set; }

    /// <summary>已有数量（共享的背包数量，各处显示相同）；读不到时为空。</summary>
    public int? Held { get; set; }

    /// <summary>需要数量（各天赋、各页签之和）；读不到时为空。</summary>
    public int? Needed { get; set; }

    /// <summary>缺口 = 需要 − 已有；任一读不到时为空。</summary>
    public int? Deficit => Held is { } held && Needed is { } needed ? needed - held : null;

    /// <summary>获取途径；多处出现时取第一处。</summary>
    public CultivationSource Source { get; set; } = new();

    /// <summary>出现的位置，例如「角色等级」「角色天赋·备忘·绝境生存指南」。</summary>
    public List<string> Places { get; set; } = [];

    /// <summary>
    /// 读取状态：ok 表示读全；need_unknown 表示材料名或数字读不到，不执行也不当成 0；
    /// held_mismatch 表示多处的已有数量不一致（取出现最多的值）。
    /// </summary>
    public string Status { get; set; } = CultivationNeedStatus.Ok;
}

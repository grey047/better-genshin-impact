using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 一张角色页截图的读取结果，坐标都是这张截图里的纵坐标。
/// </summary>
public sealed class CultivationPageReading
{
    /// <summary>完整可见的材料行；<see cref="CultivationNeedRow.ListY"/> 为图标上边界在截图里的纵坐标。</summary>
    public List<CultivationNeedRow> Rows { get; } = [];

    /// <summary>小节标题（天赋名、武器名）及其纵坐标。</summary>
    public List<CultivationSection> Sections { get; } = [];

    /// <summary>「使用率较高的武器参考」标题的纵坐标；它下面不是材料，读到就停。</summary>
    public int? WeaponReferenceY { get; set; }

    /// <summary>页面显示「暂无可提升事项」。</summary>
    public bool NothingToImprove { get; set; }
}

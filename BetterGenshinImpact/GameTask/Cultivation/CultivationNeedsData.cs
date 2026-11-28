using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 养成需求读取的结果。
/// </summary>
public class CultivationNeedsData
{
    /// <summary>目标角色。</summary>
    public string Character { get; set; } = string.Empty;

    /// <summary>整体状态：ok、character_not_in_plan 或 read_failed（见 <see cref="CultivationNeedStatus"/>）。</summary>
    public string Status { get; set; } = CultivationNeedStatus.Ok;

    /// <summary>合并后的需求：每种材料一条。</summary>
    public List<CultivationNeed> Needs { get; set; } = [];

    /// <summary>读到的原始材料行，便于核对合并结果。</summary>
    public List<CultivationNeedRow> Rows { get; set; } = [];

    /// <summary>页签图标显示已完成、因此没有读的页签。</summary>
    public List<CultivationTab> CompletedTabs { get; set; } = [];

    /// <summary>诊断文件目录；没有保存诊断时为空。</summary>
    public string? DiagnosticsPath { get; set; }
}

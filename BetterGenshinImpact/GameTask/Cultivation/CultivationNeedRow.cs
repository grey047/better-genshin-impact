namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 提升指南角色页上读到的一行材料。
/// </summary>
public sealed class CultivationNeedRow
{
    /// <summary>所在页签。</summary>
    public CultivationTab Tab { get; set; }

    /// <summary>所属的小节：天赋页为天赋名，武器页为武器名，角色等级页为空。</summary>
    public string? Section { get; set; }

    /// <summary>图标识别出的材料名；识别不到时为空。</summary>
    public string? Material { get; set; }

    /// <summary>识别分数不够时最像的候选及分数，例如「地脉的新芽(0.64)」，只用于人工核对。</summary>
    public string? MaterialGuess { get; set; }

    /// <summary>已有数量（数字条斜杠左边）；读不到或这一行没有数字条时为空。</summary>
    public int? Held { get; set; }

    /// <summary>需要数量（数字条斜杠右边）；读不到或这一行没有数字条时为空。</summary>
    public int? Needed { get; set; }

    /// <summary>数字条的 OCR 原文，便于排查。</summary>
    public string? CountText { get; set; }

    /// <summary>获取途径。</summary>
    public CultivationSource Source { get; set; } = new();

    /// <summary>这一行在整页列表中的纵坐标（含滚动偏移），用于跨截图去重。</summary>
    public int ListY { get; set; }

    /// <summary>
    /// 这一行是否读完整：材料名和两个数字都读到；地脉花行本来就没有数字，只要求材料名或来源。
    /// </summary>
    public bool IsComplete => Source.Kind is CultivationSourceKind.LeyLineExp or CultivationSourceKind.LeyLineMora
        || (Material != null && Held != null && Needed != null);
}

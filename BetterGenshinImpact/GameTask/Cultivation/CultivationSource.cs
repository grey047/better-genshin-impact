namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 一行材料的获取途径。
/// </summary>
public sealed class CultivationSource
{
    /// <summary>获取途径类型。</summary>
    public CultivationSourceKind Kind { get; set; }

    /// <summary>具体目标：首领名、怪物名、秘境名或周本名；采集、宝石、地脉花为空。</summary>
    public string? Target { get; set; }

    /// <summary>获取途径文字里写明的开放日，例如「周一/周四/周日」；没有写时为空。</summary>
    public string? OpenDays { get; set; }

    /// <summary>获取途径文字是否带「限时开放」；带时今天可以刷。</summary>
    public bool LimitedTimeOpen { get; set; }

    /// <summary>「收获奖励消耗」后的树脂数；没有这一行时为空。</summary>
    public int? ResinCost { get; set; }

    /// <summary>归一化之后的获取途径原文，写进结果便于排查。</summary>
    public string Text { get; set; } = string.Empty;
}

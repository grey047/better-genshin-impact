namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 提升指南角色页上读取的页签。圣遗物页签第一版不读。
/// </summary>
public enum CultivationTab
{
    /// <summary>角色等级（含突破材料、经验书、摩拉）。</summary>
    Level,

    /// <summary>武器（强化当前武器）。</summary>
    Weapon,

    /// <summary>角色天赋（所有推荐提升的天赋）。</summary>
    Talent
}

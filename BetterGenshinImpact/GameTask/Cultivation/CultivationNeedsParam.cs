namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 养成需求读取的参数。
/// </summary>
public class CultivationNeedsParam
{
    /// <summary>目标角色名，必须在游戏内提升指南的养成计划里（培养中）。</summary>
    public string CharacterName { get; set; } = string.Empty;

    /// <summary>是否保存每张截图和结果到 log\cultivation，便于和游戏画面核对。默认开启。</summary>
    public bool SaveDiagnostics { get; set; } = true;
}

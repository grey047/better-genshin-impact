namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 需求读取的状态码，写进结果和快照。
/// </summary>
public static class CultivationNeedStatus
{
    /// <summary>读取完整。</summary>
    public const string Ok = "ok";

    /// <summary>材料名或数字读不到：不执行，也不当成 0。</summary>
    public const string NeedUnknown = "need_unknown";

    /// <summary>同一种材料在多处显示的已有数量不一致。</summary>
    public const string HeldMismatch = "held_mismatch";

    /// <summary>目标角色不在提升指南的养成计划里。</summary>
    public const string CharacterNotInPlan = "character_not_in_plan";

    /// <summary>读取过程失败（界面没打开、识别异常等）。</summary>
    public const string ReadFailed = "read_failed";
}

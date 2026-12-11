using System;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 检查点上"会怎么做"的动作种类
/// </summary>
public enum EngagementAction
{
    /// <summary>有进展，照原来的出招顺序继续</summary>
    Continue,

    /// <summary>画面里没有任何敌人迹象，交给战斗结束检测</summary>
    NoEnemy,

    /// <summary>没有进展，按方位角转向</summary>
    Turn,

    /// <summary>没有进展，怪已在正前方，有限地往前接近</summary>
    Approach,

    /// <summary>没有进展，也没有方向，有限次扫视</summary>
    Scan,

    /// <summary>怪在高处或头顶，打不到，放弃这只</summary>
    AbandonElevated,
}

/// <summary>
/// 检查点上的决定
/// </summary>
/// <param name="Action">动作</param>
/// <param name="Bearing">转向或接近的方位角（度），没有时为 null</param>
/// <param name="Reason">原因（中文，写进日志和诊断记录）</param>
public sealed record EngagementDecisionResult(EngagementAction Action, double? Bearing, string Reason);

/// <summary>
/// 根据接敌判断的结果决定检查点上"会怎么做"。纯函数，不动键鼠。
/// 步骤 2 只把结果写进日志和诊断记录；步骤 3 由找怪逻辑执行（见 Docs/design/auto-fight-engagement.md 第 5 节）。
/// </summary>
public static class EngagementDecision
{
    /// <summary>普通怪：第一次命中之后，超过这么多秒没有命中就算没有进展</summary>
    public const double NoHitSeconds = 6;

    /// <summary>普通怪：开场（还没有命中）允许的接近时间</summary>
    public const double OpeningSeconds = 8;

    /// <summary>首领：首领血条中位数超过这么多秒没有下降就算停滞</summary>
    public const double BossStallSeconds = 6;

    /// <summary>方位角绝对值不超过此值算"在正前方"，可以接近</summary>
    public const double FrontDegrees = 15;

    /// <summary>
    /// 做出决定
    /// </summary>
    /// <param name="state">接敌判断的结果</param>
    public static EngagementDecisionResult Decide(EngagementState state)
    {
        // 1. 在高处：打不到，放弃（步骤 3 会先短暂试打几秒再放弃）
        if (state.Elevated)
        {
            return new(EngagementAction.AbandonElevated, state.Bearing, "箭头都在环顶部，怪在高处");
        }

        // 2. 没有任何敌人迹象
        if (!state.EnemySignal && !state.BossFight)
        {
            return new(EngagementAction.NoEnemy, null, "画面里没有敌人迹象");
        }

        // 3. 有进展就继续：首领看首领血条，普通怪看命中；开场单独限时
        var limit = state.BossFight ? BossStallSeconds : state.HasHit ? NoHitSeconds : OpeningSeconds;
        var idle = state.SecondsWithoutProgress ?? 0;
        if (idle < limit)
        {
            return new(EngagementAction.Continue, state.Bearing, $"{idle:F1} 秒内有进展");
        }

        var what = state.BossFight ? "首领血条" : state.HasHit ? "命中" : "命中（开场）";
        var prefix = $"已 {idle:F1} 秒没有{what}";

        // 4. 没有进展：按方向来源决定转向、接近或扫视
        return state.Source switch
        {
            EngagementDirectionSource.None => new(EngagementAction.Scan, null, $"{prefix}，也没有方向"),
            EngagementDirectionSource.Indicator or EngagementDirectionSource.HealthBarBehind
                => new(EngagementAction.Turn, state.Bearing, $"{prefix}，按{SourceName(state.Source)}转向 {state.Bearing:F0}°"),
            _ when Math.Abs(state.Bearing ?? 0) <= FrontDegrees
                => new(EngagementAction.Approach, state.Bearing, $"{prefix}，{SourceName(state.Source)}在正前方，往前接近"),
            _ => new(EngagementAction.Turn, state.Bearing, $"{prefix}，按{SourceName(state.Source)}转向 {state.Bearing:F0}°"),
        };
    }

    /// <summary>方向来源的中文名</summary>
    public static string SourceName(EngagementDirectionSource source) => source switch
    {
        EngagementDirectionSource.HealthBar => "血条",
        EngagementDirectionSource.HealthBarBehind => "背后的血条",
        EngagementDirectionSource.Indicator => "指示标",
        EngagementDirectionSource.DamageCluster => "伤害数字位置",
        EngagementDirectionSource.EnemyBody => "怪物模型看到的怪",
        _ => "无",
    };
}

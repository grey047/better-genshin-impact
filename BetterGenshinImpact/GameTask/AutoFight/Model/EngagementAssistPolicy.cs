using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 接敌辅助的规则（纯函数，不动键鼠）：命令前要不要判断、判断后做什么。
/// 规则来自步骤 2 的实机数据和用户 2026-11-28 的决定，见 Docs/design/auto-fight-engagement.md 步骤 3：
/// <list type="number">
/// <item>每次放技能、普攻、重击、大招前都判断，其余命令至少每秒判断一次；策略按住按键的连段中间不判断；</item>
/// <item>命中过以后，连续几秒既没有敌人也没有伤害数字，就提前做一次结束检测（怪打完了不必打完整个循环）；</item>
/// <item>目标（画面里现在看得见的最近普通血条）够不着，就转向它冲刺过去；</item>
/// <item>一阵子没有血条、只看得到指示标时，按指示标的平均方向冲刺（2026-11-29 加，代替原地转圈）；</item>
/// <item>冲刺只由用户选定的角色、在它已经上场后做（2026-11-29 用户决定）。</item>
/// </list>
/// </summary>
public sealed class EngagementAssistPolicy
{
    /// <summary>参数</summary>
    public EngagementAssistOptions Options { get; }

    public EngagementAssistPolicy(EngagementAssistOptions? options = null)
    {
        Options = options ?? new EngagementAssistOptions();
    }

    /// <summary>
    /// 这条命令前要不要判断
    /// </summary>
    /// <param name="attackLike">是否为技能、普攻、重击、大招、approach 这类需要够得着的命令</param>
    /// <param name="inputsHeld">策略是否正按着按键或鼠标（keydown 之后、keyup 之前），这时插入动作会打断连段</param>
    /// <param name="now">当前时间（秒）</param>
    /// <param name="lastEvaluation">上次判断的时间，没有时为 null</param>
    public bool ShouldEvaluate(bool attackLike, bool inputsHeld, double now, double? lastEvaluation)
    {
        if (inputsHeld)
        {
            return false;
        }

        return attackLike || lastEvaluation is not { } last || now - last >= Options.EvaluateInterval;
    }

    /// <summary>
    /// 按最新的接敌判断决定做什么
    /// </summary>
    /// <param name="state">监视器最近一帧的判断，没有时为 null</param>
    /// <param name="context">本场情况</param>
    public EngagementAssistDecision Decide(EngagementState? state, EngagementAssistContext context)
    {
        if (state == null)
        {
            return new(EngagementAssistAction.None, "还没有识别结果");
        }

        var now = context.Now;
        if (now - state.Time > Options.MaxStateAge)
        {
            return new(EngagementAssistAction.None, "识别结果过期");
        }

        // 1. 提前结束：命中过、而且已经安静了一段时间，离上次结束检测也够久
        if (!context.Forced && state.HasHit && state.QuietSeconds is { } quiet && quiet >= Options.QuietSeconds
            && (context.SecondsSinceFinishCheck is not { } since || since >= context.FinishCheckCooldown))
        {
            return new(EngagementAssistAction.CheckFinish, $"命中过以后连续 {quiet:F1} 秒没有敌人和伤害数字");
        }

        // 2. 冲刺接近：只有选定的冲刺角色、并且已经在场上时才冲（2026-11-29 用户决定）
        if (!context.SprintAllowed)
        {
            return new(EngagementAssistAction.None, "这个角色不冲刺");
        }

        if (state.Elevated)
        {
            return new(EngagementAssistAction.None, "怪在高处");
        }

        var budget = state.BossFight ? Options.BossSprintBudgetSeconds : Options.FightSprintBudgetSeconds;
        var remaining = budget - context.SprintUsedSeconds;
        if (remaining <= 0.2)
        {
            return new(EngagementAssistAction.None, "本场冲刺时间已用完");
        }

        // 2.1 画面里现在看得见的血条：够不着、能定方向，就冲过去
        var target = state.Target;
        if (target != null && now - target.SeenTime <= Options.FreshTargetSeconds)
        {
            if (target.InReach)
            {
                return new(EngagementAssistAction.None, "目标够得着");
            }

            if (target.WorldBearing is not { } world)
            {
                return new(EngagementAssistAction.None, "读不出镜头朝向");
            }

            var outOfReach = state.OutOfReachSeconds ?? 0;
            if (!context.Forced && outOfReach < Options.OutOfReachTriggerSeconds)
            {
                return new(EngagementAssistAction.None, "够不着的时间还短");
            }

            if (IsUnreachable(world, context))
            {
                return new(EngagementAssistAction.None, "这个方位刚判定走不过去");
            }

            var kind = target.Elite ? "大怪" : "小怪";
            var reason = context.Forced
                ? $"approach 指令：{kind}血条长 {target.Length}，够不着"
                : $"{kind}血条长 {target.Length}，已连续 {outOfReach:F1} 秒够不着";
            return new(EngagementAssistAction.Sprint, reason, target, Math.Min(Options.SprintMaxSeconds, remaining), world);
        }

        // 2.2 画面里一阵子没有血条，只看得到指示标（怪在画面外或太远）：按指示标的平均方向冲，不原地转圈
        var noBarSeconds = target == null ? double.MaxValue : now - target.SeenTime;
        if (state.Source == EngagementDirectionSource.Indicator && state.IndicatorWorldBearing is { } indicatorWorld
                                                                 && noBarSeconds >= Options.IndicatorNoBarSeconds)
        {
            if (IsUnreachable(indicatorWorld, context))
            {
                return new(EngagementAssistAction.None, "指示标方向刚判定走不过去");
            }

            return new(EngagementAssistAction.Sprint, $"画面里没有血条，按指示标方向 {indicatorWorld:F0}°", null,
                Math.Min(Options.IndicatorSprintMaxSeconds, remaining), indicatorWorld);
        }

        return new(EngagementAssistAction.None, target == null ? "没有目标" : "目标不是刚看到的");
    }

    /// <summary>这个世界方位是否在冷却时间内判定过"走不过去"</summary>
    /// <param name="world">世界方位（度）</param>
    /// <param name="context">本场情况</param>
    private bool IsUnreachable(double world, EngagementAssistContext context) =>
        context.Unreachable.Any(u => context.Now - u.Time <= Options.UnreachableCooldownSeconds
                                     && Math.Abs(EngagementTracker.Wrap180(u.WorldBearing - world)) <= Options.UnreachableBearingWindow);

    /// <summary>
    /// 解析"冲刺接近的角色"：逗号、分号、顿号或空白分隔，忽略空项
    /// </summary>
    /// <param name="text">配置文本，例如"薇斯纳,钟离"</param>
    public static IReadOnlySet<string> ParseSprintAvatars(string? text) =>
        (text ?? "").Split([',', '，', ';', '；', '、', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.Ordinal);
}

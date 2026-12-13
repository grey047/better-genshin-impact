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
/// <item>目标（画面里现在看得见的最近普通血条）够不着，就转向它冲刺过去；开打前第一次判断不要求"够不着"持续一段时间，先贴到怪身边；</item>
/// <item>只看得到指示标、没有血条时，只转不走：箭头在左、右、下方由持续索敌跟着箭头转（见 <see cref="EngagementAssist.Seek"/>），
///       箭头都在环顶部是怪在高处，不转也不走。没有遮挡时面前的怪一定看得到血条，箭头指的是看不到的怪；
///       之前把环顶部当成正前方，朝它走过去，把人带离了战场（2026-11-29 22:46 那场，用户纠正"上面就是上面，怪在高处"）；</item>
/// <item>找怪（<see cref="DecideSearch"/>）：游戏说还在战斗（结束检测判没结束），画面里却一直没有敌人迹象和伤害数字，
///       就先原地转向盯住的怪（一次一只、小地图的绝对方位），再原地转一圈，都不跑；不等"打不到"的计时（2026-12-08 至冬第 7 场：游戏 6 次说还在战斗，没人去找）；</item>
/// <item>连续一段时间没有进展、画面里也没有可冲的血条：先按上一条找完，还找不到才放弃本场（首领战除外）；刚找到怪的一段时间内不放弃；
///       只看得到顶部的箭头（怪在高处）时不找，直接放弃。放弃以后由战后拾取接着看，又看到敌人就回到这个战斗点再打一轮；</item>
/// <item>只在动作之间判断（执行器只在动作的第一条命令前调用），一个动作里的连段中间不插冲刺和找怪；</item>
/// <item>策略里的 stick 指令：朝怪的方向走近，不冲刺（<see cref="DecideStick"/>）；</item>
/// <item>冲刺只由用户选定的角色、在它已经上场后做（2026-11-29 用户决定）；</item>
/// <item>结束检测判"已结束"、画面里却还有普通血条：不收工，走过去接着打，30 秒、4 次为限（<see cref="DecideEndVeto"/>）。
///       怪物模型看到的怪不拦：模型框分不出远近，看到远处的怪就不收手（用户 2026-12-08 的顾虑）。</item>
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

        // 0. 找怪：游戏说还在战斗，而且说这话时画面里已经有一阵没有敌人迹象和伤害数字了（还没见过怪时从开打算起）
        var quiet = state.QuietSeconds ?? state.Time;
        if (!context.Forced && !state.BossFight && context.SearchStage < 2 && quiet >= Options.QuietSeconds
            && context.GameVerdict is { Ended: false } verdict && verdict.Time >= now - quiet)
        {
            return DecideSearch(state, context, $"游戏还在战斗，画面里 {quiet:F1} 秒没有怪");
        }

        // 1. 提前结束：命中过、而且已经安静了一段时间，离上次结束检测也够久（判没结束时调用方接着按第 0 条找怪）
        //    本场由战斗状态判断决定什么时候按 L 时不做（EarlyFinishCheck 为 false），结束检测只留一个
        if (context.EarlyFinishCheck && !context.Forced && state.HasHit && state.QuietSeconds is { } quietAfterHit && quietAfterHit >= Options.QuietSeconds
            && (context.SecondsSinceFinishCheck is not { } since || since >= context.FinishCheckCooldown))
        {
            return new(EngagementAssistAction.CheckFinish, $"命中过以后连续 {quietAfterHit:F1} 秒没有敌人和伤害数字");
        }

        // 1.5 打不到：连续一段时间没有进展（还没看到过敌人时从开打算起），最近几秒画面里也没有普通血条，就放弃本场。
        //     原来还要等"指示标方向都走过去试过"，2026-11-29 删掉了朝指示标走的规则，这个条件一起去掉
        if (!context.Forced && !state.BossFight)
        {
            var stalled = state.SecondsWithoutProgress ?? state.Time;
            var barRecentlySeen = state.Target is { } seenTarget && now - seenTarget.SeenTime < Options.GiveUpNoBarSeconds;
            // 刚找到怪：先让持续索敌转过去打，宽限期内不收工（原来转一圈刚看到箭头，下一次判断就收工了，须弥丘丘人营地第 2 场）
            var justFound = context.SearchFoundTime is { } found && now - found < Options.SearchFoundGraceSeconds;
            if (stalled >= Options.GiveUpSeconds && !barRecentlySeen && !justFound)
            {
                // 放弃前先找怪（朝最后看到怪的方向去、原地转一圈）；只看得到顶部的箭头时怪在高处，找也打不到，直接放弃
                if (context.SearchStage < 2 && !state.Elevated)
                {
                    return DecideSearch(state, context, $"连续 {stalled:F0} 秒没有新的命中");
                }

                return new(EngagementAssistAction.GiveUp, state.HasHit
                    ? $"连续 {stalled:F0} 秒没有新的命中，画面里也没有可冲的血条"
                    : $"开打 {stalled:F0} 秒还没有打中过，画面里也没有可冲的血条");
            }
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

            // 开打前（本场第一次判断）不等"够不着"持续，直接冲过去贴着怪打
            var outOfReach = state.OutOfReachSeconds ?? 0;
            if (!context.Forced && !context.Opening && outOfReach < Options.OutOfReachTriggerSeconds)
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
                : context.Opening
                    ? $"开打前{kind}血条长 {target.Length}，够不着，先贴过去"
                    : $"{kind}血条长 {target.Length}，已连续 {outOfReach:F1} 秒够不着";
            return new(EngagementAssistAction.Sprint, reason, target, Math.Min(Options.SprintMaxSeconds, remaining), world);
        }

        // 2.2 只看得到指示标：左、右、下方的由持续索敌跟着箭头转，看到血条再按 2.1；都在顶部是怪在高处，不转也不走
        if (state.Source == EngagementDirectionSource.Indicator)
        {
            return new(EngagementAssistAction.None, state.Elevated ? "箭头在顶部，怪在高处" : "只看得到箭头，由持续索敌转过去");
        }

        // 2.3 只有怪物模型看到怪：分不出远近，不冲，由持续索敌转过去
        if (state.Source == EngagementDirectionSource.EnemyBody)
        {
            return new(EngagementAssistAction.None, "只有怪物模型看到怪，由持续索敌转过去");
        }

        return new(EngagementAssistAction.None, target == null ? "没有目标" : "目标不是刚看到的");
    }

    /// <summary>
    /// 找怪的下一步：还没找过、最近 <see cref="EngagementAssistOptions.SearchMemorySeconds"/> 秒内看到过怪，
    /// 就原地转向找（<see cref="EngagementAssistAction.Search"/>：先转向盯住的怪，一只接一只，敌人表里没有可盯的怪时转向最后看到怪的方向）；
    /// 否则原地转一圈（<see cref="EngagementAssistAction.LookAround"/>）。都不跑，所以不再看"这个方向刚判定走不过去"
    /// </summary>
    /// <param name="state">监视器最近一帧的判断</param>
    /// <param name="context">本场情况</param>
    /// <param name="why">为什么要找，写日志用</param>
    private EngagementAssistDecision DecideSearch(EngagementState state, EngagementAssistContext context, string why)
    {
        if (context.SearchStage == 0 && state.LastSighting is { } seen && context.Now - seen.Time <= Options.SearchMemorySeconds)
        {
            return new(EngagementAssistAction.Search,
                $"{why}，原地转向找（{context.Now - seen.Time:F0} 秒前在 {seen.WorldBearing:F0}° 看到过{SourceName(seen.Source)}）",
                null, Options.SearchMaxSeconds, seen.WorldBearing);
        }

        return new(EngagementAssistAction.LookAround, $"{why}，原地转一圈找");
    }

    /// <summary>方向来源的中文名，写日志用</summary>
    /// <param name="source">方向来源</param>
    private static string SourceName(EngagementDirectionSource source) => source switch
    {
        EngagementDirectionSource.HealthBar or EngagementDirectionSource.HealthBarBehind => "血条",
        EngagementDirectionSource.Indicator => "箭头",
        EngagementDirectionSource.EnemyBody => "怪物模型",
        EngagementDirectionSource.DamageCluster => "伤害数字",
        _ => "其他",
    };

    /// <summary>
    /// 贴身（策略里的 stick 指令）：往哪边走近，或者不走。只走不冲，不占冲刺时间（2026-12-08 用户要求：技能都放完以后钟离尽量往怪物或血条方向走）：
    /// <list type="number">
    /// <item>画面里现在看得见血条：已经到停止长度（贴着了）就不走，否则朝它走；</item>
    /// <item>只看得到左、右、下方的箭头，或只有怪物模型看到怪：朝它走（镜头在快速转动的帧方位不可信，这次不走）；</item>
    /// <item>都看不到，但 <see cref="EngagementAssistOptions.StickMemorySeconds"/> 秒内看到过血条：朝它最后的方向走
    ///       （至冬第 7 场横梁挡住了远处怪的血条，钟离在木架子底下站了 9 秒）；</item>
    /// <item>怪在高处（箭头都在环顶部）、这个方向刚判定走不过去、不知道怪在哪：不走。</item>
    /// </list>
    /// </summary>
    /// <param name="state">监视器最近一帧的判断，没有时为 null</param>
    /// <param name="now">当前时间（秒，监视器时钟）</param>
    /// <param name="unreachable">本场记下的"走不过去"的方位</param>
    /// <param name="tracker">接敌判断的参数（停止长度）</param>
    /// <param name="maxSeconds">stick 指令给的最长走多久（秒）</param>
    public EngagementAssistDecision DecideStick(EngagementState? state, double now, IReadOnlyList<EngagementUnreachableMark> unreachable,
        EngagementTrackerOptions tracker, double maxSeconds)
    {
        if (state == null || now - state.Time > Options.MaxStateAge)
        {
            return new(EngagementAssistAction.None, "没有新鲜的识别结果");
        }

        if (state.Elevated)
        {
            return new(EngagementAssistAction.None, "怪在高处");
        }

        var context = new EngagementAssistContext(now, true, 0, null, 0, unreachable);

        // 1. 看得见血条：贴着了就不走，否则朝它走
        var target = state.Target;
        if (target != null && now - target.SeenTime <= Options.FreshTargetSeconds)
        {
            var stop = target.Elite ? tracker.EliteStopLength : tracker.NormalStopLength;
            if (target.Length >= stop)
            {
                return new(EngagementAssistAction.None, $"血条长 {target.Length}，已经贴着");
            }

            if (target.WorldBearing is not { } world)
            {
                return new(EngagementAssistAction.None, "读不出镜头朝向");
            }

            return IsUnreachable(world, context)
                ? new(EngagementAssistAction.None, "这个方位刚判定走不过去")
                : new(EngagementAssistAction.Walk, $"看得见{(target.Elite ? "大怪" : "小怪")}血条（长 {target.Length}），走近", target, maxSeconds, world);
        }

        // 2. 只看得到箭头，或只有怪物模型看到怪：朝它走
        if (state.Source is EngagementDirectionSource.Indicator or EngagementDirectionSource.EnemyBody)
        {
            if (state.Rotating || state.WorldBearing is not { } world)
            {
                return new(EngagementAssistAction.None, "镜头在转或读不出朝向");
            }

            var what = state.Source == EngagementDirectionSource.Indicator ? "只看得到箭头" : "只有怪物模型看到怪";
            return IsUnreachable(world, context)
                ? new(EngagementAssistAction.None, "这个方位刚判定走不过去")
                : new(EngagementAssistAction.Walk, $"{what}，朝它走", null, maxSeconds, world);
        }

        // 3. 最近看到过血条：朝它最后的方向走
        if (target is { WorldBearing: { } last } && now - target.SeenTime <= Options.StickMemorySeconds)
        {
            return IsUnreachable(last, context)
                ? new(EngagementAssistAction.None, "这个方位刚判定走不过去")
                : new(EngagementAssistAction.Walk, $"{now - target.SeenTime:F0} 秒前看到过血条，朝那边走", null, maxSeconds, last);
        }

        return new(EngagementAssistAction.None, "不知道怪在哪");
    }

    /// <summary>
    /// 战斗结束检测判"已结束"时，画面里还看得到普通血条要不要拦下（不收工、走过去接着打）。
    /// 按 L 能打开编队只说明游戏没在战斗中，怪还没发现角色时也能打开（2026-11-29 18:12 两场：怪就在眼前、头顶问号，判了结束；
    /// 其中一场认到过一个伤害数字算作"打中过"，原来只在没打中过时才管的规则没起作用）。所以不管本场有没有打中过都拦；
    /// 同一场从第一次拦下起 <see cref="EngagementAssistOptions.EndVetoWindowSeconds"/> 秒、最多
    /// <see cref="EngagementAssistOptions.EndVetoMaxCount"/> 次，还打不死就当作打不到、照常结束。
    /// 首领血条不在目标里（目标只取画面下部的普通血条），不受这条规则影响
    /// </summary>
    /// <param name="state">监视器最近一帧的判断，没有时为 null</param>
    /// <param name="now">当前时间（秒，监视器时钟）</param>
    /// <param name="vetoes">本场已经拦下的次数</param>
    /// <param name="firstVeto">本场第一次拦下的时间（监视器时钟），没有时为 null</param>
    public EngagementEndVeto DecideEndVeto(EngagementState? state, double now, int vetoes, double? firstVeto)
    {
        if (state?.Target is not { } bar || now - bar.SeenTime > Options.EndVetoBarSeconds)
        {
            return new(false, null);
        }

        if (vetoes >= Options.EndVetoMaxCount)
        {
            return new(false, $"画面里还有血条，但已经拦下 {vetoes} 次还没打完，当作打不到");
        }

        if (firstVeto is { } first && now - first >= Options.EndVetoWindowSeconds)
        {
            return new(false, $"画面里还有血条，但第一次拦下以后 {now - first:F0} 秒还没打完，当作打不到");
        }

        return new(true, $"{now - bar.SeenTime:F1} 秒前画面里还有{(bar.Elite ? "大怪" : "小怪")}血条（长 {bar.Length}），怪多半还没进战");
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

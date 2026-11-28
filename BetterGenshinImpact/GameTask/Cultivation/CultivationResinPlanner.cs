using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 把读到的需求换成体力计划各阶段要做的事：首领打谁、还要打几次，秘境刷哪些材料。纯计算，不访问游戏。
/// </summary>
public static class CultivationResinPlanner
{
    /// <summary>首领每次领奖按掉 3 个首领材料估算（2026-11-26 用户：4 个太少见）。</summary>
    public const int BossDropsPerRun = 3;

    /// <summary>服务器每天 4 点刷新，4 点前算前一天。</summary>
    private const int ServerDayStartHour = 4;

    /// <summary>星期写法，对应 <see cref="DayOfWeek"/> 的顺序。</summary>
    private static readonly string[] WeekdayNames = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    /// <summary>
    /// 找出今天要打的首领：第一个有缺口的首领材料。
    /// </summary>
    /// <param name="needs">合并后的需求。</param>
    /// <returns>首领名和首领材料缺口；没有缺口时为空。</returns>
    public static (string Boss, string Material, int Deficit)? FindBoss(IEnumerable<CultivationNeed> needs)
    {
        var need = needs.FirstOrDefault(item => item.Source.Kind == CultivationSourceKind.Boss
                                                && item.Source.Target != null && item.Material != null && item.Deficit > 0);
        return need == null ? null : (need.Source.Target!, need.Material!, need.Deficit!.Value);
    }

    /// <summary>
    /// 缺口换算成首领领奖次数：缺口 ÷ 每次 3 个，向上取整。
    /// </summary>
    /// <param name="deficit">首领材料缺口。</param>
    /// <returns>次数；缺口不大于 0 时为 0。</returns>
    public static int BossRunsFor(int deficit) => deficit <= 0 ? 0 : (deficit + BossDropsPerRun - 1) / BossDropsPerRun;

    /// <summary>
    /// 秘境材料目标：有缺口、读得全、今天开放的秘境材料，武器（炼武）在前、天赋（精通）在后。
    /// 目标库存 = 需要量（提升指南写的就是这一品级的需要量）。
    /// </summary>
    /// <param name="needs">合并后的需求。</param>
    /// <param name="serverNow">服务器当前时间。</param>
    /// <returns>按顺序排列的 (材料, 目标库存)。</returns>
    public static List<(string Material, int Target)> DomainTargets(IEnumerable<CultivationNeed> needs, DateTimeOffset serverNow)
    {
        var day = ServerDay(serverNow);
        return needs
            .Where(need => need.Source.Kind == CultivationSourceKind.Domain && need.Material != null
                           && need.Status != CultivationNeedStatus.NeedUnknown && need.Deficit > 0)
            .Where(need => IsOpen(need.Source, day))
            .OrderBy(need => need.Source.Text.StartsWith("炼武", StringComparison.Ordinal) ? 0 : 1)
            .Select(need => (need.Material!, need.Needed!.Value))
            .ToList();
    }

    /// <summary>
    /// 秘境今天是否开放：「限时开放」算开放；写了开放日的按开放日；周日全开；没写开放日的交给秘境任务判断（视为开放）。
    /// </summary>
    /// <param name="source">获取途径。</param>
    /// <param name="day">服务器日期对应的星期。</param>
    /// <returns>开放时为 true。</returns>
    public static bool IsOpen(CultivationSource source, DayOfWeek day)
    {
        if (source.LimitedTimeOpen || day == DayOfWeek.Sunday) return true;
        if (string.IsNullOrEmpty(source.OpenDays)) return true;
        return source.OpenDays.Contains(WeekdayNames[(int)day], StringComparison.Ordinal);
    }

    /// <summary>
    /// 服务器日期对应的星期：每天 4 点刷新，4 点前算前一天。
    /// </summary>
    /// <param name="serverNow">服务器当前时间。</param>
    /// <returns>星期。</returns>
    public static DayOfWeek ServerDay(DateTimeOffset serverNow) => serverNow.AddHours(-ServerDayStartHour).DayOfWeek;

    /// <summary>
    /// 服务器日期（4 点刷新），用于需求快照只在当天有效。
    /// </summary>
    /// <param name="serverNow">服务器当前时间。</param>
    /// <returns>yyyy-MM-dd。</returns>
    public static string ServerDate(DateTimeOffset serverNow) => serverNow.AddHours(-ServerDayStartHour).ToString("yyyy-MM-dd");
}

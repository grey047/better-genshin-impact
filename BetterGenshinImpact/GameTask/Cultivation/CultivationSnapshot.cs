using System;
using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.Cultivation;

/// <summary>
/// 当天的需求快照：体力计划养成模式每次读完需求后写入，按账户和角色保存。
/// 只在当天（服务器日期）有效，是当天读数的缓存，不是累计进度；之后的养成路线需求门和回执读它。
/// </summary>
public sealed class CultivationSnapshot
{
    /// <summary>角色名。</summary>
    public string Character { get; set; } = string.Empty;

    /// <summary>服务器日期（4 点刷新），yyyy-MM-dd。</summary>
    public string ServerDate { get; set; } = string.Empty;

    /// <summary>读取时间（本地时间）。</summary>
    public DateTimeOffset ReadAt { get; set; }

    /// <summary>状态：ok、character_not_in_plan 或 read_failed。</summary>
    public string Status { get; set; } = CultivationNeedStatus.Ok;

    /// <summary>合并后的需求。</summary>
    public List<CultivationNeed> Needs { get; set; } = [];
}

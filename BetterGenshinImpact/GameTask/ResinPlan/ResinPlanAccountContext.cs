using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.ResinPlan;

/// <summary>
/// 体力计划在任务计划里运行时拿到的运行账户信息。由 Pulonia 执行器在运行前填入，不参与参数序列化；
/// 从独立任务页直接运行时为空，此时首领不按账户累计、也不写需求快照。
/// </summary>
internal sealed class ResinPlanAccountContext
{
    /// <summary>运行账户 ID。</summary>
    public required string AccountId { get; init; }

    /// <summary>该账户的养成数据目录（accounts\&lt;账户ID&gt;\cultivation），存需求快照和首领追加次数。</summary>
    public required string CultivationDirectory { get; init; }

    /// <summary>读取首领累计成功领奖次数，参数为清空标记。与独立首领节点用同一套按账户的计数。</summary>
    public required Func<string, CancellationToken, Task<int>> GetBossRewardCount { get; init; }

    /// <summary>首领每成功领奖一次加 1，参数为清空标记。在首领任务线程上同步调用。</summary>
    public required Action<string> IncrementBossRewardCount { get; init; }
}

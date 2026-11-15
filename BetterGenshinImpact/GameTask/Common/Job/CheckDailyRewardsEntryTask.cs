using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>在任务计划末尾复用原生奖励核验，识别未知和明确未领取均返回失败。</summary>
[SoloTaskInfo(TaskId, "检查每日奖励结果", Group = "日常奖励", Order = 170, Scopes = SoloTaskScopes.Plan)]
public sealed class CheckDailyRewardsEntryTask(GameRuntime runtime, AllConfig config) : ISoloTask<NoParam, NoData>
{
    /// <summary>稳定的计划任务标识。</summary>
    public const string TaskId = "check_daily_rewards";

    /// <summary>检查并返回本轮状态，不以流程返回代替领取确认。</summary>
    public async Task<SoloTaskResult<NoData>> RunAsync(NoParam param, CancellationToken ct)
    {
        var check = new CheckRewardsTask(runtime, config);
        await check.Start(ct);
        return ToResult(check.DailyRewardsClaimed);
    }

    /// <summary>将三态识别结果转换为独立任务结果，供计划和回归验证共用。</summary>
    internal static SoloTaskResult<NoData> ToResult(bool? claimed) => claimed switch
    {
        true => SoloTaskResult.Success("检查每日奖励结果：已领取。"),
        false => SoloTaskResult.Failed("daily_rewards_unclaimed", "检查每日奖励结果：未领取。"),
        null => SoloTaskResult.Failed("daily_rewards_unknown", "检查每日奖励结果：无法确认。")
    };
}

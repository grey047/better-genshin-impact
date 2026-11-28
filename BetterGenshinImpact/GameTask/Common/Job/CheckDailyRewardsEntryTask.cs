using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 在任务计划末尾复用原生奖励核验。
/// 运行失败只代表执行错误（2026-11-27 用户要求）：明确未领取是游戏内条件没满足（例如当日原粹消耗不足 120、委托没做完），
/// 返回未核验，计划照常结束、执行完成后操作，并在回执里提示人工处理；识别不到委托界面导致状态未知属于执行问题，仍返回失败。
/// </summary>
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
        // 游戏内条件未满足，不是执行错误：不算失败，但也不能当作已领取
        false => SoloTaskResult.Unverified("检查每日奖励结果：未领取，请手动检查（游戏内条件未满足，不是执行错误）。"),
        null => SoloTaskResult.Failed("daily_rewards_unknown", "检查每日奖励结果：无法确认。")
    };
}

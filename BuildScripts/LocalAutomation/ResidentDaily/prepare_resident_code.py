from pathlib import Path
import hashlib,json,shutil
repo=Path(r'D:\Games\Genshin Impact Tools\BetterGI')
out=Path(r'E:\DevCaches\BetterGI\resident-daily-20261115')
changes=[]
def edit(rel, transform):
 p=repo/rel; raw=p.read_text(encoding='utf-8-sig'); new=transform(raw); assert new!=raw,rel
 b=out/'source-before'/rel;b.parent.mkdir(parents=True,exist_ok=True);b.write_bytes(p.read_bytes())
 p.write_text(new,encoding='utf-8');changes.append({'path':rel,'before':hashlib.sha256(b.read_bytes()).hexdigest(),'after':hashlib.sha256(p.read_bytes()).hexdigest()})
def replace_once(s,old,new):
 assert s.count(old)==1,old
 return s.replace(old,new,1)
prefix='BetterGenshinImpact/'
edit(prefix+'GameTask/Common/Job/DailyRewardsParam.cs',lambda s:replace_once(s,'    public string? PartyName { get; set; }','''    public string? PartyName { get; set; }

    /// <summary>纪行由计划末尾的独立节点领取，避免在资源及其他奖励结束前提前领取。</summary>
    public bool DeferBattlePassRewards { get; set; }'''))
edit(prefix+'GameTask/Common/Job/ClaimDailyRewardsTask.cs',lambda s:replace_once(s,'        await new ClaimBattlePassRewardsTask(_runtime, _config).RunAsync(NoParam.Instance, ct);','''        if (!param.DeferBattlePassRewards)
            await new ClaimBattlePassRewardsTask(_runtime, _config).RunAsync(NoParam.Instance, ct);'''))
def reward_status(s):
 s=replace_once(s,'    public string Name => "检查奖励并通知的任务";','''    public string Name => "检查奖励并通知的任务";

    /// <summary>本轮实际读取的每日奖励状态；null表示界面或识别失败。</summary>
    public bool? DailyRewardsClaimed { get; private set; }''')
 s=replace_once(s,'    public async Task Start(CancellationToken ct)\n    {','    public async Task Start(CancellationToken ct)\n    {\n        DailyRewardsClaimed = null;')
 s=replace_once(s,'        _ = await NewRetry.WaitForElementAppear(', '        var opened = await NewRetry.WaitForElementAppear(')
 s=replace_once(s,'        // OCR识别每日是否完成','''        if (!opened)
        {
            Logger.LogWarning("检查每日奖励结果：委托界面未确认，状态未知");
            await new ReturnMainUiTask(_runtime).Start(ct);
            return;
        }

        // OCR识别每日是否完成''')
 s=replace_once(s,'        if (done)\n        {','        DailyRewardsClaimed = done;\n        if (done)\n        {')
 s=replace_once(s,'                    commissionText = commissionClaimed == true', '                    DailyRewardsClaimed = commissionClaimed;\n                    commissionText = commissionClaimed == true')
 return s
edit(prefix+'GameTask/Common/Job/CheckRewardsTask.cs',reward_status)
entry='''using System.Threading;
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
'''
dest=repo/prefix/'GameTask/Common/Job/CheckDailyRewardsEntryTask.cs';assert not dest.exists();dest.write_text(entry,encoding='utf-8')
changes.append({'path':str(dest.relative_to(repo)),'before':None,'after':hashlib.sha256(dest.read_bytes()).hexdigest()})
edit(prefix+'Pulonia/Services/PuloniaSettingCatalog.cs',lambda s:replace_once(s,'            Define(PickupCategory, "kazuha",','''            Define(PickupCategory, "pick_ore", "auto_fight_config.PickOreAfterFightEnabled", "战后追踪矿物",
                "关闭后仅处理非矿物掉落目标。", visibleWhen: [When("pickup.after_fight_scan", true)]),
            Define(PickupCategory, "target_filter", "auto_fight_config.PickupTargetFilterEnabled", "拾取目标过滤",
                "按任务目标过滤检测结果。", advanced: true, visibleWhen: [When("pickup.after_fight_scan", true)]),
            Define(PickupCategory, "approach_v2", "auto_fight_config.PickupApproachV2Enabled", "掉落物接近策略 V2",
                "使用已配置的目标接近控制。", advanced: true, visibleWhen: [When("pickup.after_fight_scan", true)]),
            Define(PickupCategory, "kazuha",'''))
(out/'source-changes.json').write_text(json.dumps(changes,ensure_ascii=False,indent=2),encoding='utf-8')
print('Patched',len(changes),'source files; no game or configuration inputs executed')

using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Pulonia.Executors;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.Pulonia;

/// <summary>核对日常迁移的关键结果语义与参数是否传到原生执行器。</summary>
public sealed class ResidentDailyMigrationTests
{
    /// <summary>延期纪行必须在任务参数序列化往返后保留，旧调用默认行为不变。</summary>
    [Fact]
    public void DailyRewards_PreservesDeferAndLegacyDefault()
    {
        Assert.False(new DailyRewardsParam().DeferBattlePassRewards);
        var value = SoloTaskJson.Deserialize<DailyRewardsParam>(
            "{\"country\":\"枫丹\",\"party_name\":\"妮露养成\",\"defer_battle_pass_rewards\":true}");
        Assert.True(value.DeferBattlePassRewards);
        Assert.True(SoloTaskJson.Deserialize<DailyRewardsParam>(SoloTaskJson.Serialize(value)).DeferBattlePassRewards);
    }

    /// <summary>
    /// 不能因原流程返回而视为领取成功：明确未领取是游戏内条件未满足，记为未核验（计划不算失败，回执提示人工处理）；
    /// 状态未知属于识别执行问题，仍为失败。
    /// </summary>
    [Theory]
    [InlineData(true, SoloTaskResultKind.Succeeded)]
    [InlineData(false, SoloTaskResultKind.Unverified)]
    [InlineData(null, SoloTaskResultKind.Failed)]
    public void RewardVerification_RequiresPositiveEvidence(bool? claimed, SoloTaskResultKind expected)
        => Assert.Equal(expected, CheckDailyRewardsEntryTask.ToResult(claimed).Kind);

    /// <summary>经过共享设置解析及宿主配置恢复，保留锄地的关追矿、过滤和V2接近。</summary>
    [Fact]
    public void SharedPickupSettings_ReachNativePathingConfiguration()
    {
        var task = new PuloniaTask { Id = "t_farming", TaskType = "javascript", Settings = new JObject
        {
            ["pickup.pick_ore"] = false, ["pickup.target_filter"] = true, ["pickup.approach_v2"] = true
        }};
        PuloniaTaskValidator.ValidateSettings(task.Settings, "test");
        var definition = new PuloniaJavaScriptTaskExecutor().Definitions[0];
        var result = PuloniaParameterResolver.Resolve(task, definition,
            [new PuloniaSettingLevel(task, "test/t_farming", null)], null);
        Assert.Empty(result.ConflictingParameters);
        Assert.Empty(result.UnusedLeafSettings);
        PuloniaTaskValidator.ValidateParameters(result.Parameters, definition.ParameterSchema, "test");
        var config = PuloniaTaskCommonSettings.FromParameters("javascript", result.Parameters).PathingConfig.AutoFightConfig;
        Assert.False(config.PickOreAfterFightEnabled);
        Assert.True(config.PickupTargetFilterEnabled);
        Assert.True(config.PickupApproachV2Enabled);
    }
}

using System.Reflection;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>验证配置组参数进入任务和角色状态，不依赖WPF应用或游戏窗口。</summary>
public class FarmingConfigForwardingTests
{
    [Fact]
    public void GroupPickupFlagsAndCooldownsAreCopiedIntoTaskParameters()
    {
        var config = new AutoFightConfig { PickupApproachV2Enabled = true,
            PickupTargetFilterEnabled = false, ActionSchedulerByCd = "钟离,12;哥伦比娅,17;", EngagementAssistEnabled = true,
            EngagementSprintAvatars = "薇斯纳,钟离", EnemyBodyAssistEnabled = true, EngagementNormalReachLength = 90,
            CameraResetMissingSeconds = 4.5 };
        var param = (AutoFightParam)RuntimeHelpers.GetUninitializedObject(typeof(AutoFightParam));
        param.FinishDetectConfig = new();
        typeof(AutoFightParam).GetMethod("ApplyConfig", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(param, [config]);
        Assert.True(param.PickupApproachV2Enabled);
        Assert.False(param.PickupTargetFilterEnabled);
        Assert.True(param.EngagementAssistEnabled);
        Assert.Equal("薇斯纳,钟离", param.EngagementSprintAvatars);
        Assert.True(param.EnemyBodyAssistEnabled);
        Assert.Equal(90, param.EngagementNormalReachLength);
        Assert.Equal(4.5, param.CameraResetMissingSeconds);
        Assert.Equal(config.ActionSchedulerByCd, param.ActionSchedulerByCd);
    }

    [Fact]
    public void ApplyingTaskCooldownsUpdatesFreshAvatars()
    {
        var scene = (CombatScenes)RuntimeHelpers.GetUninitializedObject(typeof(CombatScenes));
        var avatars = new[] { "钟离", "哥伦比娅", "奥黛塔", "八重神子" }.Select(name =>
        {
            var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar)); avatar.Name = name; return avatar;
        }).ToArray();
        typeof(CombatScenes).GetProperty("Avatars", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(scene, avatars);
        scene.UpdateActionSchedulerByCd("钟离,12;哥伦比娅,17;");
        Assert.Equal(12, avatars[0].ManualSkillCd);
        Assert.Equal(17, avatars[1].ManualSkillCd);
        Assert.Equal(-1, avatars[2].ManualSkillCd);
    }
}

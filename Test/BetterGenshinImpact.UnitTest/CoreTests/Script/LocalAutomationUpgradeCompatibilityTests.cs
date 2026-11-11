using System.Reflection;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Dependence;
using BetterGenshinImpact.GameTask.AutoBoss;
using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.GameTask.Common.Resin;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Service;
using Microsoft.ClearScript.V8;
using BetterGenshinImpact.UnitTest.GameTaskTests.ResinTests;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.CoreTests.Script;

/// <summary>验证0.67真实V8参数绑定和结构化结果到既有脚本之间的兼容，不启动主程序或输入游戏。</summary>
[Collection("Local upgrade configuration")]
public sealed class LocalAutomationUpgradeCompatibilityTests
{
    /// <summary>既有JS写法仍限制单轮只用原粹树脂，且能读回原生领奖回执。</summary>
    [Fact]
    public void ExistingBossScript_BindsNativeParametersAndRewardReceipt()
    {
        {
            // 使用上游离线参数工厂，避免构造函数请求主程序语言服务；属性及V8互操作是真实实现。
            var native = ResinParameterTestFactory.Boss();
            using var engine = new V8ScriptEngine();
            engine.AddHostObject("p", native);
            engine.Execute("""
                p.BossName = '水形幻人';
                p.SpecifyRunCount = true;
                p.RunCount = 1;
                p.UseTransientResin = false;
                p.UseFragileResin = false;
                p.ReviveRetryCount = 1;
                p.TeamName = '';
                p.RewardRecognitionRequiredItemNames = '涤净青金碎屑,涤净青金断片';
                """);
            var param = Assert.IsType<AutoBossParam>(engine.Evaluate("p"));
            Assert.Equal(ResinUsageMode.RunCount, param.ResinUsage.Mode);
            Assert.Equal(1, param.ResinUsage.RunCount);
            Assert.True(param.ResinUsage.Allowed.Original);
            Assert.False(param.ResinUsage.Allowed.Fragile);
            Assert.False(param.ResinUsage.Allowed.Transient);
            Assert.False(param.ResinUsage.Allowed.Condensed);
            Assert.Equal(1, param.ReviveRetryCount);
            param.CompletedRewardCount = 1;
            param.RewardSummaryJson = "{\"涤净青金断片\":2,\"涤净青金碎屑\":1}";
            Assert.Equal(1, Convert.ToInt32(engine.Evaluate("Number(p.CompletedRewardCount)")));
            Assert.Equal(7, Convert.ToInt32(engine.Evaluate("var r = JSON.parse(String(p.RewardSummaryJson)); r['涤净青金断片'] * 3 + r['涤净青金碎屑']")));
        }
    }

    /// <summary>既有地脉JS参数与耗尽模式仍可用，不补充特殊树脂。</summary>
    [Fact]
    public void ExistingLeyLineScript_PreservesExhaustionAndResourcePolicy()
    {
        {
            var native = ResinParameterTestFactory.LeyLine();
            using var engine = new V8ScriptEngine();
            engine.AddHostObject("p", native);
            engine.Execute("""
                p.Count = 1; p.Country = '挪德卡莱'; p.LeyLineOutcropType = '启示之花';
                p.IsResinExhaustionMode = true;
                p.OpenModeCountMin = false;
                p.UseTransientResin = false;
                p.UseFragileResin = false;
                p.IsGoToSynthesizer = false;
                """);
            var param = Assert.IsType<AutoLeyLineOutcropParam>(engine.Evaluate("p"));
            Assert.True(param.IsResinExhaustionMode);
            Assert.False(param.OpenModeCountMin);
            // 与AutoLeyLineOutcropTask.RunAsync入口一致：组合旧字段在此归一化。
            param.ResolveResinUsage();
            Assert.Equal(ResinUsageMode.Exhaust, param.ResinUsage.Mode);
            Assert.True(param.ResinUsage.Allowed.Original);
            Assert.True(param.ResinUsage.Allowed.Condensed);
            Assert.False(param.ResinUsage.Allowed.Fragile);
            Assert.False(param.ResinUsage.Allowed.Transient);
            Assert.False(param.IsGoToSynthesizer);
        }
    }

    /// <summary>业务失败不能转换成无掉落的空字典而绕过材料脚本的stopOnError。</summary>
    [Fact]
    public void FailedNativeTask_IsNotConvertedIntoEmptySuccessfulReward()
    {
        var dispatcher = CreateResultOnlyDispatcher();
        SoloTaskResult<ResinClaimData> failure = SoloTaskResult.Failed("inventory_full", "背包物品已满");
        var error = Assert.Throws<TargetInvocationException>(() => ConvertResult(dispatcher, failure));
        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Contains("背包物品已满", error.InnerException!.Message);
    }

    /// <summary>确认树脂不足允许正常跳过；可靠奖励保留名称与数量。</summary>
    [Fact]
    public void ResinExhaustionAndRewardData_RetainLegacyReturnShape()
    {
        var dispatcher = CreateResultOnlyDispatcher();
        SoloTaskResult<ResinClaimData> empty = SoloTaskResult.Skipped(SoloTaskReasons.ResinExhausted, "不足40树脂");
        Assert.Empty(ConvertResult(dispatcher, empty));
        var result = SoloTaskResult.Success(new ResinClaimData
        {
            Rewards = RewardSummary.From(new Dictionary<string, int> { ["涤净青金断片"] = 2 })
        });
        Assert.Equal(2, ConvertResult(dispatcher, result)["涤净青金断片"]);
        Assert.Contains("领取纪行奖励", OneDragonTaskItem.BuiltInTaskNames);
    }

    /// <summary>仅测试结果适配器，注入空日志，不初始化应用依赖或运行环境。</summary>
    private static Dispatcher CreateResultOnlyDispatcher()
    {
        var dispatcher = (Dispatcher)RuntimeHelpers.GetUninitializedObject(typeof(Dispatcher));
        typeof(Dispatcher).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(dispatcher, NullLogger<Dispatcher>.Instance);
        return dispatcher;
    }

    /// <summary>调用实际旧接口结果转换，不复制转换实现。</summary>
    private static Dictionary<string, int> ConvertResult(Dispatcher dispatcher, SoloTaskResult<ResinClaimData> result)
        => (Dictionary<string, int>)typeof(Dispatcher).GetMethod("ToRewardDictionary", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(dispatcher, [result])!;
}

/// <summary>参数构造需要临时配置根，隔离并在测试后还原，避免并行影响其他配置测试。</summary>
[CollectionDefinition("Local upgrade configuration", DisableParallelization = true)]
public sealed class LocalUpgradeConfigurationCollection;

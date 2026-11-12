using System.Reflection;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoDomain.Model;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using Vanara.PInvoke;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>验证通用e(wait)使用本轮取消令牌，战斗结束不再耗尽长CD或执行后续动作。</summary>
public class CombatCooldownCancellationTests
{
    [Fact]
    public async Task SkillWait_UsesAvatarCancellationWithoutAggregateWrapping()
    {
        using var runtime = TestGameRuntime.Create(new FakeSystemInfo(new RECT(0, 0, 1920, 1080), 1));
        using var cts = new CancellationTokenSource();
        // 不调用角色/应用服务构造，不绑定真实窗口；只使用人工CD和已取消的等待路径。
        var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
        typeof(Avatar).GetField("_runtime", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(avatar, runtime);
        avatar.Name = "那维莱特";
        avatar.ManualSkillCd = 60;
        avatar.LastSkillTime = DateTime.UtcNow;
        avatar.Ct = cts.Token;
        cts.Cancel();
        var error = await Record.ExceptionAsync(() => Task.Run(() => new CombatCommand("那维莱特", "e(wait)").Execute(avatar))
            .WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(error is OperationCanceledException or NormalEndException, error?.ToString());
        Assert.IsNotType<AggregateException>(error);
    }

    [Fact]
    public async Task DetectionDuringCooldown_CancelsWaitAndJoinsBeforeReward()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotationExited = false;
        var nextSkill = false;
        await DomainCombatSession.RunAsync(token =>
        {
            try
            {
                var cooldown = Task.Delay(TimeSpan.FromMinutes(1), token);
                waiting.SetResult();
                cooldown.GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                nextSkill = true;
            }
            finally { rotationExited = true; }
        }, async token => { await waiting.Task.WaitAsync(token); }, null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(rotationExited);
        Assert.False(nextSkill);
    }
}

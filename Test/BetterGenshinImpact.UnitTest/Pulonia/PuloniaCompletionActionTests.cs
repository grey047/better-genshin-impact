using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Pulonia.Executors;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using BetterGenshinImpact.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.Pulonia;

/// <summary>
/// 计划的完成后操作：选项与旧一条龙相同，计划跑完后执行（有节点失败也执行）；不启动游戏或 WPF 窗口，执行动作由测试替换为记录调用。
/// </summary>
public sealed class PuloniaCompletionActionTests : IDisposable
{
    /// <summary>
    /// 当前测试独占的存储目录。
    /// </summary>
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bgi-" + BetterGenshinImpact.Helpers.ShortId.Create(null, 8));

    /// <summary>
    /// 运行成功结束后按计划设置执行一次完成后操作，且运行仍记为成功。
    /// </summary>
    [Fact]
    public async Task SucceededRun_RunsCompletionAction()
    {
        using var store = new PuloniaTaskStore(Path.Combine(_directory, "store"));
        var saved = await store.SavePlanAsync(CreatePlan(TaskCompletionAction.CloseGame, new JArray(1, 2)));
        var invoked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = CreateService(store, action => invoked.TrySetResult(action));

        var requestId = await service.EnqueueAsync(new PuloniaTaskRequest { PlanId = saved.Id });
        var run = await service.WaitForCompletionAsync(requestId).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(PuloniaTaskRunStatus.Succeeded, run.Status);
        Assert.Equal(TaskCompletionAction.CloseGame, await invoked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// 计划跑完但有节点失败：运行记为失败，仍执行一次完成后操作（日常做完就收尾，失败原因看回执）。
    /// </summary>
    [Fact]
    public async Task FailedNodeRun_StillRunsCompletionAction()
    {
        using var store = new PuloniaTaskStore(Path.Combine(_directory, "store"));
        // 延时为负数时样例计算返回失败
        var plan = CreatePlan(TaskCompletionAction.CloseGame, new JArray(1));
        plan.RootTask.Children[0].Parameters["delay_milliseconds"] = -1;
        var saved = await store.SavePlanAsync(plan);
        var invoked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = CreateService(store, action => invoked.TrySetResult(action));

        var requestId = await service.EnqueueAsync(new PuloniaTaskRequest { PlanId = saved.Id });
        var run = await service.WaitForCompletionAsync(requestId).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(PuloniaTaskRunStatus.Failed, run.Status);
        Assert.Equal(TaskCompletionAction.CloseGame, await invoked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// 只接受旧一条龙的选项文字；“无”保存为空，未设置时计划 JSON 不写出该字段。
    /// </summary>
    [Fact]
    public void Validator_AcceptsLegacyOptionsOnly()
    {
        var plan = new PuloniaTaskPlan { CompletionAction = TaskCompletionAction.CloseGame };
        Assert.Equal(TaskCompletionAction.CloseGame, PuloniaTaskJson.ClonePlan(plan).CompletionAction);

        plan.CompletionAction = "关闭电脑";
        Assert.Throws<PuloniaTaskValidationException>(() => PuloniaTaskValidator.ValidatePlan(plan));
        plan.CompletionAction = TaskCompletionAction.None;
        Assert.Throws<PuloniaTaskValidationException>(() => PuloniaTaskValidator.ValidatePlan(plan));

        plan.CompletionAction = null;
        Assert.DoesNotContain("completion_action", PuloniaTaskJson.WritePlan(plan));
    }

    /// <summary>
    /// 建立只含一个样例求和节点的计划。
    /// </summary>
    /// <param name="completionAction">完成后操作</param>
    /// <param name="values">求和的数字</param>
    private static PuloniaTaskPlan CreatePlan(string? completionAction, JArray values)
    {
        var plan = new PuloniaTaskPlan { CompletionAction = completionAction };
        plan.RootTask.Children.Add(new PuloniaTask
        {
            TaskType = "csharp", Name = "样例计算",
            Parameters = new JObject { ["operation"] = "sample.sum", ["values"] = values }
        });
        return plan;
    }

    /// <summary>
    /// 建立只含 C# 样例执行器的协调器，完成后操作替换为测试动作。
    /// </summary>
    /// <param name="store">计划与状态存储</param>
    /// <param name="runner">完成后操作的测试动作</param>
    private static PuloniaTaskService CreateService(PuloniaTaskStore store, Action<string> runner)
        => new(store, new PuloniaTaskBuilder(store),
            [new PuloniaCSharpTaskExecutor(new PuloniaCSharpTaskRegistry())],
            new PuloniaGameTaskCoordinator(null!), new TaskStopService(NullLogger<TaskStopService>.Instance),
            completionActionRunner: runner);

    /// <summary>
    /// 删除当前测试创建的独占临时目录。
    /// </summary>
    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}

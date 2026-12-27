using System.Collections.Concurrent;
using System.Globalization;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Pulonia.Executors;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using BetterGenshinImpact.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.Pulonia;

/// <summary>计划的录像开关和停止时间；不启动游戏</summary>
public sealed class PuloniaRecordingAndStopTimeTests : IDisposable
{
    /// <summary>每个测试独占的状态与历史目录</summary>
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bgi-" + BetterGenshinImpact.Helpers.ShortId.Create(null, 8));

    /// <summary>停止时间是离运行开始最近的那一次：前一晚或当天早上开始都跑到那个钟点，已经过了就算过了</summary>
    [Theory]
    [InlineData("2026-12-23T05:00:00", "07:30", "2026-12-23T07:30:00")]
    [InlineData("2026-12-23T09:00:00", "07:30", "2026-12-23T07:30:00")]
    [InlineData("2026-12-23T22:00:00", "07:30", "2026-12-24T07:30:00")]
    [InlineData("2026-12-23T23:50:00", "00:10:30", "2026-12-24T00:10:30")]
    public void ResolveStopTime_IsTheNearestOne(string startedAt, string stopAt, string expected)
    {
        var policy = new PuloniaTaskPolicy { StopAt = stopAt };
        Assert.Equal(new DateTimeOffset(DateTime.Parse(expected, CultureInfo.InvariantCulture)),
            policy.ResolveStopTime(new DateTimeOffset(DateTime.Parse(startedAt, CultureInfo.InvariantCulture))));
        Assert.Null(new PuloniaTaskPolicy().ResolveStopTime(DateTimeOffset.Now));
    }

    /// <summary>没用到这两项的计划，JSON 里不出现新字段；写错的停止时间读不进来</summary>
    [Fact]
    public void Json_WritesOnlyWhenSet()
    {
        var plan = new PuloniaTaskPlan();
        var json = PuloniaTaskJson.WritePlan(plan);
        Assert.DoesNotContain("record_video", json);
        Assert.DoesNotContain("stop_at", json);

        plan.RecordVideo = true;
        plan.RootTask.Policy.StopAt = "07:30";
        var copy = PuloniaTaskJson.ClonePlan(plan);
        Assert.True(copy.RecordVideo);
        Assert.Equal("07:30", copy.RootTask.Policy.StopAt);

        plan.RootTask.Policy.StopAt = "7点半";
        Assert.Throws<PuloniaTaskValidationException>(() => PuloniaTaskValidator.ValidatePlan(plan));
    }

    /// <summary>到点：正在跑的提前结束，后面的不开始，计划算正常跑完，完成后操作照样执行；没设停止时间的任务照跑</summary>
    [Fact]
    public async Task StopAt_EndsCurrentSkipsRestAndFinishesNormally()
    {
        using var store = new PuloniaTaskStore(_directory);
        var executor = new FakeGameExecutor();
        var completed = new TaskCompletionSource<PuloniaCompletionAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = CreateService(store, executor, action => completed.TrySetResult(action), null);
        // 录像那一组再过两三秒就到点，后面还有一个不限时的收尾任务
        var plan = new PuloniaTaskPlan { Completion = new PuloniaPlanCompletion { Action = PuloniaCompletionAction.CloseGame } };
        plan.RootTask.Children.Add(new PuloniaTask
        {
            Name = "录像", Policy = new PuloniaTaskPolicy { StopAt = DateTime.Now.AddSeconds(3).ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
            Children = [Node("一直跑", block: true), Node("来不及跑")]
        });
        plan.RootTask.Children.Add(Node("收尾"));
        var saved = await store.SavePlanAsync(plan);

        var id = await service.EnqueueAsync(new PuloniaTaskRequest { PlanId = saved.Id });
        var run = await service.WaitForCompletionAsync(id).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(PuloniaTaskRunStatus.Succeeded, run.Status);
        Assert.Equal(["一直跑", "收尾"], executor.Ran);
        Assert.Equal([PuloniaTaskNodeStatus.Skipped, PuloniaTaskNodeStatus.Skipped, PuloniaTaskNodeStatus.Succeeded],
            run.NodeResults.Select(result => result.Status));
        Assert.Equal([PuloniaTaskRunClassifier.StopTimeReason, PuloniaTaskRunClassifier.StopTimeReason, null],
            run.NodeResults.Select(result => result.ReasonCode));
        Assert.Equal(PuloniaCompletionAction.CloseGame, await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>录像只管开了它的那份计划自己的任务：引用的没开录像的计划（登录账号）不录，同一次运行放在一个目录</summary>
    [Fact]
    public async Task RecordVideo_CoversOnlyThePlanThatTurnedItOn()
    {
        using var store = new PuloniaTaskStore(_directory);
        var executor = new FakeGameExecutor();
        var started = new ConcurrentQueue<(string Run, string Node)>();
        var stopped = 0;
        await using var service = CreateService(store, executor, _ => { }, (run, node, _) =>
        {
            started.Enqueue((run, node));
            return new Stopper(() => Interlocked.Increment(ref stopped));
        });
        var login = new PuloniaTaskPlan { Name = "登录" };
        login.RootTask.Children.Add(Node("输账号"));
        login = await store.SavePlanAsync(login);
        var plan = new PuloniaTaskPlan { Name = "日常", RecordVideo = true };
        plan.RootTask.Children.Add(new PuloniaTask { Name = "登录", Source = new PuloniaTaskSource { Kind = "plan", PlanId = login.Id } });
        plan.RootTask.Children.Add(Node("打怪"));
        plan.RootTask.Children.Add(Node("爬山"));
        plan = await store.SavePlanAsync(plan);

        var id = await service.EnqueueAsync(new PuloniaTaskRequest { PlanId = plan.Id });
        var run = await service.WaitForCompletionAsync(id).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(PuloniaTaskRunStatus.Succeeded, run.Status);
        Assert.Equal(["输账号", "打怪", "爬山"], executor.Ran);
        Assert.Equal(["打怪", "爬山"], started.Select(item => item.Node));
        Assert.EndsWith("-日常", Assert.Single(started.Select(item => item.Run).Distinct()));
        Assert.Equal(2, stopped);
    }

    /// <summary>建一个假的游戏任务</summary>
    /// <param name="name">任务名</param>
    /// <param name="block">一直跑到被取消</param>
    private static PuloniaTask Node(string name, bool block = false) => new()
    {
        Name = name, TaskType = FakeGameExecutor.TaskType, Parameters = new JObject { ["block"] = block }
    };

    /// <summary>建执行服务：游戏租约是假的，不碰游戏</summary>
    private static PuloniaTaskService CreateService(PuloniaTaskStore store, FakeGameExecutor executor, Action<PuloniaCompletionAction> completion,
        Func<string, string, string, IDisposable?>? recordNode)
        => new(store, new PuloniaTaskBuilder(store), [executor], new PuloniaGameTaskCoordinator(null!),
            new TaskStopService(NullLogger<TaskStopService>.Instance), completion: new FakeCompletion(completion), recordNode: recordNode)
        {
            GameLeaseFactory = _ => Task.FromResult(new PuloniaGameTaskLease(null!, () => { }))
        };

    /// <summary>只清理本测试的独占临时目录</summary>
    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    /// <summary>只记录完成后操作，不发通知、不碰游戏</summary>
    /// <param name="run">执行完成后操作时调用</param>
    private sealed class FakeCompletion(Action<PuloniaCompletionAction> run) : IPuloniaRunCompletion
    {
        /// <inheritdoc />
        public void NotifyStarted(string planName, PuloniaTaskPlanPurpose purpose) { }

        /// <inheritdoc />
        public Task NotifyFinishedAsync(string planName, PuloniaTaskPlanPurpose purpose, bool isSuccess, string summary) => Task.CompletedTask;

        /// <inheritdoc />
        public Task CheckRewardsAsync(GameRuntime runtime, CancellationToken ct) => Task.CompletedTask;

        /// <inheritdoc />
        public Task RunActionAsync(PuloniaCompletionAction action)
        {
            run(action);
            return Task.CompletedTask;
        }
    }

    /// <summary>释放时做一件事</summary>
    private sealed class Stopper(Action stop) : IDisposable
    {
        /// <inheritdoc />
        public void Dispose() => stop();
    }

    /// <summary>假的游戏任务：记下跑了哪些，参数 block 为 true 时一直跑到被取消</summary>
    private sealed class FakeGameExecutor : IPuloniaTaskExecutor
    {
        /// <summary>任务类型</summary>
        public const string TaskType = "test.game";

        /// <summary>按先后跑过的任务</summary>
        public ConcurrentQueue<string> Ran { get; } = new();

        /// <inheritdoc />
        public IReadOnlyList<PuloniaTaskDefinition> Definitions { get; } = [new()
        {
            TaskType = TaskType, RequiresGameSession = true,
            ParameterSchema = new JObject { ["type"] = "object", ["additionalProperties"] = true }
        }];

        /// <inheritdoc />
        public async Task<PuloniaTaskOutcome> ExecuteAsync(PuloniaTaskPreparedTask task, PuloniaTaskExecutionContext context,
            CancellationToken ct)
        {
            Ran.Enqueue(task.Name);
            if (task.Parameters.Value<bool>("block"))
                await Task.Delay(Timeout.Infinite, ct);
            return PuloniaTaskOutcome.Success("完成");
        }
    }
}

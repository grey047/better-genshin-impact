using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Repositories;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Pulonia.Executors;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace BetterGenshinImpact.UnitTest.Pulonia;

/// <summary>
/// 开跑前检查：拿本机真实的计划，走一遍 BGI 到点时的准备（引用、目录版本、参数、文件），只读不跑。
/// 只在设了环境变量时检查：BGI_PREFLIGHT_RUNTIME = BGI 运行目录，BGI_PREFLIGHT_PLAN = 计划 ID；没设就直接通过。
/// </summary>
public sealed class PlanPreflightTests(ITestOutputHelper output)
{
    /// <summary>到点时能不能开始；不能时测试失败，错误就是 BGI 会报的那一句</summary>
    [Fact]
    public async Task RealPlan_CanStart()
    {
        var runtime = Environment.GetEnvironmentVariable("BGI_PREFLIGHT_RUNTIME");
        var planId = Environment.GetEnvironmentVariable("BGI_PREFLIGHT_PLAN");
        if (string.IsNullOrEmpty(runtime) || string.IsNullOrEmpty(planId))
            return;

        // 1. 和运行中的 BGI 用同一份任务说明
        IPuloniaTaskExecutor[] executors =
        [
            new PuloniaCSharpTaskExecutor(new PuloniaCSharpTaskRegistry()), new PuloniaShellTaskExecutor(),
            new PuloniaPathingTaskExecutor(new AllConfig()), new PuloniaJavaScriptTaskExecutor(), new PuloniaKeyMouseTaskExecutor()
        ];
        var solo = new SoloTaskRegistry([typeof(SoloTaskRegistry).Assembly]).GetByScope(SoloTaskScopes.Plan)
            .Select(task => PuloniaSoloTestDefinitions.Create(task.TaskId, task.TaskId, task.ParamType, new JObject()));
        var definitions = executors.SelectMany(executor => executor.Definitions).Concat(solo).ToList();

        // 2. 相对路径都按运行目录算，读的就是到点要跑的那些文件
        Global.StartUpPath = runtime;
        var user = Path.Combine(runtime, "User", "Pulonia");
        using var store = new PuloniaTaskStore(user);
        var plan = await store.LoadPlanAsync(planId);
        Assert.NotNull(plan);
        var builder = new PuloniaTaskBuilder(store,
            new ScriptRepositoryStore(Path.Combine(user, "ScriptResources"), Path.Combine(runtime, "Repos")));
        var snapshot = await builder.BuildAsync(plan, new PuloniaTaskBuildOptions { Definitions = definitions, BaseDirectory = runtime });

        // 3. 列出会跑哪些，路线多的组只写个数
        output.WriteLine($"能开始：{plan.Name}，第 {plan.Revision} 版");
        Print(snapshot.RootTask, 0);
    }

    /// <summary>一行一个节点，缩进表示上下级</summary>
    private void Print(PuloniaTaskPreparedTask task, int depth)
    {
        output.WriteLine($"{new string(' ', depth * 2)}{(task.IsEnabled ? "" : "（停用）")}{task.Name}{(task.Policy.StopAt is { } stop ? $"（到 {stop}）" : "")}{(task.Children.Count > 0 ? $"：{task.Children.Count} 个" : "")}");
        if (task.IsEnabled && depth < 5 && task.Children.Count <= 30)
            foreach (var child in task.Children)
                Print(child, depth + 1);
    }
}

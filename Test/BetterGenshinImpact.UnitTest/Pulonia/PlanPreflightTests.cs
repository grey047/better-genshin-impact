using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Repositories;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Pulonia.Executors;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using BetterGenshinImpact.Service;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace BetterGenshinImpact.UnitTest.Pulonia;

/// <summary>
/// 开跑前检查：拿本机真实的计划，走一遍 BGI 到点时的准备（引用、目录版本、参数、文件），只读不跑。
/// 只在设了环境变量时检查：BGI_PREFLIGHT_RUNTIME = BGI 运行目录，BGI_PREFLIGHT_PLAN = 计划 ID；没设就直接通过。
/// BGI_PREFLIGHT_PULONIA 可以把计划目录换成一份副本（例如换版本前转换好的计划），不设就读运行目录里的。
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
            new PuloniaShellTaskExecutor(),
            new PuloniaPathingTaskExecutor(new AllConfig()), new PuloniaJavaScriptTaskExecutor(), new PuloniaKeyMouseTaskExecutor()
        ];
        var solo = new SoloTaskRegistry([typeof(SoloTaskRegistry).Assembly]).GetByScope(SoloTaskScopes.Plan)
            .Select(task => PuloniaSoloTestDefinitions.Create(task.TaskId, task.TaskId, task.ParamType, new JObject()));
        var definitions = executors.SelectMany(executor => executor.Definitions).Concat(solo).ToList();

        // 2. 相对路径都按运行目录算，读的就是到点要跑的那些文件
        Global.StartUpPath = runtime;
        var user = PuloniaDirectory(runtime);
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

    /// <summary>本机全部计划、账户、完成记录和运行历史，这个版本都读得进来；读不进来的列出来</summary>
    [Fact]
    public async Task RealFiles_Load()
    {
        var runtime = Environment.GetEnvironmentVariable("BGI_PREFLIGHT_RUNTIME");
        if (string.IsNullOrEmpty(runtime))
            return;
        Global.StartUpPath = runtime;
        using var store = new PuloniaTaskStore(PuloniaDirectory(runtime));

        // 1. 计划和历史：逐个文件读，坏的不影响别的
        var plans = await store.ListPlansWithFailuresAsync();
        var history = await store.ListHistoryWithFailuresAsync();
        // 2. 账户和每个账户的进度：读不了会直接抛出
        var accounts = await store.LoadAccountSettingsAsync();
        await store.LoadPlanViewStateAsync();
        var routes = 0;
        foreach (var account in accounts.Accounts)
        {
            routes += (await store.ReadRouteCompletionsAsync(account.Id)).Count;
            await store.CountBossRewardEntriesAsync(account.Id);
        }
        // 3. 触发器上次跑到哪：只在副本上读，读运行目录里的可能会动到 BGI 正在用的文件
        if (Environment.GetEnvironmentVariable("BGI_PREFLIGHT_PULONIA") is { Length: > 0 })
            output.WriteLine($"触发器记录 {(await store.LoadStateAsync("primary")).State.TriggerStates.Count} 条");
        output.WriteLine($"计划 {plans.Items.Count} 个，历史 {history.Items.Count} 条，账户 {accounts.Accounts.Count} 个，路线完成记录 {routes} 条");
        // 错误原文可能带参数值，只写文件名
        foreach (var failure in plans.Failures.Concat(history.Failures).Take(20))
            output.WriteLine("读不进来：" + Path.GetFileName(failure.Path));
        Assert.Empty(plans.Failures);
    }

    /// <summary>本机的 config.json 用这个版本读一遍再写出来，列出丢掉或变了的设置（只写名字，不写值）</summary>
    [Fact]
    public void RealConfig_KeepsSettings()
    {
        var runtime = Environment.GetEnvironmentVariable("BGI_PREFLIGHT_RUNTIME");
        if (string.IsNullOrEmpty(runtime))
            return;
        var text = File.ReadAllText(Path.Combine(runtime, "User", "config.json"));
        var before = JObject.Parse(text);
        var config = System.Text.Json.JsonSerializer.Deserialize<AllConfig>(text, ConfigService.JsonOptions);
        var after = JObject.Parse(System.Text.Json.JsonSerializer.Serialize(config, ConfigService.JsonOptions));
        foreach (var value in before.Descendants().OfType<JValue>())
        {
            var kept = after.SelectToken(value.Path);
            if (kept is null)
                output.WriteLine("没有了：" + value.Path);
            else if (kept is not JValue now || !JToken.DeepEquals(now, value) && now.ToString() != value.ToString())
                output.WriteLine("变了：" + value.Path);
        }
        output.WriteLine($"设置 {before.Descendants().OfType<JValue>().Count()} 项读完");
    }

    /// <summary>计划目录：默认是运行目录里的，指定了副本就读副本</summary>
    private static string PuloniaDirectory(string runtime)
        => Environment.GetEnvironmentVariable("BGI_PREFLIGHT_PULONIA") is { Length: > 0 } copy ? copy : Path.Combine(runtime, "User", "Pulonia");

    /// <summary>一行一个节点，缩进表示上下级</summary>
    private void Print(PuloniaTaskPreparedTask task, int depth)
    {
        output.WriteLine($"{new string(' ', depth * 2)}{(task.IsEnabled ? "" : "（停用）")}{task.Name}{(task.Policy.StopAt is { } stop ? $"（到 {stop}）" : "")}{(task.Children.Count > 0 ? $"：{task.Children.Count} 个" : "")}");
        if (task.IsEnabled && depth < 5 && task.Children.Count <= 30)
            foreach (var child in task.Children)
                Print(child, depth + 1);
    }
}

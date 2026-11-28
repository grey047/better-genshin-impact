using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class EnemyApproachTests
{
    private static readonly Rect FarCenter = new(910, 400, 100, 5);

    [Fact]
    public void Approach_RequiresTwoFramesAndCenteredTargetBeforeMoving()
    {
        var tracker = new EnemyApproachTracker();
        Assert.Equal(EnemyApproachAction.Observe, tracker.Next([FarCenter], 1920, 1080).Action);
        Assert.Equal(EnemyApproachAction.Forward, tracker.Next([FarCenter], 1920, 1080).Action);
        var offset = new EnemyApproachTracker();
        Assert.Equal(EnemyApproachAction.Turn, offset.Next([new(1300, 400, 100, 5)], 1920, 1080).Action);
        Assert.Equal(0, offset.ForwardMilliseconds);
    }

    [Fact]
    public void Approach_DoesNotWalkTowardUiOrMissingTargetAndBoundsSearch()
    {
        var tracker = new EnemyApproachTracker();
        Rect[] ui = [new(600, 70, 500, 10), new(50, 450, 100, 5), new(1700, 400, 100, 5), new(900, 400, 3, 5)];
        for (var i = 0; i < 4; i++)
            Assert.Equal(EnemyApproachAction.Turn, tracker.Next(ui, 1920, 1080).Action);
        Assert.Equal(EnemyApproachAction.Stop, tracker.Next([], 1920, 1080).Action);
        Assert.False(tracker.SeenTarget);
        Assert.Equal(0, tracker.ForwardMilliseconds);
    }

    [Fact]
    public void Approach_ReconfirmsAfterLossAndCapsForwardBudget()
    {
        var tracker = new EnemyApproachTracker();
        tracker.Next([FarCenter], 1920, 1080);
        tracker.Next([], 1920, 1080);
        Assert.Equal(EnemyApproachAction.Observe, tracker.Next([FarCenter], 1920, 1080).Action);
        for (var i = 0; i < 4; i++)
            Assert.Equal(new EnemyApproachStep(EnemyApproachAction.Forward, 150), tracker.Next([FarCenter], 1920, 1080));
        Assert.Equal(600, tracker.ForwardMilliseconds);
        Assert.Equal(EnemyApproachAction.Stop, tracker.Next([FarCenter], 1920, 1080).Action);
    }

    [Theory]
    [InlineData(1920, 1080, 910, 400, 100, 8)]
    [InlineData(3840, 2160, 1820, 800, 200, 16)]
    public void Approach_CloseBarHeuristicDoesNotKeepWalking(int width, int height, int x, int y, int w, int h)
    {
        Assert.Equal(EnemyApproachAction.Stop, new EnemyApproachTracker().Next([new(x, y, w, h)], width, height).Action);
    }

    [Theory]
    [InlineData("approach(1.5)")]
    [InlineData("接近(0.5)")]
    public void Approach_UsesRealCombatParser(string command)
    {
        var script = CombatScriptParser.ParseContext("薇斯纳 " + command + ", attack(0.1)");
        Assert.Equal(Method.Approach, script.CombatCommands[0].Method);
        Assert.All(script.CombatCommands, action => Assert.Equal("薇斯纳", action.Name));
    }

    [Theory]
    [InlineData("approach")]
    [InlineData("approach(-1)")]
    [InlineData("approach(0)")]
    [InlineData("approach(4)")]
    [InlineData("approach(NaN)")]
    [InlineData("approach(Infinity)")]
    public void Approach_RejectsInvalidTimeBudgets(string command)
    {
        Assert.ThrowsAny<Exception>(() => new CombatCommand("薇斯纳", command));
    }

    [Fact]
    public void LocalStrategy_HasSingleShieldNoBurstAndUninterruptedVesnaCombo()
    {
        // 隔离构建输出可位于E盘；从显式源码根读取同一真实策略，避免依赖bin目录位置。
        var root = new DirectoryInfo(Environment.GetEnvironmentVariable("BETTERGI_TEST_SOURCE_ROOT") ?? AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "BetterGenshinImpact.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root.FullName, "BetterGenshinImpact", "User", "AutoFight", "群友分享", "万能战斗策略（萌新推荐）.txt");
        var commands = CombatScriptParser.Parse(path).CombatCommands;
        var shields = commands.Where(c => c.Name == "钟离").ToList();
        Assert.Equal(2, shields.Count);
        Assert.Equal(Method.Skill, shields[0].Method);
        Assert.Contains("hold", shields[0].Args!);
        Assert.Contains("fast", shields[0].Args!);
        Assert.Equal(Method.Wait, shields[1].Method);
        var start = commands.FindIndex(c => c.Name == "薇斯纳");
        var end = commands.FindLastIndex(c => c.Name == "薇斯纳");
        var combo = commands.GetRange(start, end - start + 1);
        Assert.All(combo, c => Assert.Equal("薇斯纳", c.Name));
        Assert.Equal(Method.Approach, combo[0].Method);
        Assert.Single(combo.Where(c => c.Method == Method.Approach));
        Assert.DoesNotContain(combo, c => c.Method == Method.W || c.Method == Method.Walk || c.Method == Method.KeyDown);
    }
}

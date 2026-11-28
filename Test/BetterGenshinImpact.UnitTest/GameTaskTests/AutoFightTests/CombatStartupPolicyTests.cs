using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>加载暗图、重试和连续挑战缓存的合同回归；不连接游戏或启动主程序。</summary>
public class CombatStartupPolicyTests
{
    [Theory]
    [InlineData("未知角色,钟离,未知角色,未知角色", 4, false)]
    [InlineData("七七,钟离,奥黛塔,八重神子", 4, true)]
    [InlineData("七七,钟离", 4, false)]
    [InlineData("七七,", 2, false)]
    [InlineData("七七, 未知角色 ", 2, false)]
    [InlineData("七七,钟离", 2, true)]
    [InlineData("七七", 1, true)]
    [InlineData("七七,七七", 2, true)]
    public void OnlyRecognizedSlotsCountAsInitialized(string names, int count, bool expected)
        => Assert.Equal(expected, CombatStartupPolicy.HasRecognizedTeam(names.Split(','), count));

    [Fact]
    public void EmptyExpectedTeamIsNotSuccess()
        => Assert.False(CombatStartupPolicy.HasRecognizedTeam([], 0));

    [Theory]
    [InlineData(0, false, null, false)]
    [InlineData(0, true, null, true)]
    [InlineData(4, false, null, true)]
    [InlineData(3, false, 4, false)]
    [InlineData(3, true, 4, true)]
    [InlineData(4, false, 4, true)]
    [InlineData(1, true, 2, true)]
    [InlineData(0, true, 1, true)]
    public void HudReadiness_HandlesLoadingAndNonFullParties(int count, bool arrow, int? expected, bool ready)
        => Assert.Equal(ready, CombatStartupPolicy.IsHudReady(count, arrow, expected));

    [Fact]
    public async Task IncompleteFrame_WaitsTwoSecondsThenUsesLaterRecognition()
    {
        var frames = new Queue<string[]>([
            ["未知角色", "钟离", "未知角色", "未知角色"],
            ["七七", "钟离", "奥黛塔", "八重神子"]]);
        var waits = new List<int>();
        var discarded = new List<string[]>();
        var answer = await CombatStartupPolicy.RecognizeAsync(() => frames.Dequeue(),
            names => CombatStartupPolicy.HasRecognizedTeam(names, 4), discarded.Add,
            (ms, _) => { waits.Add(ms); return Task.CompletedTask; }, CancellationToken.None);
        Assert.Equal(new[] { 2000 }, waits);
        Assert.Single(discarded);
        Assert.Equal("未知角色", discarded[0][0]);
        Assert.Equal("七七", answer[0]);
    }

    [Fact]
    public async Task PersistentUnknown_HasFiniteAttemptsAndDiscardsEveryFailure()
    {
        int attempts = 0, disposals = 0;
        var waits = new List<int>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CombatStartupPolicy.RecognizeAsync(
            () => ++attempts, _ => false, _ => disposals++,
            (ms, _) => { waits.Add(ms); return Task.CompletedTask; }, CancellationToken.None));
        Assert.Equal(5, attempts);
        Assert.Equal(5, disposals);
        Assert.Equal(new[] { 2000, 2000, 2000, 2000 }, waits);
    }

    [Fact]
    public async Task CancellationDuringWait_DoesNotRecognizeOrReturnAnotherFrame()
    {
        using var cts = new CancellationTokenSource();
        int attempts = 0, discarded = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CombatStartupPolicy.RecognizeAsync(
            () => ++attempts, _ => false, _ => discarded++, async (_, token) =>
            {
                cts.Cancel();
                await Task.Delay(1, token);
            }, cts.Token));
        Assert.Equal(1, attempts);
        Assert.Equal(1, discarded);
    }

    [Fact]
    public async Task CancellationAfterCapture_DiscardsEvenAnOtherwiseValidResult()
    {
        using var cts = new CancellationTokenSource();
        int discarded = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CombatStartupPolicy.RecognizeAsync(
            () => { cts.Cancel(); return 1; }, _ => true, _ => discarded++,
            (_, _) => Task.CompletedTask, cts.Token));
        Assert.Equal(1, discarded);
    }

    [Fact]
    public async Task LoadingGate_WaitsBeforeLookingAndRequiresStableHud()
    {
        var observations = new Queue<bool>([false, true, false, true, true]);
        var waits = new List<int>();
        await CombatStartupPolicy.WaitForHudAsync(() =>
        {
            Assert.NotEmpty(waits);
            Assert.Equal(2000, waits[0]);
            return observations.Dequeue();
        }, (ms, _) => { waits.Add(ms); return Task.CompletedTask; }, CancellationToken.None);
        Assert.Empty(observations);
        Assert.Equal(new[] { 2000, 250, 250, 250, 250 }, waits);
    }

    [Fact]
    public async Task MissingHud_TimesOutWithoutStartingCombat()
    {
        int observations = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => CombatStartupPolicy.WaitForHudAsync(
            () => { observations++; return false; }, (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.Equal(20, observations);
    }

    [Fact]
    public async Task CancelledLoading_DoesNotReadHud()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CombatStartupPolicy.WaitForHudAsync(
            () => throw new Exception("must not observe"), (_, _) => Task.CompletedTask, cts.Token));
    }

    /// <summary>代表已经确认的四人，不包含技能或令牌对象。</summary>
    private static CombatTeamSnapshot Team()
        => new(["七七", "钟离", "奥黛塔", "八重神子"],
            [new Rect(1, 1, 10, 10), new Rect(1, 20, 10, 10), new Rect(1, 40, 10, 10), new Rect(1, 60, 10, 10)], false, false, 1);

    [Fact]
    public void FourContinuousRounds_OnlyOneRecognition_SelectionInvalidates()
    {
        var session = new CombatTeamSession();
        var runtime = new object();
        int recognitions = 0;
        for (int round = 0; round < 4; round++)
        {
            if (!session.TryGet(runtime, out _))
            {
                recognitions++;
                session.Remember(runtime, Team());
            }
        }
        Assert.Equal(1, recognitions);
        session.Invalidate();
        Assert.False(session.TryGet(runtime, out _));
    }

    [Fact]
    public void NewRunOrRuntime_CannotUseEarlierRoster()
    {
        var session = new CombatTeamSession();
        var firstRuntime = new object();
        session.Remember(firstRuntime, Team());
        Assert.False(session.TryGet(new object(), out _));
        Assert.False(session.TryGet(firstRuntime, out _));
        Assert.False(new CombatTeamSession().TryGet(firstRuntime, out _));
    }

    [Fact]
    public void SnapshotCopiesInput_AndRejectsUnknownTeam()
    {
        var names = new[] { "七七", "钟离" };
        var rects = new[] { new Rect(1, 1, 10, 10), new Rect(1, 20, 10, 10) };
        var snapshot = new CombatTeamSnapshot(names, rects, true, true, 2);
        names[0] = "未知角色";
        rects[0] = default;
        Assert.Equal("七七", snapshot.Names[0]);
        Assert.Equal(10, snapshot.IndexRects[0].Width);
        Assert.Throws<ArgumentException>(() => new CombatTeamSnapshot(names, rects, true, true, 2));
    }

    [Fact]
    public void RuntimeSessionIsNotSerializedIntoUserParameters()
    {
        // 避开读取应用全局配置的旧构造函数；这里只验证两个序列化器的运行时字段边界。
        var param = (AutoFightParam)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AutoFightParam));
        param.TeamSession = new CombatTeamSession();
        Assert.DoesNotContain("TeamSession", System.Text.Json.JsonSerializer.Serialize(param));
        Assert.DoesNotContain("TeamSession", Newtonsoft.Json.JsonConvert.SerializeObject(param));
    }
}

using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.AutoStygianOnslaught;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.UnitTest.CoreTests.RecognitionTests.OCRTests;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>复现结算页自动消失与领奖大厅承接，包含真实试跑截图的 OCR 回放。</summary>
[Collection("Init Collection")]
public class StygianBattleCompletionTests(PaddleFixture paddle)
{
    private static Task NextFrame(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }

    [Fact]
    public async Task ConfirmedVictory_AlreadyInLobby_DoesNotWaitOrClick()
    {
        await StygianBattleCompletion.WaitForRewardLobbyAsync(StygianState.BattleResultWin,
            () => StygianState.DomainLobby,
            () => throw new Exception("已回大厅不应再点返回"),
            _ => throw new Exception("已回大厅不应等待120秒"), CancellationToken.None);
    }

    [Fact]
    public async Task VictoryScreenThenLobby_DismissesOnlyOnce()
    {
        var observations = new Queue<StygianState>([StygianState.BattleResultWin,
            StygianState.BattleResultWin, StygianState.Unknown, StygianState.DomainLobby]);
        var clicks = 0;
        await StygianBattleCompletion.WaitForRewardLobbyAsync(StygianState.BattleResultWin,
            () => observations.Dequeue(), () => { clicks++; return Task.CompletedTask; },
            NextFrame, CancellationToken.None);
        Assert.Equal(1, clicks);
        Assert.Empty(observations);
    }

    [Theory]
    [InlineData(StygianState.Unknown)]
    [InlineData(StygianState.BattleResultLose)]
    [InlineData(StygianState.DomainLobby)]
    public async Task LobbyWithoutThisRoundsVictory_CannotStartReward(StygianState result)
    {
        var observed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => StygianBattleCompletion.WaitForRewardLobbyAsync(result,
            () => { observed = true; return StygianState.DomainLobby; },
            () => Task.CompletedTask, NextFrame, CancellationToken.None));
        Assert.False(observed);
    }

    [Fact]
    public async Task UnknownTransition_IsBoundedAndDoesNotMeanVictory()
    {
        var samples = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => StygianBattleCompletion.WaitForRewardLobbyAsync(StygianState.BattleResultWin,
            () => { samples++; return StygianState.Unknown; }, () => throw new Exception("未知界面不应点击"),
            NextFrame, CancellationToken.None, maxObservations: 3));
        Assert.Equal(3, samples);
    }

    [Theory]
    [InlineData(StygianState.BattleResultLose)]
    [InlineData(StygianState.BossSelect)]
    public async Task ContradictoryResult_StopsBeforeReward(StygianState observed)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => StygianBattleCompletion.WaitForRewardLobbyAsync(StygianState.BattleResultWin,
            () => observed, () => throw new Exception("失败界面不能当胜利点击"), NextFrame, CancellationToken.None));
    }

    [Fact]
    public async Task ExternalCancellation_DoesNotAcceptEvenAnAvailableLobby()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StygianBattleCompletion.WaitForRewardLobbyAsync(StygianState.BattleResultWin,
            () => throw new Exception("取消后不应继续观察"), () => Task.CompletedTask, NextFrame, cts.Token));
    }

    [Theory]
    [InlineData("victory.png", StygianState.BattleResultWin, false)]
    [InlineData("lobby.png", StygianState.Unknown, true)]
    [InlineData("battle.png", StygianState.Unknown, false)]
    public void RecordedFrames_KeepVictorySeparateFromLobby(string name, StygianState expected, bool isLobby)
    {
        using var frame = new ImageRegion(new Mat(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AutoStygian", name)), 0, 0);
        // 直接使用同一发行包模板及原生匹配器；跳过会启动应用宿主的JSON加载器静态日志依赖。
        var cancel = Template("btn_white_cancel.png", true);
        var confirm = Template("btn_white_confirm.png", true);
        var disorder = Template("leyline_disorder_icon.png", false, new Rect(0, 0, 200, 200));
        var inventory = Template("inventory.png", false, new Rect(frame.Width * 3 / 4, 0, frame.Width / 4, 100));
        try
        {
            Assert.Equal(expected, StygianBattleCompletion.RecognizeResult(frame, paddle.Get(), cancel, confirm));
            Assert.Equal(isLobby, StygianBattleCompletion.IsLobby(frame, disorder, inventory));
        }
        finally
        {
            foreach (var template in new[] { cancel, confirm, disorder, inventory })
            {
                template.TemplateImageMat?.Dispose();
                template.TemplateImageGreyMat?.Dispose();
            }
        }
    }
    /// <summary>测试只替换资源装载，不替换原生模板匹配或OCR。</summary>
    private static RecognitionObject Template(string file, bool color, Rect roi = default) => new RecognitionObject
    {
        Name = file,
        RecognitionType = RecognitionTypes.TemplateMatch,
        TemplateImageMat = new Mat(Path.Combine(AppContext.BaseDirectory, "GameTask", "Common", "Element", "Assets", "1920x1080", file)),
        Use3Channels = color,
        RegionOfInterest = roi,
        DrawOnWindow = false,
    }.InitTemplate();
}

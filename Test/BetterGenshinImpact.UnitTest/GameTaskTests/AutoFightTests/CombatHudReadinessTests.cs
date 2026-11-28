using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>真实幽境画面的角色栏回放；只替换会启动应用的模板装载，不替换原生匹配器。</summary>
[Collection("Init Collection")]
public class CombatHudReadinessTests
{
    [Theory]
    [InlineData("battle.png", true)]
    // 奖励大厅仅显示旅行者，不应当作四人战斗队就绪。
    [InlineData("lobby.png", false)]
    [InlineData("victory.png", false)]
    public void RecordedHud_IsIndependentOfPaimonOrInventory(string file, bool expected)
    {
        using var frame = new ImageRegion(new Mat(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "AutoStygian", file)), 0, 0);
        Assert.Equal(expected, ReadHud(frame));
    }

    [Fact]
    public async Task DarkTransitionThenRecordedBattle_RechecksAfterLoadingDelay()
    {
        // 本次原生失败裁剪亮度24..36；这里构造均匀暗画面，未修改或伪装原截图。
        using var dark = new ImageRegion(new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(30)), 0, 0);
        using var battle = new ImageRegion(new Mat(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "AutoStygian", "battle.png")), 0, 0);
        var samples = new Queue<ImageRegion>([dark, battle, battle]);
        var waits = new List<int>();
        await CombatStartupPolicy.WaitForHudAsync(() => ReadHud(samples.Dequeue()),
            (ms, _) => { waits.Add(ms); return Task.CompletedTask; }, CancellationToken.None);
        Assert.Empty(samples);
        Assert.Equal(new[] { 2000, 250, 250 }, waits);
    }

    /// <summary>沿用Recognition.json的模板、ROI及出战箭头二值阈值。</summary>
    private static bool ReadHud(ImageRegion frame)
    {
        Assert.Equal(1920, frame.Width);
        Assert.Equal(1080, frame.Height);
        var indices = Enumerable.Range(1, 4)
            .Select(i => Template($"index_{i}.png", new Rect(frame.Width - 65, 155, 35, 600))).ToArray();
        var arrow = Template("current_avatar_threshold.png", new Rect(frame.Width - 240, 155, 210, 600), true);
        try
        {
            var count = indices.Count(template => frame.Find(template).IsExist());
            return CombatStartupPolicy.IsHudReady(count, frame.Find(arrow).IsExist(), 4);
        }
        finally
        {
            foreach (var template in indices.Append(arrow))
            {
                template.TemplateImageMat?.Dispose();
                template.TemplateImageGreyMat?.Dispose();
            }
        }
    }

    /// <summary>离线加载同一发行包模板，不初始化WPF应用或真实游戏窗口。</summary>
    private static RecognitionObject Template(string name, Rect roi, bool binary = false) => new RecognitionObject
    {
        Name = name,
        RecognitionType = RecognitionTypes.TemplateMatch,
        TemplateImageMat = new Mat(Path.Combine(AppContext.BaseDirectory, "GameTask", "Common", "Element", "Assets", "1920x1080", name)),
        RegionOfInterest = roi,
        UseBinaryMatch = binary,
        BinaryThreshold = 200,
        DrawOnWindow = false,
    }.InitTemplate();
}

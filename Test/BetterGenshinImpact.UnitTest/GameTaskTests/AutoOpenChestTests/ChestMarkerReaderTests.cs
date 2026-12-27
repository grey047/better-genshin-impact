using System.IO;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.AutoOpenChest;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.UnitTest.CoreTests.RecognitionTests.OCRTests;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoOpenChestTests;

/// <summary>
/// 找宝箱图标、读距离、认宝箱的 F 提示。样本取自实际截图，只裁出图标附近一小块。
/// </summary>
[Collection("Init Collection")]
public class ChestMarkerReaderTests(PaddleFixture paddle)
{
    /// <summary>把样本放到 1080p 画面里指定的位置。</summary>
    private static ImageRegion Screen(string name, int x, int y)
    {
        using var crop = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ChestMarker", name));
        var screen = new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(90));
        using var place = new Mat(screen, new Rect(x, y, crop.Width, crop.Height));
        crop.CopyTo(place);
        return new ImageRegion(screen, 0, 0);
    }

    [Theory]
    [InlineData("six-meters-beach.png", 1108, 307, 6)]
    [InlineData("six-meters-grass.png", 775, 134, 6)]
    // 贴在屏幕右边作方向指示，没有距离
    [InlineData("edge-arrow.png", 1464, 400, null)]
    public void ReadsMarkerAndDistance(string file, int x, int y, int? meters)
    {
        using var screen = Screen(file, x, y);
        Assert.True(AutoOpenChestTask.SeesChest(screen));
        var marker = Assert.Single(ChestMarkerReader.FindAll(screen, paddle.Get()));
        Assert.Equal(meters, marker.DistanceMeters);
        // 图标中心在样本里的位置都是 (80, 40) 左右
        Assert.InRange(marker.X, x + 76, x + 85);
        Assert.InRange(marker.Y, y + 36, y + 45);
        Assert.Equal(marker, ChestMarkerReader.Find(screen, paddle.Get()));
    }

    [Fact]
    public void PlainScreenHasNoChest()
    {
        using var screen = new ImageRegion(new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(90)), 0, 0);
        Assert.False(AutoOpenChestTask.SeesChest(screen));
        Assert.Empty(ChestMarkerReader.FindAll(screen, paddle.Get()));
    }

    [Fact]
    public void ChestPromptIsFoundInTheList()
    {
        using var screen = Screen("chest-prompt.png", 1080, 400);
        using var prompt = screen.Find(RecognitionAssets.Get("AutoOpenChest", "ChestFIcon", screen));
        Assert.False(prompt.IsEmpty());
    }

    [Theory]
    [InlineData("4m", 4)]
    [InlineData("12 m", 12)]
    [InlineData("1rn", 1)]
    [InlineData("0m", 0)]
    [InlineData("", null)]
    [InlineData("m", null)]
    [InlineData("1.2km", null)]
    public void ParseDistanceReadsMetersUnderIcon(string text, int? expected)
    {
        Assert.Equal(expected, ChestMarkerReader.ParseDistance(text));
    }
}

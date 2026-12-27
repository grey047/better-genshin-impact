using System.IO;
using BetterGenshinImpact.GameTask.AutoPathing;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>
/// 从队伍栏看人是不是在空中。样本取自手动游玩录像，只裁出名字、头像和编号框（1080p 画面从 1690,200 开始的一块）。
/// </summary>
public class FootingReaderTests
{
    /// <summary>把样本放回 1080p 画面里原来的位置。</summary>
    private static Mat Screen(string name)
    {
        using var crop = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Footing", name));
        var screen = new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(90));
        using var place = new Mat(screen, new Rect(1690, 200, crop.Width, crop.Height));
        crop.CopyTo(place);
        return screen;
    }

    [Theory]
    [InlineData("falling-dark.png", true)]
    [InlineData("falling-bright.png", true)]
    [InlineData("gliding.png", true)]
    [InlineData("standing-dark.png", false)]
    [InlineData("standing-bright.png", false)]
    public void ReadsPartyNames(string file, bool dimmed)
    {
        using var screen = Screen(file);
        Assert.Equal(dimmed, FootingReader.AreOthersDimmed(screen));
    }

    [Theory]
    [InlineData("falling-bright.png", true)]
    [InlineData("standing-bright.png", false)]
    public void WorksAtOtherCaptureSizes(string file, bool dimmed)
    {
        using var screen = Screen(file);
        foreach (var size in new[] { new Size(1600, 900), new Size(2560, 1440) })
        {
            using var resized = new Mat();
            Cv2.Resize(screen, resized, size, 0, 0, InterpolationFlags.Area);
            Assert.Equal(dimmed, FootingReader.AreOthersDimmed(resized));
        }
    }

    /// <summary>没有队伍栏（过场、菜单、雪地）：看不出来</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(250)]
    public void NoPartyList_IsUnknown(int level)
    {
        using var screen = new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(level));
        Assert.Null(FootingReader.AreOthersDimmed(screen));
    }
}

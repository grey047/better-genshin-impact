using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>
/// 游泳图标：右下角小方格里最大一块黄色要够大。2026-12-20 查战斗存图：真图标 41～45 个像素，亮着的大招图标金边 2～9 个
/// </summary>
public class SwimIconTests
{
    /// <summary>1080p 灰画面，在小方格左上角涂一块 宽×高 的游泳图标黄色（BGR）</summary>
    private static Mat Screen(int width, int height)
    {
        var screen = new Mat(new Size(1920, 1080), MatType.CV_8UC3, Scalar.All(60));
        if (width > 0 && height > 0)
        {
            screen[new Rect(1819, 1025, width, height)].SetTo(new Scalar(41, 228, 248));
        }

        return screen;
    }

    [Theory]
    [InlineData(9, 5, true)] // 45 个像素：真图标
    [InlineData(7, 6, true)] // 42 个
    [InlineData(3, 3, false)] // 9 个：大招图标的金边
    [InlineData(2, 1, false)] // 2 个
    [InlineData(0, 0, false)]
    public void ByArea(int width, int height, bool visible)
    {
        using var screen = Screen(width, height);
        using var region = new ImageRegion(screen.Clone(), 0, 0);
        Assert.Equal(visible, SwimIcon.IsVisible(region));
    }

    [Fact]
    public void ScatteredDots_AreNotIcon()
    {
        using var screen = Screen(0, 0);
        // 不相连的黄点加起来够多，但没有一块够大
        for (var x = 0; x < 9; x += 2)
        {
            for (var y = 0; y < 11; y += 2)
            {
                screen.Set(1025 + y, 1819 + x, new Vec3b(41, 228, 248));
            }
        }

        using var region = new ImageRegion(screen.Clone(), 0, 0);
        Assert.False(SwimIcon.IsVisible(region));
    }
}

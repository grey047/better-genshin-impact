using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.Common.Job;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

/// <summary>掉落物光柱"切块再看一遍"的切法、坐标换算和去重</summary>
public class PickupZoomTests
{
    /// <summary>切块都在画面内，合起来盖住整个画面（不同分辨率都要成立）</summary>
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(1280, 720)]
    public void Tiles_ShouldStayInsideAndCoverTheWholePicture(int width, int height)
    {
        var tiles = PickupZoom.Tiles(width, height);

        Assert.All(tiles, t => Assert.True(t.Left >= 0 && t.Top >= 0 && t.Right <= width && t.Bottom <= height));
        for (var x = 0; x < width; x += 40)
        {
            for (var y = 0; y < height; y += 40)
            {
                Assert.Contains(tiles, t => t.Contains(new Point(x, y)));
            }
        }
    }

    /// <summary>块内坐标换回整张画面的坐标；贴着块的内侧边缘、被切断的不要，贴着画面边缘的保留</summary>
    [Fact]
    public void ToFullImage_ShouldShiftBoxes_AndDropThoseCutByInnerEdges()
    {
        var tile = new Rect(640, 360, 1280, 720);
        BgiYoloDetection inside = new("drops", 0.6f, new Rect(100, 50, 20, 80));
        BgiYoloDetection cutOnLeft = new("drops", 0.6f, new Rect(1, 50, 20, 80));
        BgiYoloDetection cutOnTop = new("drops", 0.6f, new Rect(100, 0, 20, 80));
        BgiYoloDetection atScreenBottom = new("drops", 0.6f, new Rect(300, 640, 20, 80));

        var boxes = PickupZoom.ToFullImage([inside, cutOnLeft, cutOnTop, atScreenBottom], tile, 1920, 1080).ToList();

        Assert.Equal([new Rect(740, 410, 20, 80), new Rect(940, 1000, 20, 80)], boxes.Select(b => b.Rect));
    }

    /// <summary>同一根光柱在两块里长短不一也只留一个（把握大的）；旁边挨着的另一根要留下</summary>
    [Fact]
    public void Merge_ShouldKeepOneBoxPerPillar()
    {
        BgiYoloDetection whole = new("drops", 0.7f, new Rect(600, 270, 22, 100));
        BgiYoloDetection lowerHalf = new("drops", 0.5f, new Rect(601, 320, 20, 50));
        BgiYoloDetection neighbour = new("drops", 0.4f, new Rect(618, 275, 22, 100));

        Assert.Equal([whole, neighbour], PickupZoom.Merge([lowerHalf, neighbour, whole]));
    }

    /// <summary>判断"整张画面没有目标"和候选过滤用同一套规则：技能图标上的框、别的类别不算目标</summary>
    [Fact]
    public void HasTarget_ShouldFollowTheSameRulesAsTheFilter()
    {
        var filter = new ScanPickTargetFilter(includeOre: false);
        BgiYoloDetection onSkillIcon = new("drops", 0.6f, new Rect(1764, 900, 20, 80));
        BgiYoloDetection healthBar = new("health bar", 0.9f, new Rect(900, 200, 100, 10));
        BgiYoloDetection pillar = new("drops", 0.5f, new Rect(620, 280, 20, 100));

        Assert.False(filter.HasTarget([onSkillIcon, healthBar], 1920, 1080));
        Assert.True(filter.HasTarget([onSkillIcon, pillar], 1920, 1080));
    }
}

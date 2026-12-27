using System.IO;
using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoLeyLineOutcropTests;

/// <summary>
/// 开启地脉花的走位判定：小地图上的花在哪 → 转向、贴近、从花上退下来。
/// 小地图取自实际战斗截图（1080p，只裁小地图）。
/// </summary>
public class LeyLineOpenApproachTests
{
    /// <summary>读一张小地图样本。</summary>
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LeyLineOpen", name));

    [Theory]
    [InlineData("blue-behind.png", 2.25, 0)]
    [InlineData("blue-on-top.png", 0.25, -0.25)]
    [InlineData("gold-after-fight.png", 2, 2.75)]
    [InlineData("blue-far.png", -1.75, 12.25)]
    public void LocateFindsBloomIconAroundPlayer(string file, double dx, double dy)
    {
        using var miniMap = Load(file);
        var bloom = LeyLineOpenApproach.Locate(miniMap);
        Assert.NotNull(bloom);
        Assert.InRange(bloom.Value.Dx, dx - 0.5, dx + 0.5);
        Assert.InRange(bloom.Value.Dy, dy - 0.5, dy + 0.5);
    }

    [Theory]
    // 挑战开始后图标消失
    [InlineData("started.png")]
    // 旁边二十多像素外的首领图标不能当成花
    [InlineData("boss-icon.png")]
    public void LocateReturnsNullWithoutBloomNearby(string file)
    {
        using var miniMap = Load(file);
        Assert.Null(LeyLineOpenApproach.Locate(miniMap));
    }

    [Fact]
    public void LocateIsIndependentOfCaptureScale()
    {
        // 游戏窗口不是 1080p 时，小地图裁出来的尺寸也不同
        using var miniMap = Load("gold-after-fight.png");
        using var smaller = new Mat();
        Cv2.Resize(miniMap, smaller, new Size(170, 170), 0, 0, InterpolationFlags.Area);
        var bloom = LeyLineOpenApproach.Locate(smaller);
        Assert.NotNull(bloom);
        Assert.InRange(bloom.Value.Dx, 1, 3);
        Assert.InRange(bloom.Value.Dy, 1.75, 3.75);
    }

    [Fact]
    public void BloomBehindPlayerTurnsFirst()
    {
        // 2026-12-14 05:07:37：人走过了头，镜头朝西（199.5°），花在东边
        using var miniMap = Load("blue-behind.png");
        Assert.Equal(LeyLineOpenStep.Turn, LeyLineOpenApproach.Decide(LeyLineOpenApproach.Locate(miniMap), 199.5));
    }

    [Fact]
    public void BloomAheadCreeps()
    {
        var ahead = new LeyLineBloomOffset(2.5, 0);
        Assert.Equal(LeyLineOpenStep.Creep, LeyLineOpenApproach.Decide(ahead, 10));
        // 0° 两侧的角度差不能算成 350°
        Assert.Equal(LeyLineOpenStep.Creep, LeyLineOpenApproach.Decide(ahead, 352));
        // 读不出朝向时也往前凑
        Assert.Equal(LeyLineOpenStep.Creep, LeyLineOpenApproach.Decide(ahead, null));
    }

    [Fact]
    public void StandingInTheMiddleStepsOff()
    {
        using var miniMap = Load("blue-on-top.png");
        Assert.Equal(LeyLineOpenStep.StepOff, LeyLineOpenApproach.Decide(LeyLineOpenApproach.Locate(miniMap), 90));
    }

    [Fact]
    public void NoIconSearches()
    {
        Assert.Equal(LeyLineOpenStep.Search, LeyLineOpenApproach.Decide(null, 90));
    }

    [Fact]
    public void BearingIsClockwiseFromEast()
    {
        Assert.Equal(0, new LeyLineBloomOffset(3, 0).Bearing, 3);
        Assert.Equal(90, new LeyLineBloomOffset(0, 3).Bearing, 3);
        Assert.Equal(180, new LeyLineBloomOffset(-3, 0).Bearing, 3);
        Assert.Equal(270, new LeyLineBloomOffset(0, -3).Bearing, 3);
    }

    [Fact]
    public void StepsGetShorterNearTheBloom()
    {
        Assert.True(LeyLineOpenApproach.StepMilliseconds(new LeyLineBloomOffset(2, 1)) < LeyLineOpenApproach.StepMilliseconds(new LeyLineBloomOffset(0, 12)));
    }
}

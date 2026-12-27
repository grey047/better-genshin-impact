using BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>认不出位置时推人在哪</summary>
public class WalkEstimatorTests
{
    /// <summary>从来没认出来过就没有地方可以推</summary>
    [Fact]
    public void Advance_WithoutStart_StaysUnknown()
    {
        var estimator = new WalkEstimator();

        estimator.Advance(0, 1);

        Assert.Null(estimator.Position);
        Assert.False(estimator.IsEstimated);
    }

    /// <summary>朝镜头的方向推：0 度向东是 x 变大，90 度向南是 y 变大；没按前进键就不动</summary>
    [Theory]
    [InlineData(0, 2, 109.2, 50)]
    [InlineData(90, 2, 100, 59.2)]
    [InlineData(180, 1, 95.4, 50)]
    [InlineData(30, 0, 100, 50)]
    public void Advance_FollowsCamera(double heading, double seconds, double x, double y)
    {
        var estimator = new WalkEstimator();
        estimator.Set(new MapPoint(100, 50));

        estimator.Advance(heading, seconds);

        Assert.True(estimator.IsEstimated);
        Assert.True(estimator.Position!.Value.DistanceTo(new MapPoint(x, y)) < 0.01);
    }

    /// <summary>认出真位置就从真位置重新推</summary>
    [Fact]
    public void Set_ReplacesEstimate()
    {
        var estimator = new WalkEstimator();
        estimator.Set(new MapPoint(0, 0));
        estimator.Advance(0, 5);

        estimator.Set(new MapPoint(20, 3));

        Assert.False(estimator.IsEstimated);
        Assert.Equal(new MapPoint(20, 3), estimator.Position);
    }
}

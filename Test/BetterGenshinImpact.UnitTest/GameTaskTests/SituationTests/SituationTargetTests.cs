using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Situation;
using Newtonsoft.Json;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SituationTests;

/// <summary>发给 4b 的"下一个点"：在镜头哪边、多远，和发出去的字段名</summary>
public class SituationTargetTests
{
    /// <summary>
    /// 地图图像上往右是 0 度、往下是 90 度；游戏坐标两个轴都和图像相反，所以图像上往右的点游戏 X 更小
    /// </summary>
    [Theory]
    [InlineData(-10, 0, 0, 0, 10)]
    [InlineData(-10, 0, -30, 30, 10)]
    [InlineData(-10, 0, 40, -40, 10)]
    [InlineData(0, -23, 0, 90, 23)]
    [InlineData(0, -23, 350, 100, 23)]
    [InlineData(0, 5, 10, -100, 5)]
    public void SideAndDistance(double goalX, double goalY, double camera, int degrees, int meters)
    {
        var target = SituationTarget.From(new MapPoint(100, 200), camera, new MapPoint(100 + goalX, 200 + goalY));
        Assert.Equal(new SituationTarget(degrees, meters), target);
    }

    /// <summary>正后方是 180 度</summary>
    [Fact]
    public void Behind_IsHalfTurn()
    {
        var target = SituationTarget.From(new MapPoint(0, 0), 0, new MapPoint(8, 0));
        Assert.Equal(180, System.Math.Abs(target.Degrees));
        Assert.Equal(8, target.Meters);
    }

    /// <summary>读不到的不发：状态、判定、下一个点都没有时，字段也没有</summary>
    [Fact]
    public void Request_OmitsWhatIsUnknown()
    {
        var empty = JsonConvert.SerializeObject(new SituationRequest { Task = "farm", Phase = "travel" });
        Assert.DoesNotContain("state", empty);
        Assert.DoesNotContain("judgment", empty);
        Assert.DoesNotContain("target", empty);

        var full = JsonConvert.SerializeObject(new SituationRequest
        {
            Task = "farm", Phase = "travel", State = "climbing", Judgment = "stuck", Target = new SituationTarget(-10, 23),
        });
        Assert.Contains("\"state\":\"climbing\"", full);
        Assert.Contains("\"judgment\":\"stuck\"", full);
        Assert.Contains("\"target\":{\"deg\":-10,\"m\":23}", full);
    }
}

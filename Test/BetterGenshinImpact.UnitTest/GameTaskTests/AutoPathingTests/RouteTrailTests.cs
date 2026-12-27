using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common.Job;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>原路退回记下的路（RouteTrail）：怎么记、绕的圈怎么去掉、倒着走经过哪些点</summary>
public class RouteTrailTests
{
    /// <summary>从 from 到 to 每隔约 1 米记一次</summary>
    private static void Walk(RouteTrail trail, MapPoint from, MapPoint to)
    {
        var n = (int)Math.Ceiling(from.DistanceTo(to));
        for (var i = 1; i <= n; i++)
        {
            trail.Add(new MapPoint(from.X + (to.X - from.X) * i / n, from.Y + (to.Y - from.Y) * i / n));
        }
    }

    /// <summary>直着走出去：倒着走一步回到离开的点</summary>
    [Fact]
    public void WayBack_Straight_GoesStraightToAnchor()
    {
        var trail = new RouteTrail(new MapPoint(0, 0));
        Walk(trail, new MapPoint(0, 0), new MapPoint(30, 0));

        Assert.Equal([new MapPoint(0, 0)], trail.WayBack());
        Assert.Equal(30, trail.Farthest, 1);
    }

    /// <summary>拐了个弯：先回到拐弯的地方，再回离开的点，不走斜线穿过去</summary>
    [Fact]
    public void WayBack_Corner_KeepsTheCorner()
    {
        var trail = new RouteTrail(new MapPoint(0, 0));
        Walk(trail, new MapPoint(0, 0), new MapPoint(20, 0));
        Walk(trail, new MapPoint(20, 0), new MapPoint(20, 20));

        var back = trail.WayBack();

        Assert.Equal(2, back.Count);
        Assert.True(back[0].DistanceTo(new MapPoint(20, 0)) < 4, $"拐弯点 {back[0]}");
        Assert.Equal(new MapPoint(0, 0), back[1]);
    }

    /// <summary>打架时绕了一圈又回到走过的地方：那一圈不要，倒着走不再绕</summary>
    [Fact]
    public void Add_BackToAnEarlierPoint_DropsTheLoop()
    {
        var trail = new RouteTrail(new MapPoint(0, 0));
        Walk(trail, new MapPoint(0, 0), new MapPoint(12, 0));
        Walk(trail, new MapPoint(12, 0), new MapPoint(16, 8));
        Walk(trail, new MapPoint(16, 8), new MapPoint(8, 10));
        Walk(trail, new MapPoint(8, 10), new MapPoint(11, 0));
        Walk(trail, new MapPoint(11, 0), new MapPoint(25, 0));

        Assert.All(trail.Points, p => Assert.True(Math.Abs(p.Y) < 3, $"还留着绕圈的点 {p}"));
        Assert.Equal([new MapPoint(0, 0)], trail.WayBack());
        Assert.True(trail.Farthest > 17, "最远到过的地方照样记着");
    }

    /// <summary>又走回了离开的点：没有要退回的</summary>
    [Fact]
    public void WayBack_BackAtAnchor_IsEmpty()
    {
        var trail = new RouteTrail(new MapPoint(0, 0));
        Walk(trail, new MapPoint(0, 0), new MapPoint(15, 0));
        Walk(trail, new MapPoint(15, 0), new MapPoint(1, 0));

        Assert.Single(trail.Points);
        Assert.Empty(trail.WayBack());
    }

    /// <summary>站着不动、来回抖一两米：不留点</summary>
    [Fact]
    public void Add_Jitter_KeepsNothing()
    {
        var trail = new RouteTrail(new MapPoint(0, 0));
        foreach (var p in new[] { new MapPoint(1, 0), new MapPoint(0, 1.5), new MapPoint(-1, -1), new MapPoint(2, 1) })
        {
            trail.Add(p);
        }

        Assert.Single(trail.Points);
    }
}

using System.IO;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>
/// 游戏里的小地图和自带地图颜色不一样的地方，靠上一次的位置就在旁边认出来。截图都只有小地图。
/// 层岩巨渊的矿坑（2026-12-16 的带路记录）：一半是蓝的，自带地图上是石头，粗匹配差一点不过线。
/// 整张发红、空着一块、蒙着雾（2026-12-23 的日常录像）：颜色差得更多，要比形状
/// </summary>
public class MiniMapNearPreviousTests
{
    /// <summary>带模板的地图，加载一次要几秒，几个用例共用</summary>
    private static readonly Lazy<TeyvatMapTest> Map = new(() => new TeyvatMapTest());

    /// <summary>上一次的位置就在旁边时认得出来，而且认得准</summary>
    /// <param name="name">小地图截图</param>
    /// <param name="lastX">上一次的位置</param>
    /// <param name="lastY">上一次的位置</param>
    /// <param name="x">真位置</param>
    /// <param name="y">真位置</param>
    [Theory]
    [InlineData("chasm-pit-edge", 1872.0, -869.0, 1868.2, -870.7)]
    [InlineData("chasm-pit-below", 1867.3, -858.4, 1865.5, -850.5)]
    public void NearPrevious_IsRecognized(string name, double lastX, double lastY, double x, double y)
    {
        var found = Locate(name, lastX, lastY);

        Assert.NotNull(found);
        Assert.InRange(found.Value.DistanceTo(new Point2f((float)x, (float)y)), 0, 2);
    }

    /// <summary>颜色差得太多时比形状，认出来的地方要对</summary>
    /// <param name="name">小地图截图</param>
    /// <param name="lastX">上一次的位置</param>
    /// <param name="lastY">上一次的位置</param>
    /// <param name="x">真位置</param>
    /// <param name="y">真位置</param>
    [Theory]
    [InlineData("alert-red", 518.0, 1846.0, 524.0, 1854.0)]
    [InlineData("blank-patch", 3750.0, -191.0, 3729.0, -188.0)]
    [InlineData("blue-fog", 9075.0, -1960.0, 9084.0, -1965.0)]
    public void DifferentColors_AreRecognizedByShape(string name, double lastX, double lastY, double x, double y)
    {
        var found = Locate(name, lastX, lastY);

        Assert.NotNull(found);
        Assert.InRange(found.Value.DistanceTo(new Point2f((float)x, (float)y)), 0, 2);
    }

    /// <summary>放大招的特写里没有小地图：能比的地方太少，不能碰巧像就算认出来</summary>
    [Fact]
    public void WithoutMiniMap_IsUnknown() => Assert.Null(Locate("no-minimap", -1732.0, 2944.0));

    /// <summary>形状再像也只在旁边找：上一次的位置离得远就认不出来</summary>
    [Fact]
    public void ShapeFarFromPrevious_IsUnknown() => Assert.Null(Locate("blank-patch", 3850.0, -191.0));

    /// <summary>上一次的位置离得远，还按原来的线：没把握就说认不出来</summary>
    [Fact]
    public void FarFromPrevious_IsStillUnknown() => Assert.Null(Locate("chasm-pit-edge", 1768.0, -870.0));

    /// <summary>从上一次的位置附近认一次，坐标都是游戏里的坐标；认不出来为空</summary>
    private static Point2f? Locate(string name, double lastX, double lastY)
    {
        using var miniMap = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MiniMap", $"{name}.png"));
        var last = Map.Value.ConvertGenshinMapCoordinatesToImageCoordinates(new Point2f((float)lastX, (float)lastY));
        var found = Map.Value.GetMiniMapPosition(miniMap, last.X, last.Y);
        return found == default ? null : Map.Value.ConvertImageCoordinatesToGenshinMapCoordinates(found);
    }
}

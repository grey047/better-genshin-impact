using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.AutoPathing.GuidedWalk;
using Newtonsoft.Json;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

/// <summary>带路：参数怎么读，和服务之间传什么</summary>
public class GuidedWalkTests
{
    /// <summary>写了的按写的来，没写的用默认值</summary>
    [Fact]
    public void Parse_ReadsValuesAndDefaults()
    {
        var options = GuidedWalkOptions.Parse("server=http://127.0.0.1:8022; mode=eyes ;seconds=60");

        Assert.Equal(new Uri("http://127.0.0.1:8022/step"), new Uri(options.Server, "step"));
        Assert.Equal(("eyes", 60, 3.0), (options.Mode, options.Seconds, options.ArriveMeters));
    }

    /// <summary>没写地址、写法不对、名字不认识都要报错，不能悄悄走下去</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("mode=eyes")]
    [InlineData("server=http://127.0.0.1:8022;60")]
    [InlineData("server=http://127.0.0.1:8022;speed=3")]
    public void Parse_RejectsWrongParams(string? text) => Assert.Throws<FormatException>(() => GuidedWalkOptions.Parse(text));

    /// <summary>画面带 UID，只许发给本机：外网、内网、长得像本机的域名、文件地址都不行</summary>
    [Theory]
    [InlineData("http://example.com:8022")]
    [InlineData("http://192.168.1.5:8022")]
    [InlineData("http://127.0.0.1.example.com:8022")]
    [InlineData("http://127.0.0.1@example.com:8022")]
    [InlineData("file:///c:/temp")]
    public void Parse_RejectsServerOutsideThisComputer(string server) =>
        Assert.Throws<FormatException>(() => GuidedWalkOptions.Parse("server=" + server));

    /// <summary>只报和怪有关的框，坐标换成发出去的那张 960×540 画面的</summary>
    [Fact]
    public void ToBoxes_KeepsEnemiesInSentFrameCoordinates()
    {
        var boxes = GuidedWalker.ToBoxes(
        [
            new BgiYoloDetection("enemy", 0.9f, new Rect(400, 200, 100, 300)),
            new BgiYoloDetection("player", 0.9f, new Rect(900, 400, 100, 300)),
            new BgiYoloDetection("enemy identify", 0.6f, new Rect(446, 406, 32, 28)),
        ], 1920, 1080);

        Assert.Equal([new GuidedWalkBox("enemy", 0.9, 200, 100, 50, 150), new GuidedWalkBox("enemy identify", 0.6, 223, 203, 16, 14)], boxes);
    }

    /// <summary>发给服务的字段名是两边约好的，改名服务就读不到了</summary>
    [Fact]
    public void Request_KeepsAgreedFieldNames()
    {
        var request = new GuidedWalkRequest
        {
            Run = "r", Reason = "stuck", Mode = "eyes", Step = 1, Time = 0.5, Position = [1, 2], PositionEstimated = true, Goal = [3, 4],
            Route = [new GuidedWalkRoutePoint(3, 4, "dash", "fight")], Camera = 90, HeldSeconds = 0, Bumps = [90], Health = null, Fights = 0,
            InAir = false, Jpeg = [],
        };

        Assert.Equal("{\"run\":\"r\",\"why\":\"stuck\",\"mode\":\"eyes\",\"step\":1,\"t\":0.5,\"pos\":[1.0,2.0],\"pos_estimated\":true," +
                     "\"route\":[{\"x\":3.0,\"y\":4.0,\"move\":\"dash\",\"action\":\"fight\"}],\"goal\":[3.0,4.0],\"cam\":90.0,\"held\":0.0," +
                     "\"bumps\":[90.0],\"hp\":null,\"fights\":0,\"air\":false,\"boxes\":[],\"jpeg\":\"\"}", JsonConvert.SerializeObject(request));
    }

    /// <summary>服务要求打、要求先看一眼时认得出来；老服务不写这两项，就当没有</summary>
    [Theory]
    [InlineData("{\"heading\":null,\"fight\":true}", true, false)]
    [InlineData("{\"heading\":90.0,\"look\":true}", false, true)]
    [InlineData("{\"heading\":90.0,\"jump\":false}", false, false)]
    public void Answer_ReadsFightAndLook(string json, bool fight, bool look)
    {
        var answer = JsonConvert.DeserializeObject<GuidedWalkAnswer>(json)!;
        Assert.Equal((fight, look), (answer.Fight, answer.Look));
    }
}

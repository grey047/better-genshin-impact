using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.Common;
using OpenCvSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.ScanPickTests;

/// <summary>大世界识别：选哪个模型、各类别的门槛</summary>
public class WorldVisionTests
{
    /// <summary>CPU 推理环境，不连真实的应用</summary>
    private static readonly BgiOnnxSessionFactory Sessions = new(new FakeLogger<BgiOnnxFactory>(), ResolvedInferenceRuntime.Cpu());

    /// <summary>没配、文件不在、文件坏了，都退回自带模型，不让战斗和拾取停下来</summary>
    [Theory]
    [InlineData("")]
    [InlineData("missing.onnx")]
    [InlineData("broken.onnx")]
    public void Open_WithoutUsableModel_FallsBackToBuiltIn(string file)
    {
        var path = file;
        if (file == "broken.onnx")
        {
            path = Path.Combine(Path.GetTempPath(), $"bgi-{Guid.NewGuid():N}.onnx");
            File.WriteAllText(path, "not a model");
        }

        try
        {
            using var vision = WorldVision.Open(Sessions, new AllConfig { WorldModelPath = path }, includeOre: false);
            Assert.False(vision.IsConfigured);
            Assert.False(vision.SeesBodies);
            using var blank = new Image<Rgb24>(1920, 1080);
            Assert.Empty(vision.Detect(blank));
        }
        finally
        {
            if (file == "broken.onnx")
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>怪物和玩家 0.25 分就给出来（敌人表要），其余类别照旧 0.3 分</summary>
    [Theory]
    [InlineData("enemy", 0.26f, true)]
    [InlineData("player", 0.26f, true)]
    [InlineData("health bar", 0.26f, false)]
    [InlineData("drops", 0.29f, false)]
    [InlineData("drops", 0.3f, true)]
    [InlineData("enemy", 0.24f, false)]
    public void IsConfident_UsesPerClassThreshold(string name, float confidence, bool expected) =>
        Assert.Equal(expected, WorldVision.IsConfident(new BgiYoloDetection(name, confidence, new Rect(0, 0, 10, 10))));

    /// <summary>打怪默认不找矿，战斗、拾取、地脉花才都用同一个合并模型</summary>
    [Fact]
    public void PickOreAfterFight_DefaultsOff() => Assert.False(new AutoFightConfig().PickOreAfterFightEnabled);
}

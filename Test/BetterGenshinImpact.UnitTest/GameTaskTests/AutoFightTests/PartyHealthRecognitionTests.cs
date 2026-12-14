using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>使用真实生存/倒下画面与缺失HUD验证队伍观测，测试不启动游戏或应用服务。</summary>
public class PartyHealthRecognitionTests
{
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PartyHealth", name));

    [Fact]
    public void RealBattle_ActiveAndOffFieldFullHealthRemainAlive()
    {
        using var frame = Load("healthy.png");
        Assert.False(frame.Empty());
        var result = PartyHealthRecognition.Read(frame, 1);
        Assert.All(result, member => Assert.False(member.Defeated));
        Assert.All(result, member => Assert.True(member.Ratio > .9, $"slot={member.Index} ratio={member.Ratio}"));
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3840, 2160)]
    public void RealDefeat_SeparatesDeadSlotFromActiveAndPartialHealth(int width, int height)
    {
        using var original = Load("defeated.png");
        using var frame = new Mat();
        Cv2.Resize(original, frame, new Size(width, height));
        var result = PartyHealthRecognition.Read(frame, 2);
        Assert.True(result[0].Defeated);
        Assert.Equal(0d, result[0].Ratio);
        Assert.InRange(result[1].Ratio!.Value, .60, .75);
        Assert.InRange(result[2].Ratio!.Value, .40, .60);
        Assert.InRange(result[3].Ratio!.Value, .40, .60);
        Assert.All(result.Skip(1), member => Assert.False(member.Defeated));
    }

    [Fact]
    public void BlankFrame_DoesNotInventDeathOrFullHealth()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var result = PartyHealthRecognition.Read(frame, 0);
        Assert.All(result, m => { Assert.Null(m.Ratio); Assert.False(m.Defeated); Assert.False(m.IsLow()); });
    }

    /// <summary>
    /// 真实截图里的小血条是半透明的，颜色跟着背景变。只留血条和头像的区域，其他地方涂黑。
    /// 每个样本依次是四个位置的血量：null 表示读不出来（场上角色读底部血条）
    /// </summary>
    [Theory]
    // 2026-12-12 须弥夜里：旧读法把满血的七七读成 17%、奥黛塔读成 14%，七七白放大招
    [InlineData("translucent-full.png", 2, 1d, 1d, 1d, 1d)]
    // 2026-12-12 神子只剩一成，血条已经淡下去，旧读法读不出来；场上奥黛塔有生命之契描边
    [InlineData("translucent-low.png", 3, 1d, 1d, .41, .07)]
    // 奥黛塔 513/19025，小血条几乎全空但人还活着；神子已经倒下
    [InlineData("nearly-dead.png", 2, .83, .97, .02, 0d)]
    // 倒下的神子整行淡下去，头像透出背景的蓝色；场上奥黛塔 4215/19025
    [InlineData("translucent-defeated.png", 3, .83, 1d, .22, 0d)]
    public void RealTranslucentBars_AreReadOverAnyBackground(string file, int active, double first, double second, double third, double fourth)
    {
        using var frame = Load(file);
        double[] expected = [first, second, third, fourth];
        var result = PartyHealthRecognition.Read(frame, active);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(result[i].Ratio is { } ratio && Math.Abs(ratio - expected[i]) < .03, $"slot={i + 1} ratio={result[i].Ratio}");
            Assert.Equal(expected[i] == 0, result[i].Defeated);
            Assert.Equal(expected[i] is > 0 and < .35, result[i].IsLow());
        }
    }

    [Fact]
    public void WashedOutFrame_IsUnknownInsteadOfLow()
    {
        // 大招把背景照成一片亮黄，小血条看不清：宁可不知道，也不能读成低血量或倒下
        using var frame = Load("washed-out.png");
        var result = PartyHealthRecognition.Read(frame, 2);
        Assert.Equal(1d, result[1].Ratio);
        Assert.All(result, member => { Assert.False(member.IsLow()); Assert.False(member.Defeated); });
    }

    [Theory]
    [InlineData("translucent-defeated.png", true)]
    [InlineData("translucent-low.png", false)]
    [InlineData("translucent-full.png", false)]
    public void ActiveBar_IsReadWithoutKnowingWhoIsOnField(string file, bool low)
    {
        // 走路、自动吃药只看场上角色，用的是同一套读法
        using var frame = Load(file);
        Assert.Equal(low, new PartyMemberHealth(0, PartyHealthRecognition.ReadActive(frame), false).IsLow());
    }

    [Fact]
    public void Defeat_RequiresTwoSeparatedObservationsAndResetsOnUnknown()
    {
        var monitor = new PartyDefeatConfirmation();
        var now = DateTimeOffset.UtcNow;
        PartyMemberHealth[] dead = [new(1, 0, true)];
        Assert.Null(monitor.Observe(dead, now));
        Assert.Null(monitor.Observe(dead, now.AddMilliseconds(100)));
        Assert.Equal(1, monitor.Observe(dead, now.AddMilliseconds(250)));
        Assert.Null(monitor.Observe([new(1, null, false)], now.AddMilliseconds(300)));
        Assert.Null(monitor.Observe(dead, now.AddMilliseconds(600)));
    }

    [Fact]
    public void PartyHealthCondition_IsRecognizedAsBuiltIn()
    {
        Assert.Contains("any-low-hp", ConditionEvaluator.FunctionNames);
        Assert.False(ConditionEvaluator.IsValidActionName("any-low-hp", []));
        Assert.True(ConditionEvaluator.IsValidActionName("救急补盾", ["救急补盾", "七七救急"]));
    }
}
